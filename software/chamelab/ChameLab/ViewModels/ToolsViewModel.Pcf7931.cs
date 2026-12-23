using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using ChameLab.Controls;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

public sealed record Pcf7931BlockChip(
    int Block,
    string Title,
    string Detail,
    bool IsValid,
    bool IsProtected,
    bool IsSelected,
    ICommand SelectCommand);

public sealed class Pcf7931BlockRowViewModel : ViewModelBase
{
    public Pcf7931BlockRowViewModel(
        int block,
        string title,
        string addressRange,
        string copiesText,
        bool isValid,
        bool isProtected,
        HexBuffer buffer)
    {
        Block = block;
        Title = title;
        AddressRange = addressRange;
        CopiesText = copiesText;
        IsValid = isValid;
        IsProtected = isProtected;
        Buffer = buffer;
    }

    public int Block { get; }
    public string Title { get; }
    public string AddressRange { get; }
    public string CopiesText { get; }
    public bool IsValid { get; }
    public bool IsProtected { get; }
    public HexBuffer Buffer { get; }
    public ICommand WriteCommand { get; private set; } = null!;

    internal void SetWriteCommand(ICommand command) => WriteCommand = command;

    public int EditedCount
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasEdits));
            this.RaisePropertyChanged(nameof(WriteLabel));
        }
    }

    public bool HasEdits => EditedCount > 0;

    public string WriteLabel => EditedCount > 0
        ? string.Format(Strings.Tools_Pcf7931WriteBlockEdits, EditedCount)
        : Strings.Tools_Pcf7931Write;
}

/// <summary>
/// PCF7931 (Philips PIT) 125 kHz transponder reader and bytewise EEPROM programmer:
/// decodes the tag's cyclic CDP transmission, shows Block 0 (PAC, password, BWP) and
/// Block 1 (sync, RFB, RLB, RB1), edits all 8 x 16-byte blocks in a HexEditor, and
/// programs individual bytes or whole blocks with read-after-write verification.
/// </summary>
public sealed partial class ToolsViewModel
{
    private Pcf7931Dump? _pcf7931Dump;
    private CancellationTokenSource? _pcf7931Cts;
    private Task _pcf7931Run = Task.CompletedTask;
    private Func<Task>? _pcf7931PendingAction;
    private IObservable<bool>? _pcf7931CanUse;

    private void InitPcf7931(IObservable<bool> idle)
    {
        OpenPcf7931Command = ReactiveCommand.Create(() => { Tool = SniffTool.Pcf7931; }, idle);
        var canUse = this.WhenAnyValue(
            x => x.IsBusy, x => x.IsConnected, x => x.IsPcf7931Supported, x => x.IsPcf7931Running,
            (busy, connected, supported, running) => !busy && connected && supported != false && !running);
        _pcf7931CanUse = canUse;
        var canSave = this.WhenAnyValue(x => x.IsBusy, x => x.Pcf7931HasDump,
            (busy, has) => !busy && has);
        var canWriteEdits = this.WhenAnyValue(
            x => x.IsBusy, x => x.IsConnected, x => x.IsPcf7931Supported, x => x.IsPcf7931Running, x => x.Pcf7931HasEdits,
            (busy, connected, supported, running, hasEdits) => !busy && connected && supported != false && !running && hasEdits);
        var canUnlockAll = this.WhenAnyValue(
            x => x.IsBusy, x => x.IsConnected, x => x.IsPcf7931Supported, x => x.IsPcf7931Running, x => x.Pcf7931HasHiddenBlocks,
            (busy, connected, supported, running, hidden) => !busy && connected && supported != false && !running && hidden);

        Pcf7931ReadCommand = ReactiveCommand.CreateFromTask(ReadPcf7931Async, canUse);
        Pcf7931WriteCommand = ReactiveCommand.Create(RequestPcf7931Write, canUse);
        Pcf7931WriteEditsCommand = ReactiveCommand.Create(RequestPcf7931WriteEdits, canWriteEdits);
        Pcf7931UnlockAllCommand = ReactiveCommand.Create(RequestPcf7931UnlockAll, canUnlockAll);
        Pcf7931LockConfigCommand = ReactiveCommand.Create(RequestPcf7931LockConfig, canUse);
        Pcf7931CancelCommand = ReactiveCommand.Create(() => _pcf7931Cts?.Cancel(),
            this.WhenAnyValue(x => x.IsPcf7931Running));
        Pcf7931SaveBinCommand = ReactiveCommand.CreateFromTask(SavePcf7931BinAsync, canSave);
        CancelPcf7931ConfirmCommand = ReactiveCommand.Create(CancelPcf7931Confirm);
        ConfirmPcf7931ActionCommand = ReactiveCommand.CreateFromTask(ConfirmPcf7931ActionAsync, idle);
        PopulatePcf7931BlockFields();
    }

    public ICommand OpenPcf7931Command { get; private set; } = null!;
    public ICommand Pcf7931ReadCommand { get; private set; } = null!;
    public ICommand Pcf7931WriteCommand { get; private set; } = null!;
    public ICommand Pcf7931WriteEditsCommand { get; private set; } = null!;
    public ICommand Pcf7931UnlockAllCommand { get; private set; } = null!;
    public ICommand Pcf7931LockConfigCommand { get; private set; } = null!;
    public ICommand Pcf7931CancelCommand { get; private set; } = null!;
    public ICommand Pcf7931SaveBinCommand { get; private set; } = null!;
    public ICommand CancelPcf7931ConfirmCommand { get; private set; } = null!;
    public ICommand ConfirmPcf7931ActionCommand { get; private set; } = null!;

    public bool? IsPcf7931Supported
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsPcf7931Unsupported));
        }
    }

    public bool IsPcf7931Unsupported => IsPcf7931Supported == false;
    public bool IsPcf7931Running { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool Pcf7931HasDump => _pcf7931Dump is not null;
    public bool Pcf7931HasBlock0 => _pcf7931Dump?.HasConfirmedBlock0 == true;
    public bool Pcf7931HasBlock1 => _pcf7931Dump?.HasBlock1 == true;
    public bool Pcf7931HasHiddenBlocks => _pcf7931Dump?.HasHiddenBlocks == true;

    public string Pcf7931Password
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Pcf7931PasswordError));
        }
    } = string.Empty;

    public string? Pcf7931PasswordError => string.IsNullOrWhiteSpace(Pcf7931Password)
        ? null
        : ValidateHex(Pcf7931Password, length: Pcf7931Dump.PasswordLength);

    public IReadOnlyList<int> Pcf7931BlockOptions { get; } = Enumerable.Range(0, Pcf7931Dump.BlockCount).ToArray();
    public IReadOnlyList<int> Pcf7931ByteOptions { get; } = Enumerable.Range(0, Pcf7931Dump.BlockSize).ToArray();

    public int Pcf7931SelectedBlock
    {
        get;
        set
        {
            var clamped = Math.Clamp(value, 0, Pcf7931Dump.BlockCount - 1);
            if (field == clamped) return;
            this.RaiseAndSetIfChanged(ref field, clamped);
            PopulatePcf7931BlockFields();
            RebuildPcf7931Chips();
        }
    } = 2;

    public int Pcf7931ByteIndex
    {
        get;
        set
        {
            var clamped = Math.Clamp(value, 0, Pcf7931Dump.BlockSize - 1);
            this.RaiseAndSetIfChanged(ref field, clamped);
            PopulatePcf7931ByteField();
        }
    }

    public bool Pcf7931WriteWholeBlock
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Pcf7931IsByteMode));
        }
    }

    public bool Pcf7931IsByteMode => !Pcf7931WriteWholeBlock;

    public string Pcf7931ByteData
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Pcf7931ByteDataError));
        }
    } = "00";

    public string? Pcf7931ByteDataError => Pcf7931WriteWholeBlock ? null : ValidateHex(Pcf7931ByteData, length: 1);

    public HexBuffer Pcf7931SingleBlockBuffer
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = null!;

    public bool Pcf7931SkipUnchanged { get; set => this.RaiseAndSetIfChanged(ref field, value); } = true;
    public bool Pcf7931AllowBlock0 { get; set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool Pcf7931LockAfterWrite { get; set => this.RaiseAndSetIfChanged(ref field, value); }

    // Tag summary, one short value per field so FormColumns can stack label over value on narrow screens.
    public string Pcf7931CycleValue => _pcf7931Dump is { } d
        ? string.Format(Strings.Tools_Pcf7931BlocksPerCycle, d.Period)
        : string.Empty;

    public string Pcf7931NumberingText => _pcf7931Dump is { NumberedFromBlock1: true }
        ? Strings.Tools_Pcf7931NumberedFromBlock1
        : Strings.Tools_Pcf7931NumberingAssumed;

    public string Pcf7931PacValue => _pcf7931Dump is { HasConfirmedBlock0: true } d
        ? $"{(d.PasswordRequired ? 1 : 0)} ({(d.PasswordRequired ? Strings.Tools_Pcf7931PwdRequired : Strings.Tools_Pcf7931PwdNotRequired)})"
        : string.Empty;

    public string Pcf7931PasswordValue => _pcf7931Dump is { HasConfirmedBlock0: true } d
        ? d.PasswordRequired ? Strings.Tools_Pcf7931PwdHidden : Hex.Spaced(d.Password)
        : string.Empty;

    public bool Pcf7931PasswordIsHex => _pcf7931Dump is { HasConfirmedBlock0: true, PasswordRequired: false };

    public string Pcf7931ProtectedValue
    {
        get
        {
            if (_pcf7931Dump is not { HasConfirmedBlock0: true } d) return string.Empty;
            var prot = Enumerable.Range(0, Pcf7931Dump.BlockCount).Where(d.IsBlockWriteProtected).ToArray();
            return prot.Length > 0 ? string.Join(", ", prot) : Strings.Common_None;
        }
    }

    public string Pcf7931SyncValue => _pcf7931Dump is { HasBlock1: true } d ? Hex.Spaced(d.SyncPattern) : string.Empty;

    public string Pcf7931LayoutValue => _pcf7931Dump is { HasBlock1: true } d
        ? $"{d.Rfb} / {d.Rlb} / {(d.Rb1 ? 1 : 0)}"
        : string.Empty;

    public IReadOnlyList<Pcf7931BlockChip> Pcf7931BlockChips { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];
    public IReadOnlyList<Pcf7931BlockRowViewModel> Pcf7931BlockRows { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];

    public HexBuffer? Pcf7931MemoryBuffer
    {
        get;
        private set
        {
            if (field is not null) field.Changed -= OnPcf7931BufferChanged;
            this.RaiseAndSetIfChanged(ref field, value);
            if (value is not null) value.Changed += OnPcf7931BufferChanged;
            UpdatePcf7931EditCount();
        }
    }

    public int Pcf7931EditedByteCount
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Pcf7931HasEdits));
            this.RaisePropertyChanged(nameof(Pcf7931WriteEditsLabel));
            this.RaisePropertyChanged(nameof(Pcf7931WriteAllLabel));
        }
    }

    public bool Pcf7931HasEdits => Pcf7931EditedByteCount > 0;
    public string Pcf7931WriteEditsLabel => string.Format(Strings.Tools_Pcf7931WriteEdits, Pcf7931EditedByteCount);
    public string Pcf7931WriteAllLabel => string.Format(Strings.Tools_Pcf7931WriteAllEdits, Pcf7931EditedByteCount);

    public string Pcf7931DumpText => _pcf7931Dump is { } d
        ? string.Join('\n', Enumerable.Range(0, Pcf7931Dump.BlockCount).Select(b =>
            d.IsBlockValid(b) ? $"Blk {b}: {Hex.Spaced(d.GetBlock(b))}" : $"Blk {b}: --"))
        : string.Empty;

    public double Pcf7931Progress { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? Pcf7931ProgressText { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public bool IsPcf7931Confirming
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    private void CancelPcf7931Confirm()
    {
        _pcf7931PendingAction = null;
        IsPcf7931Confirming = false;
    }

    private async Task ConfirmPcf7931ActionAsync()
    {
        var action = _pcf7931PendingAction;
        _pcf7931PendingAction = null;
        IsPcf7931Confirming = false;
        if (action is not null) await action();
    }

    private Task ReadPcf7931Async() => RunAwakeAsync(async () =>
    {
        var client = _device.Client ?? throw new InvalidOperationException(Strings.Common_ConnectFirst);
        if (_device.DeviceInfo?.Model == DeviceModel.Lite)
            throw new InvalidOperationException(Strings.Tools_Pcf7931UltraRequired);

        var mode = await client.GetDeviceModeAsync();
        Pcf7931Dump dump;
        try
        {
            if (mode != DeviceMode.Reader) await client.SetDeviceModeAsync(DeviceMode.Reader);
            dump = await client.ReadPcf7931Async();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ScanFeedback.Missed();
            throw;
        }
        finally
        {
            if (mode != DeviceMode.Reader)
                try { await client.SetDeviceModeAsync(mode); } catch { /* outcome matters more */ }
        }
        ScanFeedback.Found();
        Dispatcher.UIThread.Post(() => SetPcf7931Dump(dump));
        Notify(Strings.Tools_Pcf7931ReadSuccess);
    });

    private void RequestPcf7931Write()
    {
        ClearError();
        byte[]? password;
        List<Pcf7931ByteWrite> writes;
        try
        {
            password = ParseOptionalPcf7931Password();
            var block = (byte)Pcf7931SelectedBlock;
            if (block == 0 && !Pcf7931AllowBlock0)
                throw new InvalidOperationException(Strings.Tools_Pcf7931AllowBlock0);

            if (Pcf7931WriteWholeBlock)
            {
                writes = Enumerable.Range(0, Pcf7931Dump.BlockSize)
                    .Select(i => new Pcf7931ByteWrite(block, (byte)i, Pcf7931SingleBlockBuffer[i]))
                    .ToList();
            }
            else
            {
                var value = Gen4Client.ParseHex(Pcf7931ByteData, length: 1)[0];
                writes = [new Pcf7931ByteWrite(block, (byte)Pcf7931ByteIndex, value)];
            }
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
            return;
        }

        StartOrConfirmPcf7931Writes(writes, password, forceBlock0: Pcf7931AllowBlock0,
            noSkip: !Pcf7931SkipUnchanged, appendLockConfig: Pcf7931LockAfterWrite);
    }

    private void RequestPcf7931UnlockAll()
    {
        ClearError();
        byte[]? password;
        try
        {
            password = ParseOptionalPcf7931Password();
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
            return;
        }

        StartOrConfirmPcf7931Writes(Pcf7931Dump.UnlockAllWrites, password, forceBlock0: false, noSkip: true);
    }

    private void RequestPcf7931LockConfig()
    {
        ClearError();
        byte[]? password;
        try
        {
            password = ParseOptionalPcf7931Password();
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
            return;
        }

        StartOrConfirmPcf7931Writes(Pcf7931Dump.LockConfigWrites, password, forceBlock0: false, noSkip: true);
    }

    private void RequestPcf7931WriteEdits()
    {
        if (Pcf7931MemoryBuffer is not { } buf) return;
        ClearError();
        byte[]? password;
        List<Pcf7931ByteWrite> writes = [];
        try
        {
            password = ParseOptionalPcf7931Password();
            for (var row = 0; row < Pcf7931Dump.BlockCount; row++)
            {
                if (!buf.IsRead(row)) continue;
                for (var col = 0; col < Pcf7931Dump.BlockSize; col++)
                {
                    var offset = (long)row * Pcf7931Dump.BlockSize + col;
                    if (buf.IsEdited(offset))
                        writes.Add(new Pcf7931ByteWrite((byte)row, (byte)col, buf[offset]));
                }
            }
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
            return;
        }
        if (writes.Count == 0) return;

        var touchesBlock0 = writes.Any(w => w.Block == 0);
        StartOrConfirmPcf7931Writes(writes, password, forceBlock0: touchesBlock0, noSkip: true,
            appendLockConfig: Pcf7931LockAfterWrite);
    }

    private void RequestPcf7931WriteBlockEdits(int block)
    {
        if (Pcf7931MemoryBuffer is not { } buf || _pcf7931Dump is not { } dump) return;
        ClearError();
        byte[]? password;
        List<Pcf7931ByteWrite> writes = [];
        bool hasEdits;
        try
        {
            password = ParseOptionalPcf7931Password();
            if (!buf.IsRead(block)) return;
            for (var col = 0; col < Pcf7931Dump.BlockSize; col++)
            {
                var offset = (long)block * Pcf7931Dump.BlockSize + col;
                if (buf.IsEdited(offset))
                    writes.Add(new Pcf7931ByteWrite((byte)block, (byte)col, buf[offset]));
            }
            hasEdits = writes.Count > 0;
            if (!hasEdits && dump.IsBlockValid(block))
            {
                for (var col = 0; col < Pcf7931Dump.BlockSize; col++)
                {
                    var offset = (long)block * Pcf7931Dump.BlockSize + col;
                    writes.Add(new Pcf7931ByteWrite((byte)block, (byte)col, buf[offset]));
                }
            }
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
            return;
        }
        if (writes.Count == 0) return;

        // Direct edits from the grid use the Block 0 confirmation dialog for safety instead of
        // requiring the lower form's checkbox first, and always apply intentional edits without skip.
        var touchesBlock0 = block == 0;
        StartOrConfirmPcf7931Writes(writes, password, forceBlock0: touchesBlock0,
            noSkip: hasEdits || !Pcf7931SkipUnchanged, appendLockConfig: Pcf7931LockAfterWrite);
    }

    private void StartOrConfirmPcf7931Writes(
        IReadOnlyList<Pcf7931ByteWrite> writes,
        byte[]? password,
        bool forceBlock0,
        bool noSkip,
        bool appendLockConfig = false)
    {
        if (appendLockConfig) writes = Pcf7931Dump.WithLockConfig(writes);

        if (_pcf7931Dump is { HasConfirmedBlock0: true } d)
        {
            foreach (var w in writes)
            {
                if (d.IsBlockWriteProtected(w.Block))
                {
                    ReportError(string.Format(Strings.Tools_Pcf7931WriteProtected, w.Block, d.WriteProtectionMask.ToString("X2")));
                    return;
                }
            }
            if (d.PasswordRequired && password is null)
            {
                ReportError(Strings.Tools_Pcf7931PasswordMissing);
                return;
            }
        }

        Task Run()
        {
            _pcf7931Run = ExecutePcf7931WritesAsync(writes, password, forceBlock0, noSkip);
            return _pcf7931Run;
        }

        if (writes.Any(w => w.Block == 0))
        {
            _pcf7931PendingAction = Run;
            IsPcf7931Confirming = true;
            return;
        }

        _ = Run();
    }

    private Task ExecutePcf7931WritesAsync(
        IReadOnlyList<Pcf7931ByteWrite> writes,
        byte[]? password,
        bool forceBlock0,
        bool noSkip) => RunAwakeAsync(async () =>
    {
        using var cts = new CancellationTokenSource();
        _pcf7931Cts = cts;
        Dispatcher.UIThread.Post(() =>
        {
            IsPcf7931Running = true;
            Pcf7931Progress = 0;
            Pcf7931ProgressText = string.Format(Strings.Tools_Pcf7931Progress, 0, writes.Count);
        });

        try
        {
            var client = _device.Client ?? throw new InvalidOperationException(Strings.Common_ConnectFirst);
            if (_device.DeviceInfo?.Model == DeviceModel.Lite)
                throw new InvalidOperationException(Strings.Tools_Pcf7931UltraRequired);

            var mode = await client.GetDeviceModeAsync(cts.Token);
            var written = 0;
            var skipped = 0;
            Pcf7931ByteWriteOutcome? failedOutcome = null;
            Pcf7931Dump? refreshed = null;
            try
            {
                if (mode != DeviceMode.Reader) await client.SetDeviceModeAsync(DeviceMode.Reader, cts.Token);
                var current = _pcf7931Dump ?? await client.TryReadPcf7931Async(tries: 2, cts.Token)
                    ?? throw new ChameleonException(string.Format(Strings.Device_NoTagOfType, "PCF7931", Status.LfTagNoFound.Describe()), Status.LfTagNoFound);

                if (current.HasConfirmedBlock0)
                {
                    foreach (var w in writes)
                    {
                        if (current.IsBlockWriteProtected(w.Block))
                            throw new InvalidOperationException(string.Format(Strings.Tools_Pcf7931WriteProtected, w.Block, current.WriteProtectionMask.ToString("X2")));
                    }
                    if (current.PasswordRequired && password is null)
                        throw new InvalidOperationException(Strings.Tools_Pcf7931PasswordMissing);
                }

                var done = 0;
                await client.WritePcf7931BytesAsync(
                    writes,
                    password,
                    forceBlock0,
                    noSkip,
                    debug: false,
                    currentDump: current,
                    onOutcome: o =>
                    {
                        done++;
                        if (o.Skipped) skipped++;
                        else if (o.Verified) written++;
                        else failedOutcome = o;
                        Dispatcher.UIThread.Post(() =>
                        {
                            Pcf7931Progress = writes.Count == 0 ? 100 : 100.0 * done / writes.Count;
                            Pcf7931ProgressText = string.Format(Strings.Tools_Pcf7931Progress, done, writes.Count);
                        });
                        return Task.CompletedTask;
                    },
                    ct: cts.Token);

                if (failedOutcome is null && written > 0)
                    refreshed = await client.TryReadPcf7931Async(tries: 2, CancellationToken.None);
            }
            finally
            {
                if (mode != DeviceMode.Reader)
                    try { await client.SetDeviceModeAsync(mode); } catch { /* outcome matters more */ }
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (refreshed is not null) SetPcf7931Dump(refreshed);
                Pcf7931Progress = 100;
            });
            if (failedOutcome is { } bad)
                throw new InvalidOperationException(string.Format(Strings.Tools_Pcf7931WriteFailed, bad.Block, bad.ByteAddress));
            ScanFeedback.Found();
            Notify(string.Format(Strings.Tools_Pcf7931WriteComplete, written, skipped));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Notify(Strings.Tools_Pcf7931Cancelled);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ScanFeedback.Missed();
            throw;
        }
        finally
        {
            _pcf7931Cts = null;
            Dispatcher.UIThread.Post(() =>
            {
                IsPcf7931Running = false;
                Pcf7931ProgressText = null;
            });
        }
    });

    private Task SavePcf7931BinAsync() => RunAsync(async () =>
    {
        if (_pcf7931Dump is not { } d) return;
        var bytes = new byte[Pcf7931Dump.MemorySize];
        if (Pcf7931MemoryBuffer is { } buf)
        {
            for (var r = 0; r < Pcf7931Dump.BlockCount; r++)
            {
                if (buf.IsRead(r))
                {
                    for (var c = 0; c < Pcf7931Dump.BlockSize; c++)
                        bytes[r * Pcf7931Dump.BlockSize + c] = buf[(long)r * Pcf7931Dump.BlockSize + c];
                }
            }
        }
        else
        {
            d.Memory.CopyTo(bytes, 0);
        }
        var name = await StorageService.SaveAsync(Strings.Tools_Pcf7931SaveTitle,
            $"pcf7931-{DateTime.Now:yyyyMMdd-HHmmss}.bin", bytes, "bin");
        if (name is not null) Notify(string.Format(Strings.Common_SavedFile, name));
    });

    private byte[]? ParseOptionalPcf7931Password() => string.IsNullOrWhiteSpace(Pcf7931Password)
        ? null
        : Gen4Client.ParseHex(Pcf7931Password, length: Pcf7931Dump.PasswordLength);

    private void SetPcf7931Dump(Pcf7931Dump? dump)
    {
        _pcf7931Dump = dump;
        if (dump is null)
        {
            Pcf7931BlockRows = [];
            Pcf7931MemoryBuffer = null;
            Pcf7931BlockChips = [];
            PopulatePcf7931BlockFields();
        }
        else
        {
            var rows = Enumerable.Range(0, Pcf7931Dump.BlockCount)
                .Select(b => dump.IsBlockValid(b) ? dump.GetBlock(b) : [])
                .ToList();
            var buf = new HexBuffer(rows, Pcf7931Dump.BlockSize)
            {
                RowLabel = row => $"{row * Pcf7931Dump.BlockSize:X2}",
                Classify = ClassifyPcf7931Byte,
                Describe = DescribePcf7931Byte,
                TrackEditedOffsets = true,
            };
            var canUse = _pcf7931CanUse ?? Observable.Return(false);
            Pcf7931BlockRows = Enumerable.Range(0, Pcf7931Dump.BlockCount).Select(b =>
            {
                var valid = dump.IsBlockValid(b);
                var prot = dump.HasConfirmedBlock0 && dump.IsBlockWriteProtected(b);
                var countPart = valid ? $"×{dump.Copies[b]}" : "--";
                var rowVm = new Pcf7931BlockRowViewModel(
                    b,
                    $"Blk {b}",
                    $"{b * Pcf7931Dump.BlockSize:X2}-{b * Pcf7931Dump.BlockSize + Pcf7931Dump.BlockSize - 1:X2}",
                    countPart,
                    valid,
                    prot,
                    buf.Slice(b, 1));
                rowVm.SetWriteCommand(ReactiveCommand.Create(
                    () => RequestPcf7931WriteBlockEdits(b),
                    Observable.CombineLatest(
                        canUse,
                        rowVm.WhenAnyValue(r => r.HasEdits),
                        (usable, hasEdits) => usable && (hasEdits || valid))));
                return rowVm;
            }).ToArray();
            Pcf7931MemoryBuffer = buf;
            if (!dump.IsBlockValid(Pcf7931SelectedBlock))
            {
                var firstWritable = Enumerable.Range(2, 6).FirstOrDefault(dump.IsBlockValid);
                if (firstWritable >= 2) Pcf7931SelectedBlock = firstWritable;
            }
            PopulatePcf7931BlockFields();
            RebuildPcf7931Chips();
        }
        this.RaisePropertyChanged(nameof(Pcf7931HasDump));
        this.RaisePropertyChanged(nameof(Pcf7931HasBlock0));
        this.RaisePropertyChanged(nameof(Pcf7931HasBlock1));
        this.RaisePropertyChanged(nameof(Pcf7931HasHiddenBlocks));
        this.RaisePropertyChanged(nameof(Pcf7931CycleValue));
        this.RaisePropertyChanged(nameof(Pcf7931NumberingText));
        this.RaisePropertyChanged(nameof(Pcf7931PacValue));
        this.RaisePropertyChanged(nameof(Pcf7931PasswordValue));
        this.RaisePropertyChanged(nameof(Pcf7931PasswordIsHex));
        this.RaisePropertyChanged(nameof(Pcf7931ProtectedValue));
        this.RaisePropertyChanged(nameof(Pcf7931SyncValue));
        this.RaisePropertyChanged(nameof(Pcf7931LayoutValue));
        this.RaisePropertyChanged(nameof(Pcf7931DumpText));
    }

    private static string DescribePcf7931Byte(int row, int col)
    {
        var addr = row * Pcf7931Dump.BlockSize + col;
        var label = row switch
        {
            0 when col < 7 => string.Format(Strings.Tools_Pcf7931ByteDescPassword, col),
            0 when col == 7 => Strings.Tools_Pcf7931ByteDescPac,
            0 when col == 8 => Strings.Tools_Pcf7931ByteDescBwp,
            0 => Strings.Tools_Pcf7931ByteDescControl,
            1 when col < 8 => string.Format(Strings.Tools_Pcf7931ByteDescSync, col),
            1 when col == 14 => Strings.Tools_Pcf7931ByteDescRfb,
            1 when col == 15 => Strings.Tools_Pcf7931ByteDescRlb,
            1 => Strings.Tools_Pcf7931ByteDescControl,
            _ => Strings.Tools_Pcf7931ByteDescUser,
        };
        return $"0x{addr:X2}: {label}";
    }

    private void RebuildPcf7931Chips()
    {
        if (_pcf7931Dump is not { } d)
        {
            Pcf7931BlockChips = [];
            return;
        }
        Pcf7931BlockChips = Enumerable.Range(0, Pcf7931Dump.BlockCount).Select(b =>
        {
            var valid = d.IsBlockValid(b);
            var prot = d.HasConfirmedBlock0 && d.IsBlockWriteProtected(b);
            var countPart = valid ? $"×{d.Copies[b]}" : "--";
            var detail = prot ? $"{countPart} WP" : countPart;
            return new Pcf7931BlockChip(b, $"B{b}", detail, valid, prot, b == Pcf7931SelectedBlock,
                ReactiveCommand.Create(() => { Pcf7931SelectedBlock = b; }));
        }).ToArray();
    }

    private static HexCellKind ClassifyPcf7931Byte(int row, int col) => row switch
    {
        0 => col < 7 ? HexCellKind.KeyA : col <= 8 ? HexCellKind.AccessBits : HexCellKind.Data,
        1 => col < 8 ? HexCellKind.Manufacturer : col >= 14 ? HexCellKind.AccessBits : HexCellKind.Data,
        _ => HexCellKind.Data,
    };

    private static HexBuffer CreatePcf7931SingleBlockBuffer(int block, byte[]? bytes)
    {
        var row = bytes is { Length: Pcf7931Dump.BlockSize } ? (byte[])bytes.Clone() : new byte[Pcf7931Dump.BlockSize];
        return new HexBuffer([row], Pcf7931Dump.BlockSize)
        {
            RowLabel = _ => $"Blk {block}",
            Classify = (_, col) => ClassifyPcf7931Byte(block, col),
            Describe = (_, col) => DescribePcf7931Byte(block, col),
        };
    }

    private void PopulatePcf7931BlockFields()
    {
        var bytes = _pcf7931Dump is { } d && d.IsBlockValid(Pcf7931SelectedBlock)
            ? d.GetBlock(Pcf7931SelectedBlock)
            : null;
        Pcf7931SingleBlockBuffer = CreatePcf7931SingleBlockBuffer(Pcf7931SelectedBlock, bytes);
        PopulatePcf7931ByteField();
    }

    private void PopulatePcf7931ByteField()
    {
        if (_pcf7931Dump is { } d && d.IsBlockValid(Pcf7931SelectedBlock))
            Pcf7931ByteData = d.GetBlock(Pcf7931SelectedBlock)[Pcf7931ByteIndex].ToString("X2");
    }

    private void OnPcf7931BufferChanged(object? sender, EventArgs e)
    {
        UpdatePcf7931EditCount();
        this.RaisePropertyChanged(nameof(Pcf7931DumpText));
    }

    private void UpdatePcf7931EditCount()
    {
        if (Pcf7931MemoryBuffer is not { } buf)
        {
            foreach (var rowVm in Pcf7931BlockRows) rowVm.EditedCount = 0;
            Pcf7931EditedByteCount = 0;
            return;
        }
        var total = 0;
        for (var r = 0; r < Pcf7931Dump.BlockCount; r++)
        {
            var rowCount = 0;
            if (buf.IsRead(r))
            {
                for (var c = 0; c < Pcf7931Dump.BlockSize; c++)
                {
                    if (buf.IsEdited((long)r * Pcf7931Dump.BlockSize + c)) rowCount++;
                }
            }
            if (r < Pcf7931BlockRows.Count) Pcf7931BlockRows[r].EditedCount = rowCount;
            total += rowCount;
        }
        Pcf7931EditedByteCount = total;
    }

    private void ResetPcf7931OnDisconnect()
    {
        IsPcf7931Supported = null;
        _pcf7931Cts?.Cancel();
        CancelPcf7931Confirm();
        ClearMessages();
        Pcf7931ProgressText = null;
        SetPcf7931Dump(null);
    }
}
