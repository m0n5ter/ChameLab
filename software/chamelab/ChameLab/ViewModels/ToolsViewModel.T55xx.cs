using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

public sealed partial class ToolsViewModel
{
    public T55xxKeySelectionViewModel T55xxKeys => T55xxSettings.Keys;
    private DictionaryLibrary _dictionaries = null!;
    private CancellationTokenSource? _t55xxCts;
    private Task _t55xxRun = Task.CompletedTask;

    /// <summary>The recovered password, as bytes; null when the tag has none or nothing was found.</summary>
    private byte[]? _t55xxFoundKeyBytes;

    /// <summary>The new password set on the tag, as bytes; null when unprotected or not set.</summary>
    private byte[]? _t55xxSetKeyBytes;

    private void InitT55xx(DictionaryLibrary dictionaries, IObservable<bool> idle)
    {
        _dictionaries = dictionaries;
        T55xxSettings = new(dictionaries);
        OpenT55xxCommand = ReactiveCommand.Create(() => { Tool = SniffTool.T55xx; }, idle);
        TryT55xxCommand = ReactiveCommand.CreateFromTask(StartT55xxAsync,
            this.WhenAnyValue(x => x.IsBusy, x => x.IsConnected, x => x.IsT55xxSupported,
                x => x.IsT55xxRunning,
                (busy, connected, supported, running) => !busy && !running && connected && supported != false)
                .CombineLatest(T55xxSettings.WhenAnyValue(x => x.ReadyToStart, x => x.NewKeyError,
                    (ready, error) => ready && error is null), (available, ready) => available && ready));
        CancelT55xxCommand = ReactiveCommand.Create(() => _t55xxCts?.Cancel(),
            this.WhenAnyValue(x => x.IsT55xxRunning));
        SaveT55xxKeyToNewDictionaryCommand = AsyncCommand(SaveT55xxKeyToNewDictionaryAsync);
        SaveT55xxKeyToFileCommand = ReactiveCommand.CreateFromTask(SaveT55xxKeyToFileAsync);
        dictionaries.Changed += () => DispatchOrRun(RebuildT55xxKeysTargets);
        dictionaries.StateChanged += () => { if (_dictionaries.IsReady) DispatchOrRun(RebuildT55xxKeysTargets); };
        RebuildT55xxKeysTargets();
    }

    public ICommand OpenT55xxCommand { get; private set; } = null!;
    public ICommand TryT55xxCommand { get; private set; } = null!;
    public ICommand CancelT55xxCommand { get; private set; } = null!;
    public ICommand SaveT55xxKeyToNewDictionaryCommand { get; private set; } = null!;
    public ICommand SaveT55xxKeyToFileCommand { get; private set; } = null!;
    public ObservableCollection<DumpKeySourceViewModel> T55xxKeySources => T55xxKeys.Sources;

    public bool? IsT55xxSupported
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsT55xxUnsupported));
        }
    }
    public bool IsT55xxUnsupported => IsT55xxSupported == false;
    public bool IsT55xxRunning { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public T55xxPasswordSettingsViewModel T55xxSettings { get; private set; } = null!;
    public double T55xxProgress { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? T55xxProgressText { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? T55xxResult { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// <summary>No key matched: the Found and New rows read "Not found" / "Not set" in danger.</summary>
    public bool T55xxNoMatch { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// <summary>The tag's original UID, as hex.</summary>
    public string? T55xxUid { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// <summary>The matching key, as hex (or a note when the tag has no password).</summary>
    public string? T55xxFoundKey { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// <summary>The new key that was set, as hex (shown green).</summary>
    public string? T55xxSetKey { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    // ---- Save the recovered key (as the card editor saves its keys) ----

    /// <summary>The saved dictionaries, each a choice of where to add the recovered key.</summary>
    public ObservableCollection<KeysTargetViewModel> T55xxKeysTargets { get; } = [];
    public bool HasT55xxKeysTargets => T55xxKeysTargets.Count > 0;

    /// <summary>At least one password (old or new) is available to save.</summary>
    public bool CanSaveT55xxKey => _t55xxFoundKeyBytes is not null || _t55xxSetKeyBytes is not null;

    private IReadOnlyList<byte[]> T55xxActionKeys()
    {
        var keys = new List<byte[]>(2);
        if (_t55xxFoundKeyBytes is { Length: 4 } oldKey)
            keys.Add(oldKey);
        if (_t55xxSetKeyBytes is { Length: 4 } newKey &&
            (keys.Count == 0 || !keys[0].AsSpan().SequenceEqual(newKey)))
            keys.Add(newKey);
        return keys;
    }

    internal static string FormatKeysText(IEnumerable<byte[]> keys) =>
        string.Concat(keys.Select(k => Convert.ToHexString(k) + "\n"));

    /// <summary>The recovered and new passwords, one hex key per line, for the clipboard; null when there are none.</summary>
    public string? T55xxFoundKeyText() => T55xxActionKeys() is { Count: > 0 } keys ? FormatKeysText(keys) : null;

    public void NotifyKeysCopied(int count) =>
        Notify(string.Format(Strings.Cards_KeysCopied, Loc.Plural(Strings.Plural_Keys, count)));

    private static string DictionaryDisplayName(DictionarySummary dict) =>
        string.IsNullOrWhiteSpace(dict.Name) ? Strings.Common_Untitled : dict.Name;

    private void RebuildT55xxKeysTargets() => RunAsyncOrSyncInTests(RebuildT55xxKeysTargetsAsync);

    private Task RebuildT55xxKeysTargetsAsync() => RebuildKeysTargetsCoreAsync(
        T55xxKeysTargets, nameof(HasT55xxKeysTargets),
        summary => AddKeysToDictionaryAsync(summary, T55xxActionKeys()));

    private async Task RebuildKeysTargetsCoreAsync(
        ObservableCollection<KeysTargetViewModel> targets,
        string hasTargetsProperty,
        Func<DictionarySummary, Task> onPick)
    {
        targets.Clear();
        if (_dictionaries.IsReady)
        {
            var summaries = await _dictionaries.GetAllSummariesAsync();
            foreach (var d in summaries)
            {
                var summary = d;
                targets.Add(new KeysTargetViewModel(new DictionaryItemViewModel(summary),
                    ReactiveCommand.CreateFromTask(() => onPick(summary))));
            }
        }
        this.RaisePropertyChanged(hasTargetsProperty);
    }

    private async Task AddKeysToDictionaryAsync(DictionarySummary summary, IReadOnlyList<byte[]> keys)
    {
        if (keys.Count == 0 || !_dictionaries.IsReady) return;
        int added;
        try { added = await _dictionaries.AppendKeysAsync(summary.Id, keys); }
        catch (Exception ex) { ReportError(ex.Message); return; }
        if (added == 0)
            Notify(string.Format(Strings.Cards_KeysAlreadyInDictionary, DictionaryDisplayName(summary)));
        else
            Notify(string.Format(Strings.Cards_KeysAddedTo, Loc.Plural(Strings.Plural_Keys, added), DictionaryDisplayName(summary)));
    }

    private Task SaveT55xxKeyToNewDictionaryAsync() =>
        SaveKeysToNewDictionaryCoreAsync(T55xxActionKeys(), Strings.Tools_T55xxPassword);

    private async Task SaveKeysToNewDictionaryCoreAsync(IReadOnlyList<byte[]> keys, string baseName)
    {
        if (keys.Count == 0 || !_dictionaries.IsReady) return;
        var name = await _dictionaries.FreeNameAsync(baseName);
        var dict = new KeyDictionary { Name = name, Keys = keys.Select(k => k.ToArray()).ToList() };
        try { await _dictionaries.AddAsync(dict); }
        catch (Exception ex) { ReportError(ex.Message); return; }
        Notify(string.Format(Strings.Cards_KeysSavedToNewDictionary, Loc.Plural(Strings.Plural_Keys, keys.Count), name));
    }

    private Task SaveT55xxKeyToFileAsync() =>
        SaveKeysToFileCoreAsync(T55xxActionKeys(), "t55xx-key.dic");

    private Task SaveKeysToFileCoreAsync(IReadOnlyList<byte[]> keys, string defaultFileName) => RunAsync(async () =>
    {
        if (keys.Count == 0) return;
        var data = System.Text.Encoding.UTF8.GetBytes(FormatKeysText(keys));
        var name = await StorageService.SaveAsync(Strings.Cards_ExportKeysTitle, defaultFileName, data, "dic");
        if (name is not null) Notify(string.Format(Strings.Common_SavedFile, name));
    });

    private void RebuildT55xxKeySources() => T55xxKeys.Refresh();

    private Task StartT55xxAsync()
    {
        if (IsBusy || IsT55xxRunning) return Task.CompletedTask;
        _t55xxRun = RunAwakeAsync(async () =>
        {
            var client = _device.Client ?? throw new InvalidOperationException(Strings.Common_ConnectFirst);
            // Either the one password the user knows, or every key from the chosen dictionaries.
            if (T55xxSettings.KnowKey && !T55xxSettings.ReadyToStart) throw new FormatException(Strings.Common_Password4Bytes);
            var keys = await T55xxSettings.BuildOldKeysAsync();
            // The scanned tag's own learned password rides along only while the known keys are chosen.
            var useKnownKeys = !T55xxSettings.KnowKey && T55xxSettings.Keys.IncludeKnownCardKeys && _dictionaries.IsReady;
            // Keep preserves protection; Clear removes password protection; Set uses the entered key or the default.
            if (T55xxSettings.NewKeyError is not null) throw new FormatException(T55xxSettings.NewKeyError);
            var target = T55xxSettings.BuildNewKey();
            var keepPassword = T55xxSettings.KeepKey;
            var clearPassword = T55xxSettings.ClearKey;
            using var cts = new CancellationTokenSource();
            _t55xxCts = cts;
            IsT55xxRunning = true;
            T55xxResult = null;
            T55xxFoundKey = null;
            _t55xxFoundKeyBytes = null;
            _t55xxSetKeyBytes = null;
            this.RaisePropertyChanged(nameof(CanSaveT55xxKey));
            T55xxUid = null;
            T55xxSetKey = null;
            T55xxNoMatch = false;
            T55xxProgress = 0;
            T55xxProgressText = string.Format(Strings.Tools_T55xxProgress, 0, keys.Count);
            try
            {
                var result = await T55xxPasswordRecovery.RecoverAsync(client, keys, target, (done, total) =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        T55xxProgress = total == 0 ? 0 : 100.0 * done / total;
                        T55xxProgressText = string.Format(Strings.Tools_T55xxProgress, done, total);
                    }), original => Dispatcher.UIThread.Post(() =>
                        T55xxUid = Hex.Spaced(original.Id)),
                    key => Dispatcher.UIThread.Post(() =>
                    {
                        _t55xxFoundKeyBytes = key;
                        T55xxFoundKey = key is null ? Strings.Tools_T55xxUnprotected : Hex.Spaced(key);
                        this.RaisePropertyChanged(nameof(CanSaveT55xxKey));
                    }), knownPassword: null,
                    cts.Token, keepPassword, clearPassword,
                    knownPasswordAsync: useKnownKeys ? original => _dictionaries.KnownKeys.T55xxPasswordForIdAsync(original.Id) : null);
                if (result is not null)
                {
                    try
                    {
                        if (result.NewKey is not null)
                            await _dictionaries.KnownKeys.RememberT55xxPasswordAsync(result.Card.Id, result.NewKey, result.Card.Type);
                        else
                            await _dictionaries.KnownKeys.ForgetT55xxPasswordAsync(result.Card.Id);
                    }
                    catch (Exception ex) { ReportError(string.Format(Strings.Cards_CouldNotSavePassword, ex.Message)); }
                }
                if (result is null) ScanFeedback.Missed();
                else ScanFeedback.Found();
                Dispatcher.UIThread.Post(() =>
                {
                    if (result is null)
                    {
                        // No key matched: spell it out on the Found/New rows in danger, not as a sentence.
                        T55xxNoMatch = true;
                        T55xxFoundKey = Strings.Tools_T55xxNotFound;
                        T55xxSetKey = Strings.Tools_T55xxNotSet;
                    }
                    else
                    {
                        _t55xxFoundKeyBytes = result.Key;
                        _t55xxSetKeyBytes = result.NewKey;
                        T55xxResult = Strings.Tools_T55xxComplete;
                        T55xxSetKey = keepPassword ? null
                            : result.NewKey is { } written ? Hex.Spaced(written)
                            : Strings.Tools_T55xxUnprotected;
                        T55xxProgress = 100;
                        this.RaisePropertyChanged(nameof(CanSaveT55xxKey));
                    }
                });
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                T55xxResult = Strings.Tools_T55xxCancelled;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ScanFeedback.Missed();
                throw;
            }
            finally
            {
                _t55xxCts = null;
                IsT55xxRunning = false;
                // The outcome shows in the result area; the progress bar is done, so it goes.
                Dispatcher.UIThread.Post(() => T55xxProgressText = null);
            }
        });
        return _t55xxRun;
    }

    public override async Task OnDeactivatedAsync()
    {
        if (CardWriter is { IsWriteDialogOpen: true } writer) await writer.CloseWriteDialogAsync();
        PluginEditor.Suspend();
        if (PluginDialogs.IsOpen) _consoleCts?.Cancel();
        PluginDialogs.CancelActive();
        _pluginImportCts?.Cancel();
        await _pluginImportTask;
        _pluginCts?.Cancel();
        await _pluginRun;
        CancelGen4Confirm();
        CancelPcf7931Confirm();
        _t55xxCts?.Cancel();
        _pcf7931Cts?.Cancel();
        await _t55xxRun;
        await _pcf7931Run;
    }
}
