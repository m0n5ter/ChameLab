using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Crypto.Extensions;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>
/// HF sniffing: while the Chameleon answers a reader as the card in its active slot (<c>HF14A_SNIFF</c>), records
/// the reader's frames and its own answers, names them, sums up the card and session, recovers MIFARE Classic
/// keys (mfkey32 from two, mfkey64 from one the card accepted), and decrypts frames whenever matching keys are
/// known or recovered. Captures save to and load from Proxmark3 <c>.trace</c> files.
/// </summary>
public sealed partial class ToolsViewModel
{
    private IReadOnlyList<HfFrame> _hfFrames = [];
    private HfSniffSummary? _hfSummary;
    private ObservableAsPropertyHelper<bool>? _hfCapturing;
    private DictionaryLibrary? _hfDictionaries;
    private CardLibrary? _hfCards;
    private readonly List<ulong> _hfExtraKeys = [];
    private CancellationTokenSource? _hfKeysCts;

    private void InitHf(IObservable<bool> idle, DictionaryLibrary dictionaries, CardLibrary cards)
    {
        _hfDictionaries = dictionaries;
        _hfCards = cards;
        var canCapture = this.WhenAnyValue(x => x.IsBusy, x => x.IsHfSupported,
            (busy, supported) => !busy && supported != false);
        var hasCapture = this.WhenAnyValue(x => x.IsBusy, x => x.HfHasCapture, (busy, has) => !busy && has);
        var capture = ReactiveCommand.CreateFromTask(HfCaptureAsync, canCapture);
        HfCaptureCommand = capture;
        _hfCapturing = capture.IsExecuting.ToProperty(this, x => x.IsHfCapturing);
        HfLoadCommand = ReactiveCommand.CreateFromTask(HfLoadAsync, idle);
        HfSaveCommand = ReactiveCommand.CreateFromTask(HfSaveAsync, hasCapture);
    }

    public ICommand HfCaptureCommand { get; private set; } = null!;
    public ICommand HfLoadCommand { get; private set; } = null!;
    public ICommand HfSaveCommand { get; private set; } = null!;

    /// <summary>Only the capture command is listening; file operations also make the page busy.</summary>
    public bool IsHfCapturing => _hfCapturing?.Value == true;

    /// <summary>Whether the firmware has <c>HF14A_SNIFF</c>; null until asked (or without a device).</summary>
    public bool? IsHfSupported
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsHfUnsupported));
        }
    }

    public bool IsHfUnsupported => IsHfSupported == false;

    public IReadOnlyList<int> HfDurations { get; } = [3, 5, 10, 20, 30];

    /// <summary>How long to listen, in seconds; the firmware takes up to 30.</summary>
    public int HfSeconds
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, Math.Clamp(value, 1, 30));
    } = 5;

    // ---- Capture -------------------------------------------------------

    private IReadOnlyList<HfFrame> HfFrames
    {
        get => _hfFrames;
        set
        {
            _hfKeysCts?.Cancel();
            _hfKeysCts?.Dispose();
            _hfKeysCts = null;
            _hfExtraKeys.Clear();

            _hfFrames = value;
            _hfSummary = HfSniff.Summarize(value);
            HfAuthGroups.Clear();
            var groups = HfSniff.GroupAuths(HfSniff.AuthExchanges(value));
            foreach (var g in groups)
                HfAuthGroups.Add(new HfAuthGroupViewModel(g, () => UpdateHfKeyState()));
            HfAnnotated = HfSniff.Annotate(value, CollectHfKeys());
            this.RaisePropertyChanged(nameof(HfAnnotated));
            HfSelectedFrame = HfAnnotated.FirstOrDefault();
            this.RaisePropertyChanged(nameof(HfHasCapture));
            this.RaisePropertyChanged(nameof(HfHasAuths));
            UpdateHfKeyState(reannotate: false);
            this.RaisePropertyChanged(nameof(HfCountsText));
            this.RaisePropertyChanged(nameof(HfCardText));
            this.RaisePropertyChanged(nameof(HfSessionText));
            this.RaisePropertyChanged(nameof(HfHasAids));
            this.RaisePropertyChanged(nameof(HfAidsText));

            if (value.Count > 0)
            {
                var cts = new CancellationTokenSource();
                _hfKeysCts = cts;
                _ = RefreshHfKeysAsync(value, HfAuthGroups.ToArray(), cts.Token);
            }
        }
    }

    public bool HfHasCapture => _hfFrames.Count > 0;

    /// <summary>Where the capture shown came from: the device and when, or the file it was loaded from.</summary>
    public string? HfSource
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    private Task HfCaptureAsync() => RunAwakeAsync(async () =>
    {
        var client = _device.Client ?? throw new InvalidOperationException(Strings.Tools_ConnectToCapture);
        var mode = await client.GetDeviceModeAsync();
        byte[] buffer;
        try
        {
            // The firmware listens through the running emulator: it has to be answering as a card.
            if (mode != DeviceMode.Tag) await client.SetDeviceModeAsync(DeviceMode.Tag);
            buffer = await client.Hf14aSniffAsync(HfSeconds * 1000);
        }
        finally
        {
            if (mode != DeviceMode.Tag)
                try { await client.SetDeviceModeAsync(mode); } catch { /* the capture's outcome matters more */ }
        }
        var frames = HfSniff.ParseChameleon(buffer);
        if (frames.Count == 0)
        {
            ScanFeedback.Missed();
            throw new InvalidOperationException(
                Strings.Tools_NoReaderSpoke);
        }
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            HfFrames = frames;
            HfSource = string.Format(Strings.Tools_CapturedAt, DateTime.Now);
        });
        ScanFeedback.Found();
    });

    private Task HfLoadAsync() => RunAsync(async () =>
    {
        if (await StorageService.OpenAsync(Strings.Tools_LoadHfTitle, "trace") is not { } file) return;
        var frames = HfSniff.ParseTrace(file.Data);
        if (frames.Count == 0) throw new InvalidOperationException(string.Format(Strings.Tools_NoIsoFrames, file.Name));
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            HfFrames = frames;
            HfSource = file.Name;
        });
    });

    private Task HfSaveAsync() => RunAsync(async () =>
    {
        if (_hfFrames.Count == 0) return;
        var name = await StorageService.SaveAsync(Strings.Tools_SaveHfTitle,
            $"hf-sniff-{DateTime.Now:yyyyMMdd-HHmmss}.trace", HfSniff.BuildTrace(_hfFrames), "trace");
        if (name is not null) Notify(string.Format(Strings.Tools_TraceSaved, name));
    });

    // ---- Summary -------------------------------------------------------

    public string HfCountsText => _hfSummary is { } s
        ? string.Format(Strings.Tools_FramesSummary, s.ReaderFrames + s.CardFrames, s.ReaderFrames, s.CardFrames)
        : "";

    public string HfCardText => _hfSummary is not { } s ? "" : string.Join(" · ", new[]
    {
        s.Uid is { } uid ? $"UID {Convert.ToHexString(uid)}" : Strings.Tools_NoSelect,
        s.Atqa is { } atqa ? $"ATQA {Convert.ToHexString(atqa)}" : null,
        s.Sak is { } sak ? $"SAK {sak:X2}" : null,
        s.Rats ? "ISO14443-4" : null,
    }.Where(x => x is not null));

    public string HfSessionText
    {
        get
        {
            if (_hfSummary is not { } s) return "";
            var parts = new List<string>();
            if (s.Auths.Count > 0)
                parts.Add(Strings.Tools_ClassicAuthOn + string.Join(", ",
                    s.Auths.Select(a => string.Format(Strings.Tools_BlockKey, a.Block, (a.KeyType == MfKeyType.A ? 'A' : 'B')))));
            if (s.Arqc) parts.Add(Strings.Tools_ArqcRequested);
            if (s.Tc) parts.Add(Strings.Tools_TcRequested);
            if (s.Halted) parts.Add(Strings.Tools_EndedHalt);
            return parts.Count == 0 ? Strings.Tools_NothingMore : string.Join(" · ", parts);
        }
    }

    public bool HfHasAids => _hfSummary is { Aids.Count: > 0 };
    public string HfAidsText => _hfSummary is { } s ? string.Join('\n', s.Aids) : "";

    // ---- Frames --------------------------------------------------------

    public IReadOnlyList<HfAnnotatedFrame> HfAnnotated { get; private set; } = [];

    public HfAnnotatedFrame? HfSelectedFrame
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>Frames as text, one a line, for the clipboard.</summary>
    public static string FramesText(IEnumerable<HfAnnotatedFrame> frames) => string.Join('\n', frames
        .OrderBy(a => a.Index)
        .Select(a => $"{a.Index,4}  {(a.Frame.IsReader ? "Reader" : "  Card")}  " +
            (a.HasTiming ? a.TimingText + "  " : "") + $"{a.Frame.Hex}  {a.Label}"));

    // ---- Key recovery --------------------------------------------------

    public ObservableCollection<HfAuthGroupViewModel> HfAuthGroups { get; } = [];

    public bool HfHasAuths => HfAuthGroups.Count > 0;
    public bool HfHasRecoverable => HfAuthGroups.Any(g => g.CanRecover);
    public bool HfCanRecoverAll => HfAuthGroups.Any(g => g is { CanRecover: true, Key: null });
    public bool HfAllKeysRecovered => HfHasRecoverable && !HfCanRecoverAll;
    public string HfKeyActionText => HfIsRecoveringAll
        ? $"{Strings.Tools_Recovering} {HfRecoveryProgressText}"
        : HfAllKeysRecovered ? Strings.Tools_CopyAll : Strings.Tools_RecoverAll;
    public string HfAllKeysText => HfAllKeysRecovered
        ? string.Join('\n', HfAuthGroups.Where(g => g.Key is not null).Select(g => $"{g.Title}: {g.Key}"))
        : "";

    private void UpdateHfKeyState(bool reannotate = true)
    {
        if (reannotate && _hfFrames.Count > 0)
            ReannotateHf();
        this.RaisePropertyChanged(nameof(HfHasRecoverable));
        this.RaisePropertyChanged(nameof(HfCanRecoverAll));
        this.RaisePropertyChanged(nameof(HfAllKeysRecovered));
        this.RaisePropertyChanged(nameof(HfKeyActionText));
        this.RaisePropertyChanged(nameof(HfAllKeysText));
    }

    private void ReannotateHf()
    {
        var selectedIndex = HfSelectedFrame?.Index;
        HfAnnotated = HfSniff.Annotate(_hfFrames, CollectHfKeys());
        this.RaisePropertyChanged(nameof(HfAnnotated));
        HfSelectedFrame = selectedIndex is { } idx && idx >= 0 && idx < HfAnnotated.Count
            ? HfAnnotated[idx]
            : HfAnnotated.FirstOrDefault();
    }

    private List<ulong> CollectHfKeys()
    {
        var keys = new List<ulong>();
        foreach (var group in HfAuthGroups)
            if (group.RecoveredKeyValue is { } recovered) keys.Add(recovered);
        keys.AddRange(_hfExtraKeys);
        foreach (var def in MifareClassic.DefaultKeys)
            keys.Add(def.ToUInt64(0, 6));
        return keys;
    }

    private async Task RefreshHfKeysAsync(
        IReadOnlyList<HfFrame> frames, HfAuthGroupViewModel[] groups, CancellationToken ct)
    {
        var recoveredPairs = new List<(HfAuthGroupViewModel Group, ulong Key, string Method)>();
        var extraKeys = new List<ulong>();

        try
        {
            await Task.Run(async () =>
            {
                // Auto-recover accepted authentications via mfkey64 (sub-millisecond) so payloads decrypt immediately.
                foreach (var g in groups)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!g.HasAcceptedAuth || g.RecoveredKeyValue is not null) continue;
                    if (Mfkey32Recovery.Recover(g.Group) is { } found)
                        recoveredPairs.Add((g, found.Key, found.Method));
                }

                var uids = groups.Select(g => g.Group.Uid).Distinct().ToArray();
                if (_hfDictionaries is { IsReady: true } dictionaries)
                {
                    var uidBytes = new byte[4];
                    foreach (var uid in uids)
                    {
                        ct.ThrowIfCancellationRequested();
                        BinaryPrimitives.WriteUInt32BigEndian(uidBytes, uid);
                        foreach (var k in await dictionaries.KnownKeys.ForUidAsync(uidBytes, ct).ConfigureAwait(false))
                            if (k.Length == 6) extraKeys.Add(k.ToUInt64(0, 6));
                    }

                    foreach (var k in await dictionaries.AllKeysAsync(KeyDictionaryType.MifareClassic, ct).ConfigureAwait(false))
                        if (k.Length == 6) extraKeys.Add(k.ToUInt64(0, 6));
                }

                if (_hfCards is { LoadError: null } cards && uids.Length > 0)
                {
                    var uidSet = uids.ToHashSet();
                    foreach (var summary in await cards.GetSummariesBySenseAsync(TagSenseType.Hf, ct).ConfigureAwait(false))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (summary.Tag is not (TagSpecificType.MifareMini or TagSpecificType.Mifare1024
                            or TagSpecificType.Mifare2048 or TagSpecificType.Mifare4096))
                            continue;
                        if (summary.Uid.Length < 4) continue;
                        var tailUid = BinaryPrimitives.ReadUInt32BigEndian(summary.Uid.AsSpan(summary.Uid.Length - 4));
                        if (!uidSet.Contains(tailUid)) continue;
                        var saved = await cards.GetCardAsync(summary.Id, ct).ConfigureAwait(false);
                        if (saved is null) continue;
                        var dump = saved.ToMifareDump();
                        for (var s = 0; s < dump.SectorCount; s++)
                        {
                            if (dump.KeyA[s] is { Length: 6 } ka) extraKeys.Add(ka.ToUInt64(0, 6));
                            if (dump.KeyB[s] is { Length: 6 } kb) extraKeys.Add(kb.ToUInt64(0, 6));
                        }
                    }
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Keep basic default-key decryption when library storage is unavailable.
        }

        if (ct.IsCancellationRequested || (recoveredPairs.Count == 0 && extraKeys.Count == 0)) return;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(_hfFrames, frames)) return;
            foreach (var (group, key, method) in recoveredPairs)
                group.SetRecoveredKey(key, method, notify: false);
            _hfExtraKeys.AddRange(extraKeys);
            UpdateHfKeyState();
        });
    }

    public bool HfIsRecoveringAll
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HfKeyActionText));
            this.RaisePropertyChanged(nameof(HfRecoveryIndeterminate));
        }
    }

    public int HfRecoveryCompleted
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HfRecoveryProgressText));
            this.RaisePropertyChanged(nameof(HfKeyActionText));
        }
    }

    public int HfRecoveryTotal
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HfRecoveryProgressText));
            this.RaisePropertyChanged(nameof(HfKeyActionText));
            this.RaisePropertyChanged(nameof(HfRecoveryIndeterminate));
        }
    }

    public string HfRecoveryProgressText => $"{HfRecoveryCompleted} / {HfRecoveryTotal}";

    /// <summary>A single key has no steps to count: the bar just shows that work is going on.</summary>
    public bool HfRecoveryIndeterminate => HfIsRecoveringAll && HfRecoveryTotal <= 1;

    public ICommand HfRecoverAllCommand => field ??= ReactiveCommand.CreateFromTask(async () =>
    {
        if (HfIsRecoveringAll) return;
        var pending = HfAuthGroups.Where(g => g is { CanRecover: true, Key: null }).ToList();
        if (pending.Count == 0) return;
        HfRecoveryTotal = pending.Count;
        HfRecoveryCompleted = 0;
        HfIsRecoveringAll = true;
        try
        {
            await using var wakeLock = await AppServices.WakeLock.AcquireAsync();
            foreach (var g in pending)
            {
                await g.RecoverAsync();
                HfRecoveryCompleted++;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Record("HF key recovery failed", ex);
            ReportError(ex.Message);
        }
        finally
        {
            HfIsRecoveringAll = false;
        }
    });

    // ---- View helpers --------------------------------------------------

    public static readonly Avalonia.Data.Converters.IValueConverter CaptureLabel =
        new Avalonia.Data.Converters.FuncValueConverter<bool, string>(capturing => capturing ? Strings.Tools_Listening : Strings.Tools_Capture);
}

/// <summary>One sniffed authentication group (card, block, key type) and the key recovered from it.</summary>
public sealed class HfAuthGroupViewModel : ViewModelBase
{
    private readonly HfAuthGroup _group;
    private readonly Action _stateChanged;

    public HfAuthGroupViewModel(HfAuthGroup group, Action stateChanged)
    {
        _group = group;
        _stateChanged = stateChanged;
    }

    public string Title =>
        string.Format(Strings.Tools_AuthGroupHeader, _group.Block, _group.Sector, _group.KeyChar, _group.Uid);

    public string Exchanges => string.Join('\n', _group.Exchanges.Select(e =>
        $"nt {e.Nt:X8}  nr {e.NrEnc:X8}  ar {e.ArEnc:X8}" + (e.AtEnc is { } at ? $"  at {at:X8}" : "")));

    /// <summary>mfkey64 needs the card's answer; mfkey32 two runs.</summary>
    public bool CanRecover => _group.Exchanges.Any(e => e.AtEnc is not null) || _group.Exchanges.Count >= 2;

    public string Hint => CanRecover
        ? ""
        : Strings.Tools_OneAuthOnly;

    public bool IsRecovering
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    internal HfAuthGroup Group => _group;
    internal bool HasAcceptedAuth => _group.Exchanges.Any(e => e.AtEnc is not null);
    internal ulong? RecoveredKeyValue { get; private set; }

    internal void SetRecoveredKey(ulong? key, string? method, bool notify = true)
    {
        RecoveredKeyValue = key;
        Method = method;
        _key = key is { } value ? string.Join(' ', value.ToString("X12").Chunk(2).Select(c => new string(c))) : null;
        this.RaisePropertyChanged(nameof(Key));
        if (key is not null) Result = null;
        if (notify) _stateChanged();
    }

    private string? _key;
    public string? Key
    {
        get => _key;
        private set
        {
            this.RaiseAndSetIfChanged(ref _key, value);
            _stateChanged();
        }
    }

    /// <summary>Which attack found <see cref="Key"/>: mfkey32 or mfkey64.</summary>
    public string? Method
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? Result
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public async Task RecoverAsync()
    {
        if (IsRecovering || !CanRecover) return;
        IsRecovering = true;
        Result = Strings.Tools_Recovering;
        SetRecoveredKey(null, null);
        try
        {
            await using var wakeLock = await AppServices.WakeLock.AcquireAsync();
            var found = await Task.Run(() => Mfkey32Recovery.Recover(_group));
            SetRecoveredKey(found?.Key, found?.Method);
            Result = found is null ? Strings.Tools_NoUniqueKey : null;
        }
        catch (Exception ex)
        {
            Result = ex.Message;
        }
        finally
        {
            IsRecovering = false;
        }
    }
}
