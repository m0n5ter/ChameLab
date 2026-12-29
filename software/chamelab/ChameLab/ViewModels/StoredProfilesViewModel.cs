using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Behaviors;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

public sealed class StoredProfileRow : ViewModelBase
{
    private readonly Action _changed;
    private HfProfileHeader? _header;
    private string? _contentKey;

    public StoredProfileRow(StoredHfCard? hf, LfCycleCard? lf, Action changed, ProfileMetadata? meta = null,
        SlotCardMatch? initialMatch = null)
    {
        Hf = hf;
        Lf = lf;
        Meta = meta ?? hf?.Meta;
        InitialMatch = initialMatch;
        _changed = changed;
    }

    internal StoredProfileRow(HfProfileHeader header, Action changed) : this(null, null, changed, header.Meta)
    {
        _header = header;
    }

    public StoredHfCard? Hf { get; private set; }
    internal HfProfileHeader Header => _header ??= new HfProfileHeader(Hf!.Key, Hf.Card.Type, Hf.Card.Uid,
        Hf.Card.Atqa, Hf.Card.Sak, (uint)Hf.FlashBytes, Meta);
    internal bool HasData => IsLf || Hf is not null;
    internal TagSpecificType Type => Lf?.Type ?? Header.Type;
    internal ushort Key => IsLf ? (ushort)0 : Header.Key;

    internal void SetData(StoredHfCard card)
    {
        Hf = card with { Meta = Meta };
        this.RaisePropertyChanged(nameof(HasData));
    }

    public LfCycleCard? Lf { get; private set; }
    public ProfileMetadata? Meta { get; private set; }
    internal SlotCardMatch? InitialMatch { get; }
    internal string? PreferredName => string.IsNullOrWhiteSpace(Meta?.Name) ? null : Meta!.Name;
    internal string? PreferredColor => ProfileMetadata.NormalizeColor(Meta?.Color);
    public string Title => Type.DisplayName();
    public string Uid => Convert.ToHexString(Lf?.Id ?? Header.Uid);
    internal int EncodedLength => HfCompactCodec.Encode(Hf!.Card).Length;
    public int FlashBytes => IsLf ? 22 : checked((int)Header.FlashBytes);
    public string Size => $"{FlashBytes} B";
    public bool IsLf => Lf is not null;
    public bool IsActive { get; private set; }
    public decimal FrequencyKHz
    {
        get => (Lf?.EffectiveFrequencyHz ?? LfFrequencies.DefaultHz) / 1000m;
        set
        {
            if (Lf is null || value is < 100 or > 160) return;
            var frequency = (int)decimal.Round(value * 1000m);
            if (frequency == Lf.EffectiveFrequencyHz) return;
            Lf = Lf with { FrequencyHz = frequency };
            _contentKey = null;
            this.RaisePropertyChanged();
            _changed();
        }
    }
    internal void SetActive(bool active)
    {
        if (IsActive == active) return;
        IsActive = active;
        this.RaisePropertyChanged(nameof(IsActive));
    }
    internal string ContentKey => _contentKey ??= IsLf
        ? $"{(ushort)Lf!.Type}:{Uid}:{Lf.EffectiveFrequencyHz}"
        : $"{(ushort)Type}:{Uid}:{FlashBytes}";

    internal void RefreshData(StoredProfileRow saved)
    {
        // An active record can change in place without changing its UID, key or size.
        if (IsLf || ReferenceEquals(_header, saved.Header)) return;
        _header = saved.Header;
        if (!HasData && !saved.HasData) return;
        Hf = saved.Hf;
        this.RaisePropertyChanged(nameof(HasData));
    }

    internal bool UpdateHfCard(HfCompactCard updated)
    {
        if (Hf is null || ReferenceEquals(Hf.Card, updated)) return false;
        Hf = Hf with { Key = 0, Card = updated };
        _header = null;
        _contentKey = null;
        return true;
    }

    internal void AdoptStorageKey(StoredProfileRow saved)
    {
        // An upload assigns a key to a pending card; its editor and contents stay the same.
        if (!IsLf && Key != saved.Key)
        {
            _header = saved.Header;
            _contentKey = null;
            if (Hf is not null) Hf = Hf with { Key = saved.Key, Meta = saved.Meta ?? Meta };
        }
        if (saved.Meta is { IsEmpty: false } && (Meta is null || !Meta.HasGuid || Meta != saved.Meta))
        {
            Meta = saved.Meta;
            this.RaisePropertyChanged(nameof(Meta));
        }
    }

    internal void AdoptLegacyLibraryMatch(CardSave match)
    {
        if (Meta is { HasGuid: true }) return;
        Meta = ProfileMetadata.FromCard(match);
        if (Hf is not null) Hf = Hf with { Meta = Meta };
        this.RaisePropertyChanged(nameof(Meta));
    }

    internal void ApplySlotNick(string? nick)
    {
        if (Meta is { HasGuid: true } || PreferredName is not null || string.IsNullOrWhiteSpace(nick)) return;
        Meta = new ProfileMetadata(null, nick, Meta?.Color);
        if (Hf is not null) Hf = Hf with { Meta = Meta };
    }

    internal ProfileMetadata EnsureMetaForSave()
    {
        var fallbackName = !string.IsNullOrWhiteSpace(Meta?.Name) ? Meta!.Name : $"{Title} {Uid}";
        var ensured = ProfileMetadata.EnsureGuid(Meta, fallbackName);
        if (Meta != ensured)
        {
            Meta = ensured;
            if (Hf is not null) Hf = Hf with { Meta = ensured };
            this.RaisePropertyChanged(nameof(Meta));
        }
        return ensured;
    }

    internal CardSave Preview()
    {
        if (Hf is { } hf) return StoredCardLists.ToCardSave(hf.Card, Meta);
        var card = new CardSave
        {
            Tag = Type,
            Uid = (Lf?.Id ?? Header.Uid).ToArray(),
            Name = !string.IsNullOrWhiteSpace(Meta?.Name) ? Meta!.Name : $"{Title} {Uid}",
        };
        if (Meta?.CardId is { } guid && guid != Guid.Empty) card.Id = guid.ToString();
        if (ProfileMetadata.NormalizeColor(Meta?.Color) is { } color) card.Color = color;
        return card;
    }
}

/// <summary>A stored card bank (HF or LF) supporting tap, timed in-field, and manual switching.</summary>
public sealed class StoredProfilesViewModel : PageViewModelBase, IReorderableList
{
    private readonly DeviceService _device;
    private readonly int _slot;
    private readonly bool _hf;
    private readonly Func<Task<bool>> _flushLegacy;
    private readonly Action _saved;
    private readonly Func<string>? _slotNick;
    private StoredProfileRow? _active;
    private HfProfileIndex? _savedHf;
    private LfCardList? _savedLf;
    private DeviceStorageStats? _stats;
    private uint _revision;
    private int _listGen;
    private int _modeGen;
    private bool _listDirty;
    private bool _modeDirty;
    private CardSwitchSettings _savedSwitch;
    private CardSwitchMode _switchMode;
    private decimal _dwellSeconds;
    private int _bursts;
    private decimal _silenceSeconds;
    private LfCycleCard[] _legacyLf = [];
    private int _legacyLfSelectedIndex;
    private CardSwitchSettings? _legacyLfSwitch;
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public StoredProfilesViewModel(DeviceService device, int slot, bool hf, Action choose, Action<CardSave> open,
        Func<Task<bool>> flushLegacy, Action saved, Func<string>? slotNick = null) : base(() => Strings.Profiles_Title, "cards")
    {
        _device = device; _slot = slot; _hf = hf; _flushLegacy = flushLegacy; _saved = saved;
        _slotNick = slotNick;
        _savedSwitch = CardSwitchSettings.Default(hf);
        ApplySwitchSettings(_savedSwitch, markDirty: false);
        AddCommand = ReactiveCommand.Create(choose);
        SaveCommand = ReactiveCommand.CreateFromTask(() => RunAsync(async () => { await SaveCoreAsync(); }));
        ReloadCommand = ReactiveCommand.CreateFromTask(() => RunAsync(async () =>
        {
            await _saveGate.WaitAsync();
            try { ClearDirty(); await RefreshFromDeviceAsync(applyListToUi: true, applyModeToUi: true); }
            finally { _saveGate.Release(); }
        }));
        UseCommand = ReactiveCommand.CreateFromTask(() => RunAsync(UseAsync));
        RemoveCommand = ReactiveCommand.Create(() => { if (Selected is { } row) Remove(row); });
        ClearCommand = ReactiveCommand.Create(() => { _active = null; Selected = null; Cards.Clear(); MarkListDirty(); ActiveCardChanged?.Invoke(); });
        OpenCommand = AsyncCommand(async () =>
        {
            if (Selected is { } row && await EnsureDataAsync(row)) open(row.Preview());
        });
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(IsBusy)) this.RaisePropertyChanged(nameof(CanSave));
        };
    }

    public ObservableCollection<StoredProfileRow> Cards { get; } = [];
    internal event Action<StoredProfileRow>? CardAdded;
    internal bool ReadEmulatorSettings { get; init; }
    internal SlotEmulatorSettings? SharedSettings => _savedHf?.Emulator;

    internal void AcknowledgeSettings(Mf1EmulatorSettings? mf1, Mf0EmulatorSettings? mf0)
    {
        if (_savedHf?.Emulator is { } current)
            _savedHf = _savedHf with { Emulator = new SlotEmulatorSettings(mf1 ?? current.Mf1, mf0 ?? current.Mf0) };
    }
    internal event Action? ActiveCardChanged;
    internal event Action<int>? RuntimePositionChanged;
    public string Header => $"{(_hf ? "HF" : "LF")} · {Strings.Profiles_Title}";
    public bool IsHf => _hf;
    public bool IsLf => !_hf;
    public bool Supported { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool SupportsSwitchMode { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool SupportsProfileMeta { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool HasStoredList { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool IsDirty => _listDirty || _modeDirty;
    public bool CanSave => IsDirty && !IsBusy && (!_listDirty || Budget?.Fit != StorageFit.Insufficient);
    public bool CanAdd => Cards.Count < ushort.MaxValue;
    public string? LastSaveError { get; private set; }
    public StoredProfileRow? ActiveCard => _active;
    public StoredProfileRow? Selected
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }
    public bool ShowSwitchMode => Supported && SupportsSwitchMode && Cards.Count > 1;
    public bool ShowSwitchTiming => ShowSwitchMode && _switchMode == CardSwitchMode.WhilePresent;
    public bool SwitchModePaused
    {
        get;
        internal set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(SwitchModePausedHint));
            this.RaisePropertyChanged(nameof(ShowModePerFieldHint));
            this.RaisePropertyChanged(nameof(ShowModeWhilePresentHint));
            this.RaisePropertyChanged(nameof(ShowModeManualHint));
        }
    }
    public string? SwitchModePausedHint => SwitchModePaused ? Strings.Slots_CyclePausedByDetectionHint : null;
    public bool ShowModePerFieldHint => !SwitchModePaused && ModePerField;
    public bool ShowModeWhilePresentHint => !SwitchModePaused && ModeWhilePresent;
    public bool ShowModeManualHint => !SwitchModePaused && ModeManual;
    public CardSwitchMode SwitchMode => _switchMode;
    public bool ModePerField
    {
        get => _switchMode == CardSwitchMode.PerField;
        set { if (value) SetSwitchMode(CardSwitchMode.PerField); }
    }
    public bool ModeWhilePresent
    {
        get => _switchMode == CardSwitchMode.WhilePresent;
        set { if (value) SetSwitchMode(CardSwitchMode.WhilePresent); }
    }
    public bool ModeManual
    {
        get => _switchMode == CardSwitchMode.Manual;
        set { if (value) SetSwitchMode(CardSwitchMode.Manual); }
    }
    public decimal DwellSeconds
    {
        get => _dwellSeconds;
        set
        {
            var clamped = Math.Clamp(decimal.Round(value, 1), 0.1m, 10.0m);
            if (_dwellSeconds == clamped) return;
            _dwellSeconds = clamped;
            this.RaisePropertyChanged();
            UpdateModeDirty();
        }
    }
    public int Bursts
    {
        get => _bursts;
        set
        {
            var clamped = Math.Clamp(value, CardSwitchSettings.LfBurstsMin, CardSwitchSettings.LfBurstsMax);
            if (_bursts == clamped) return;
            _bursts = clamped;
            this.RaisePropertyChanged();
            UpdateModeDirty();
        }
    }
    public decimal SilenceSeconds
    {
        get => _silenceSeconds;
        set
        {
            var clamped = Math.Clamp(decimal.Round(value, 1), 0m, CardSwitchSettings.MaxSilenceSteps / 10m);
            if (_silenceSeconds == clamped) return;
            _silenceSeconds = clamped;
            this.RaisePropertyChanged();
            UpdateModeDirty();
        }
    }
    public CardSwitchSettings CurrentSwitchSettings => new(
        _switchMode,
        _hf ? (int)decimal.Round(_dwellSeconds * 10m) : _bursts,
        (int)decimal.Round(_silenceSeconds * 10m));

    private void SetSwitchMode(CardSwitchMode mode)
    {
        if (_switchMode == mode) return;
        _switchMode = mode;
        RaiseSwitchProperties();
        UpdateModeDirty();
    }

    private void ApplySwitchSettings(CardSwitchSettings settings, bool markDirty)
    {
        var norm = settings.Normalize(_hf);
        _switchMode = norm.Mode;
        if (_hf) _dwellSeconds = norm.TimingPrimary / 10m;
        else _bursts = norm.TimingPrimary;
        _silenceSeconds = norm.SilenceSteps / 10m;
        RaiseSwitchProperties();
        if (markDirty) UpdateModeDirty();
    }

    private void UpdateModeDirty()
    {
        _modeGen++;
        _modeDirty = CurrentSwitchSettings != _savedSwitch;
        this.RaisePropertyChanged(nameof(IsDirty));
        RaiseState();
    }

    private void RaiseSwitchProperties()
    {
        foreach (var name in new[]
        {
            nameof(SwitchMode), nameof(ModePerField), nameof(ModeWhilePresent), nameof(ModeManual),
            nameof(ShowModePerFieldHint), nameof(ShowModeWhilePresentHint), nameof(ShowModeManualHint),
            nameof(DwellSeconds), nameof(Bursts), nameof(SilenceSeconds),
            nameof(ShowSwitchMode), nameof(ShowSwitchTiming),
        }) this.RaisePropertyChanged(name);
    }

    public ICommand AddCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand ReloadCommand { get; }
    public ICommand UseCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand OpenCommand { get; }

    public StorageBudget? Budget
    {
        get
        {
            if (_stats is null) return null;
            byte[] HfEntry(ushort key) => [(byte)(key >> 8), (byte)key];
            byte[] LfEntry(LfCycleCard card)
            {
                var entry = new byte[22];
                BinaryPrimitives.WriteUInt16BigEndian(entry, (ushort)card.Type);
                card.Id.CopyTo(entry, 2);
                BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(18), (uint)card.EffectiveFrequencyHz);
                return entry;
            }
            var oldEntries = _hf
                ? (_savedHf?.Cards ?? []).Select(card => HfEntry(card.Key)).ToArray()
                : (_savedLf?.Cards ?? []).Select(LfEntry).ToArray();
            var newEntries = _hf ? Cards.Select(row => HfEntry(row.Key)).ToArray() : Cards.Select(row => LfEntry(row.Lf!)).ToArray();
            var pages = StorageBudgetCalculator.ProfilePages(oldEntries, newEntries, _hf ? _savedHf?.IsStored == true : _savedLf is not null);
            var sizes = pages.PayloadSizes.ToList();
            long replaced = pages.ReplacedBytes;
            if (_hf)
            {
                sizes.AddRange(Cards.Where(row => row.Key == 0).Select(row => row.EncodedLength));
                if (_savedHf is { } old)
                {
                    var retained = Cards.Select(row => row.Key).ToHashSet();
                    replaced += old.Cards.Where(card => !retained.Contains(card.Key)).Sum(card => card.FlashBytes);
                }
            }
            else if (_savedLf is null) replaced += _stats.SlotLfBytes[_slot - 1];
            return StorageBudgetCalculator.Calculate(_stats, sizes, Math.Min(replaced, _stats.LiveBytes), (int)_stats.PageUsableBytes);
        }
    }

    public bool CanImport(CardSave card) => CanImport(card.Id, card.Tag, card.Uid);

    public bool CanImport(CardSummary card) => CanImport(card.Id, card.Tag, card.Uid);

    private bool CanImport(string id, TagSpecificType tag, byte[] uid) => IsCompatible(tag, uid) &&
        (!Guid.TryParse(id, out var guid) || guid == Guid.Empty || !Cards.Any(row => row.Meta?.CardId == guid));

    internal IEnumerable<CardSummary> ImportableCards(IEnumerable<CardSummary> cards)
    {
        var existingIds = Cards.Where(row => row.Meta is { HasGuid: true }).Select(row => row.Meta!.CardId!.Value).ToHashSet();
        return cards.Where(card => IsCompatible(card.Tag, card.Uid) &&
            (!Guid.TryParse(card.Id, out var guid) || !existingIds.Contains(guid)));
    }

    private bool IsCompatible(TagSpecificType tag, byte[] uid) => _hf ? tag.SenseType() == TagSenseType.Hf &&
        uid.Length is 4 or 7 or 10 && (HfCompactCodec.MemorySize(tag) > 0 || (ushort)tag is 3000 or 3001) :
        new LfCycleCard(ChameleonClient.SlotTypeFor(tag), uid).IsValid;

    internal void ApplySnapshot(StoredProfilesViewModel snapshot)
    {
        _stats = snapshot._stats;
        if (IsDirty || IsBusy) { RaiseState(); return; }
        Supported = snapshot.Supported;
        SupportsSwitchMode = snapshot.SupportsSwitchMode;
        SupportsProfileMeta = snapshot.SupportsProfileMeta;
        HasStoredList = snapshot.HasStoredList;
        _revision = snapshot._revision;
        _savedHf = snapshot._savedHf;
        _savedLf = snapshot._savedLf;
        _stats = snapshot._stats;
        _legacyLf = snapshot._legacyLf;
        _legacyLfSelectedIndex = snapshot._legacyLfSelectedIndex;
        _legacyLfSwitch = snapshot._legacyLfSwitch;
        _savedSwitch = snapshot._savedSwitch;
        ApplySwitchSettings(_savedSwitch, markDirty: false);
        var activeIndex = snapshot._active is null ? 0 : snapshot.Cards.IndexOf(snapshot._active);
        ReconcileRows(snapshot.Cards.Select(row => row.HasData
            ? new StoredProfileRow(row.Hf, row.Lf, MarkListDirty, row.Meta)
            : new StoredProfileRow(row.Header with { Meta = row.Meta }, MarkListDirty)), activeIndex);
        RaiseState();
        ActiveCardChanged?.Invoke();
    }

    private void ReconcileRows(IEnumerable<StoredProfileRow> incoming, int activeIndex)
    {
        var selected = Selected;
        var editingIndex = selected is null ? -1 : Cards.IndexOf(selected);
        var existing = Cards.GroupBy(row => (row.Key, row.ContentKey))
            .ToDictionary(group => group.Key, group => new Queue<StoredProfileRow>(group));
        var desired = incoming.Select(saved =>
        {
            var content = saved.ContentKey;
            var key = saved.Key;
            existing.TryGetValue((key, content), out var matching);
            if (matching is not { Count: > 0 }) return saved;
            var retained = matching.Dequeue();
            retained.AdoptStorageKey(saved);
            retained.RefreshData(saved);
            return retained;
        }).ToArray();
        var keep = desired.ToHashSet();
        var nextActive = desired.ElementAtOrDefault(activeIndex);
        var nextSelected = selected is not null && keep.Contains(selected) ? selected
            : desired.ElementAtOrDefault(editingIndex) ?? nextActive ?? desired.FirstOrDefault();
        if (nextSelected is not null && !ReferenceEquals(Selected, nextSelected) && Cards.Contains(nextSelected))
            Selected = nextSelected;
        for (var i = Cards.Count - 1; i >= 0; i--) if (!keep.Contains(Cards[i])) Cards.RemoveAt(i);
        for (var i = 0; i < desired.Length; i++)
        {
            if (i < Cards.Count && ReferenceEquals(Cards[i], desired[i])) continue;
            var oldIndex = Cards.IndexOf(desired[i]);
            if (oldIndex >= 0) Cards.Move(oldIndex, i);
            else Cards.Insert(i, desired[i]);
        }
        _active = nextActive;
        Selected = nextSelected;
    }

    public void Add(CardSave card, SlotCardMatch? initialMatch = null)
    {
        if (!CanAdd || !CanImport(card)) return;
        var meta = ProfileMetadata.FromCard(card);
        var row = _hf ? new StoredProfileRow(new StoredHfCard(0, HfCompactCodec.FromCardSave(card), meta), null, MarkListDirty, meta, initialMatch)
            : new StoredProfileRow(null, new LfCycleCard(ChameleonClient.SlotTypeFor(card.Tag), card.Uid.ToArray()), MarkListDirty, meta, initialMatch);
        if (_active is null)
        {
            _active = row;
            row.SetActive(true);
        }
        Cards.Add(row);
        Selected = row;
        MarkListDirty();
        CardAdded?.Invoke(row);
        ActiveCardChanged?.Invoke();
    }

    public void Remove(StoredProfileRow row)
    {
        var index = Cards.IndexOf(row);
        if (index < 0) return;
        var next = Cards.Count > 1 ? Cards[index + 1 < Cards.Count ? index + 1 : index - 1] : null;
        if (ReferenceEquals(_active, row))
        {
            row.SetActive(false);
            _active = next;
            _active?.SetActive(true);
        }
        if (ReferenceEquals(Selected, row)) Selected = next;
        Cards.RemoveAt(index);
        MarkListDirty();
        ActiveCardChanged?.Invoke();
    }

    internal async Task<bool> EnsureDataAsync(StoredProfileRow row, CancellationToken ct = default)
    {
        if (row.HasData) return true;
        ClearError();
        await _readGate.WaitAsync(ct);
        try
        {
            if (!Cards.Contains(row) || _device.Client is not { } client) return false;
            if (!row.HasData)
            {
                var header = row.Header;
                var card = await client.ReadHfProfileAsync(_slot, header, _revision, ct);
                ct.ThrowIfCancellationRequested();
                if (!Cards.Contains(row) || _device.Client != client || !ReferenceEquals(header, row.Header)) return false;
                row.SetData(SharedSettings is null ? card : card with { Card = HfCompactCodec.WithoutEmulatorSettings(card.Card) });
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportError(ex.Message);
            return false;
        }
        finally { _readGate.Release(); }
    }

    private async Task ReadMixedEmulatorSettingsAsync()
    {
        // Mixed lists show both settings panels. Only one representative of each type is needed.
        var mfc = Cards.FirstOrDefault(row => row.Type.IsMifareClassic());
        var ul = Cards.FirstOrDefault(row => row.Type.IsUltralight());
        if (mfc is null || ul is null) return;
        await EnsureDataAsync(_active?.Type.IsMifareClassic() == true ? _active : mfc);
        await EnsureDataAsync(_active?.Type.IsUltralight() == true ? _active : ul);
    }

    internal async Task<bool> LoadEmulatorCardsAsync(bool mfc, bool ul, CancellationToken ct)
    {
        foreach (var row in Cards.ToArray())
        {
            if ((mfc && row.Type.IsMifareClassic() || ul && row.Type.IsUltralight()) && !await EnsureDataAsync(row, ct))
                return false;
        }
        return true;
    }

    internal bool ApplyHfEmulatorSettings(Mf1EmulatorSettings? mf1, Mf0EmulatorSettings? mf0)
    {
        if (!_hf || (mf1 is null && mf0 is null)) return false;
        var changed = false;
        foreach (var row in Cards)
        {
            if (row.Hf is not { } stored) continue;
            var card = stored.Card;
            var updated = card.Type.IsMifareClassic() && mf1 is not null
                ? HfCompactCodec.WithMf1Settings(card, mf1)
                : card.Type.IsUltralight() && mf0 is not null
                    ? HfCompactCodec.WithMf0Settings(card, mf0)
                    : card;
            if (row.UpdateHfCard(updated)) changed = true;
        }
        if (changed) MarkListDirty();
        return changed;
    }

    private async Task AdoptStorageKeysOnlyAsync(ChameleonClient client, IEnumerable<StoredProfileRow> incoming)
    {
        if (!_hf) return;
        var usedKeys = Cards.Where(r => r.Key > 0).Select(r => r.Key).ToHashSet();
        var candidates = incoming.Where(row => row.Key > 0 && !usedKeys.Contains(row.Key)).ToList();
        foreach (var row in Cards.ToArray())
        {
            if (row.Hf is not { Key: 0 } pending) continue;
            foreach (var candidate in candidates.Where(item => item.ContentKey == row.ContentKey).ToArray())
            {
                // After a partial commit, equal UID and size alone cannot identify a pending upload.
                var stored = await client.ReadHfProfileAsync(_slot, candidate.Header, _revision);
                var expected = SharedSettings is null ? pending.Card : HfCompactCodec.WithoutEmulatorSettings(pending.Card);
                if (!HfCompactCodec.Encode(expected).AsSpan().SequenceEqual(HfCompactCodec.Encode(stored.Card))) continue;
                row.AdoptStorageKey(candidate);
                candidates.Remove(candidate);
                break;
            }
        }
    }

    public Task LoadAsync(LfCycleCard[]? legacyLf = null, int legacyLfSelectedIndex = 0, CardSwitchSettings? legacyLfSwitch = null,
        bool refreshStats = true, Func<Task<LfCardList>>? readLegacyLf = null) =>
        IsBusy || IsDirty ? Task.CompletedTask : RunAsync(async () =>
        {
            await _saveGate.WaitAsync();
            try
            {
                if (IsDirty) return;
                await RefreshFromDeviceAsync(applyListToUi: true, applyModeToUi: true, legacyLf, legacyLfSelectedIndex, legacyLfSwitch, refreshStats, readLegacyLf);
            }
            finally { _saveGate.Release(); }
        });

    internal void SetStorageStats(DeviceStorageStats? stats)
    {
        _stats = stats;
        RaiseState();
    }

    private async Task RefreshFromDeviceAsync(bool applyListToUi, bool applyModeToUi,
        LfCycleCard[]? legacyLf = null, int legacyLfSelectedIndex = 0, CardSwitchSettings? legacyLfSwitch = null,
        bool refreshStats = true, Func<Task<LfCardList>>? readLegacyLf = null)
    {
        if (_device.Client is not { } client) return;
        var startListGen = _listGen;
        var startModeGen = _modeGen;
        if (legacyLf is not null)
        {
            _legacyLf = legacyLf;
            _legacyLfSelectedIndex = Math.Clamp(legacyLfSelectedIndex, 0, Math.Max(0, legacyLf.Length - 1));
        }
        if (legacyLfSwitch is not null) _legacyLfSwitch = legacyLfSwitch;
        var supported = _hf ? await client.SupportsManualHfProfilesAsync() : await client.SupportsManualLfProfilesAsync();
        if (!supported) { Supported = false; return; }
        SupportsSwitchMode = await client.SupportsProfileModeAsync(_hf);
        SupportsProfileMeta = await client.SupportsProfileMetaAsync(_hf);
        int activeIndex;
        StoredProfileRow[] incoming;
        if (_hf)
        {
            _savedHf = await client.GetHfProfileIndexAsync(_slot);
            _revision = _savedHf?.Revision ?? 0;
            HasStoredList = _savedHf?.IsStored == true;
            _savedSwitch = _savedHf?.Switch ?? CardSwitchSettings.DefaultHf;
            activeIndex = _savedHf?.SelectedIndex ?? 0;
            if (HasStoredList && (_savedHf?.Cards.Length ?? 0) > 1 && _savedSwitch.Mode != CardSwitchMode.Manual)
            {
                try
                {
                    if (await client.GetHfProfilePositionAsync(_slot) is { } pos && pos.Count == _savedHf!.Cards.Length)
                        activeIndex = pos.SelectedIndex;
                }
                catch (ChameleonException) { }
            }
            incoming = (_savedHf?.Cards ?? []).Select(card => new StoredProfileRow(card, MarkListDirty)).ToArray();
        }
        else
        {
            _savedLf = await client.GetLfProfilesAsync(_slot);
            if (_savedLf is null && readLegacyLf is not null)
            {
                // Read the legacy cards before publishing the profile rows or synchronizing the slot side.
                var legacy = await readLegacyLf();
                _legacyLf = legacy.Cards;
                _legacyLfSelectedIndex = Math.Clamp(legacy.SelectedIndex, 0, Math.Max(0, legacy.Cards.Length - 1));
                _legacyLfSwitch = legacy.Switch;
            }
            _revision = _savedLf?.Revision ?? 0;
            HasStoredList = _savedLf is not null;
            _savedSwitch = _savedLf?.EffectiveSwitch ?? _legacyLfSwitch ?? CardSwitchSettings.DefaultLf;
            activeIndex = _savedLf?.SelectedIndex ?? _legacyLfSelectedIndex;
            if (HasStoredList && (_savedLf?.Cards.Length ?? 0) > 1 && _savedSwitch.Mode != CardSwitchMode.Manual)
            {
                try
                {
                    if (await client.GetLfProfilePositionAsync(_slot) is { } pos && pos.Count == _savedLf!.Cards.Length)
                        activeIndex = pos.SelectedIndex;
                }
                catch (ChameleonException) { }
            }
            var lfCards = _savedLf?.Cards ?? _legacyLf;
            var lfMeta = _savedLf?.Metadata;
            incoming = lfCards.Select((card, i) => new StoredProfileRow(null, card, MarkListDirty,
                lfMeta is not null && i < lfMeta.Length ? lfMeta[i] : null)).ToArray();
        }
        if (applyListToUi && !_listDirty && _listGen == startListGen)
        {
            // A slot nickname identifies a card only when the band holds a single legacy profile.
            if (incoming.Length == 1) incoming[0].ApplySlotNick(_slotNick?.Invoke());
            ReconcileRows(incoming, activeIndex);
            if (ReadEmulatorSettings && SharedSettings is null) await ReadMixedEmulatorSettingsAsync();
        }
        else
            await AdoptStorageKeysOnlyAsync(client, incoming);
        if (applyModeToUi && !_modeDirty && _modeGen == startModeGen)
            ApplySwitchSettings(_savedSwitch, markDirty: false);
        else
        {
            var modeDirty = CurrentSwitchSettings != _savedSwitch;
            if (_modeDirty != modeDirty)
            {
                _modeDirty = modeDirty;
                this.RaisePropertyChanged(nameof(IsDirty));
            }
        }
        // Switch the editor only after its rows are ready, including legacy fallback data.
        Supported = true;
        if (refreshStats)
            _stats = await TryRefreshStorageStatsAsync(client);
        RaiseState();
        ActiveCardChanged?.Invoke();
    }

    private async Task<DeviceStorageStats?> TryRefreshStorageStatsAsync(ChameleonClient client)
    {
        try { return await _device.RefreshStorageStatsAsync(client); }
        catch (Exception ex) when (ex is ChameleonException or InvalidDataException)
        {
            DiagnosticLog.Record("Storage statistics unavailable", ex);
            return null;
        }
    }

    internal bool CanRefreshRuntimePosition =>
        Supported && HasStoredList && Cards.Count > 1 && _switchMode != CardSwitchMode.Manual && !IsDirty && !IsBusy;

    internal async Task RefreshRuntimePositionAsync(CancellationToken ct = default)
    {
        if (!CanRefreshRuntimePosition || _device.Client is not { } client) return;
        CardProfilePosition? pos = null;
        try
        {
            await client.WithSlotLockAsync(async () =>
            {
                await client.Connection.TryRunWhenIdleAsync(async () =>
                {
                    if (await client.GetActiveSlotAsync(ct) != _slot) return;
                    pos = _hf ? await client.GetHfProfilePositionAsync(_slot, ct) : await client.GetLfProfilePositionAsync(_slot, ct);
                });
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (ChameleonException) { return; }
        if (pos is null || ct.IsCancellationRequested || !ReferenceEquals(_device.Client, client)) return;
        ApplyRuntimePosition(pos);
    }

    internal void ApplyRuntimePosition(CardProfilePosition pos)
    {
        if (!CanRefreshRuntimePosition || pos.Count != Cards.Count || pos.Revision != _revision) return;
        SetRuntimePosition(pos.SelectedIndex);
    }

    internal void ApplyLegacyRuntimePosition(int index, int count)
    {
        if (_hf || !Supported || HasStoredList || IsDirty || IsBusy || count != Cards.Count) return;
        SetRuntimePosition(index);
    }

    private void SetRuntimePosition(int index)
    {
        var row = Cards.ElementAtOrDefault(index);
        if (row is null || ReferenceEquals(_active, row)) return;
        _active = row;
        RaiseState();
        RuntimePositionChanged?.Invoke(index);
    }

    private void MarkListDirty() { _listGen++; _listDirty = true; this.RaisePropertyChanged(nameof(IsDirty)); RaiseState(); }
    private void ClearDirty()
    {
        if (!_listDirty && !_modeDirty) return;
        _listDirty = false;
        _modeDirty = false;
        this.RaisePropertyChanged(nameof(IsDirty));
    }
    private void RaiseState()
    {
        foreach (var row in Cards) row.SetActive(ReferenceEquals(row, _active));
        foreach (var property in new[] { nameof(CanSave), nameof(CanAdd), nameof(CanReorder), nameof(ActiveCard),
                     nameof(Budget), nameof(ShowSwitchMode), nameof(ShowSwitchTiming) })
            this.RaisePropertyChanged(property);
    }

    public async Task<bool> SavePendingAsync()
    {
        if (!IsDirty) return true;
        LastSaveError = null;
        var saved = false;
        var ran = false;
        await RunAsync(async () =>
        {
            ran = true;
            try { saved = await SaveCoreAsync(); }
            catch (Exception exception) { LastSaveError = exception.Message; ReportError(exception.Message); }
        });
        if (!ran && IsDirty)
        {
            try { saved = await SaveCoreAsync(); }
            catch (Exception exception) { LastSaveError = exception.Message; ReportError(exception.Message); }
        }
        return saved;
    }

    private async Task<bool> SaveCoreAsync(bool force = false)
    {
        await _saveGate.WaitAsync();
        try { return await SaveCoreLockedAsync(force); }
        finally { _saveGate.Release(); }
    }

    private async Task<bool> SaveCoreLockedAsync(bool force)
    {
        var didSave = false;
        while (true)
        {
            if ((!IsDirty && !force) || _device.Client is not { } client)
                return !IsDirty;
            if (!await _flushLegacy()) return false;
            if ((!IsDirty && !force) || _device.Client is not { } activeClient)
                return !IsDirty;
            client = activeClient;
            var saveListGen = _listGen;
            var saveModeGen = _modeGen;
            var rowsSnapshot = Cards.ToArray();
            var selected = Math.Max(0, _active is null ? 0 : Array.IndexOf(rowsSnapshot, _active));
            var desiredSwitch = CurrentSwitchSettings;
            var modeOnly = !_listDirty && !force && _modeDirty && HasStoredList && SupportsSwitchMode;
            var sense = _hf ? TagSenseType.Hf : TagSenseType.Lf;
            var metaToWrite = !modeOnly && SupportsProfileMeta && rowsSnapshot.Length > 0
                ? rowsSnapshot.Select(row => row.EnsureMetaForSave()).ToArray()
                : null;
            var hfCardsToWrite = !modeOnly && _hf
                ? rowsSnapshot.Select(row => new HfProfileWrite(row.Key, row.Hf?.Card, row.Meta)).ToArray()
                : null;
            var lfCardsToWrite = !modeOnly && !_hf
                ? rowsSnapshot.Select(row => row.Lf!).ToArray()
                : null;
            var wroteToDevice = false;
            var newRevision = _revision;
            ushort[]? assignedHfKeys = null;
            var switchWritten = false;
            var sharedSettings = SharedSettings;
            try
            {
                await client.WithSlotLockAsync(async () =>
                {
                    if (modeOnly)
                    {
                        wroteToDevice = true;
                        try
                        {
                            if (_hf) await client.SetHfProfileModeAsync(_slot, _revision, desiredSwitch);
                            else await client.SetLfProfileModeAsync(_slot, _revision, desiredSwitch);
                        }
                        catch (ChameleonException ex) when (ex.Status == Status.StateConflict)
                        {
                            throw new ChameleonException(Strings.Profiles_Changed, Status.StateConflict);
                        }
                        newRevision = _revision + 1;
                        switchWritten = true;
                        return;
                    }
                    var wasEmpty = _hf ? (_savedHf?.Cards.Length ?? 0) == 0 : (_savedLf?.Cards.Length ?? _legacyLf.Length) == 0;
                    _stats = await TryRefreshStorageStatsAsync(client);
                    RaiseState();
                    if (Budget?.Fit == StorageFit.Insufficient) throw new InvalidOperationException(Strings.Profiles_Insufficient);
                    var needSwitchWrite = SupportsSwitchMode &&
                        (HasStoredList ? desiredSwitch != _savedSwitch : desiredSwitch != CardSwitchSettings.Default(_hf));
                    var switchToWrite = needSwitchWrite ? desiredSwitch : null;
                    wroteToDevice = true;
                    try
                    {
                        if (_hf)
                        {
                            var result = await client.SetHfProfileEntriesAsync(_slot, hfCardsToWrite!,
                                selected, _revision, switchToWrite, _stats);
                            newRevision = result.Revision;
                            assignedHfKeys = result.Keys;
                        }
                        else
                        {
                            newRevision = await client.SetLfProfilesWithResultAsync(_slot,
                                new LfCardList(lfCardsToWrite!, selected, _revision, Switch: switchToWrite, Metadata: metaToWrite), _stats);
                        }
                    }
                    catch (ChameleonException ex) when (ex.Status == Status.StateConflict)
                    {
                        throw new ChameleonException(Strings.Profiles_Changed, Status.StateConflict);
                    }
                    switchWritten = needSwitchWrite || !HasStoredList;
                    if (rowsSnapshot.Length == 0)
                    {
                        await client.SetSlotEnableAsync(_slot, sense, false);
                        try { await client.DeleteSlotNickAsync(_slot, sense); } catch (ChameleonException) { }
                    }
                    else
                    {
                        if (wasEmpty || !HasStoredList)
                            await client.SetSlotEnableAsync(_slot, sense, true);
                        var activeRow = rowsSnapshot[selected];
                        var nick = ChameleonClient.SlotNickFor(activeRow.Preview());
                        if (!string.IsNullOrEmpty(nick))
                            try { await client.SetSlotNickAsync(_slot, sense, nick); } catch (ChameleonException) { }
                    }
                    await client.SaveSlotConfigAsync();
                    if (sharedSettings is not null && hfCardsToWrite?.Any(card => card.Key == 0) == true)
                        sharedSettings = await client.GetSharedHfSettingsAsync(_slot);
                });
            }
            catch
            {
                // A multi-step write (pages -> metadata -> mode) may have advanced the device revision
                // before failing; resync revision and keys without discarding user edits.
                if (wroteToDevice)
                {
                    try { await RefreshFromDeviceAsync(applyListToUi: false, applyModeToUi: false, refreshStats: false); }
                    catch { }
                }
                throw;
            }
            force = false;
            didSave = true;
            _revision = newRevision;
            if (switchWritten) _savedSwitch = desiredSwitch;
            if (modeOnly)
            {
                if (_hf && _savedHf is not null) _savedHf = _savedHf with { Revision = newRevision, Switch = desiredSwitch };
                else if (!_hf && _savedLf is not null) _savedLf = _savedLf with { Revision = newRevision, Switch = desiredSwitch };
            }
            else
            {
                HasStoredList = true;
                if (_hf)
                {
                    var committedCards = new HfProfileHeader[rowsSnapshot.Length];
                    for (var i = 0; i < rowsSnapshot.Length; i++)
                    {
                        var meta = metaToWrite is not null ? metaToWrite[i] : rowsSnapshot[i].Meta;
                        var committed = rowsSnapshot[i].Header with { Key = assignedHfKeys![i], Meta = meta };
                        committedCards[i] = committed;
                        rowsSnapshot[i].AdoptStorageKey(new StoredProfileRow(committed, MarkListDirty));
                    }
                    _savedHf = new HfProfileIndex(committedCards, selected, newRevision, true, _savedSwitch, sharedSettings);
                }
                else
                {
                    _savedLf = new LfCardList(lfCardsToWrite!, selected, newRevision, _savedSwitch, metaToWrite);
                }
            }
            var listStillClean = _listGen == saveListGen;
            var modeStillClean = _modeGen == saveModeGen;
            var wasDirty = IsDirty;
            if (listStillClean) _listDirty = false;
            if (modeStillClean) _modeDirty = false;
            if (!modeStillClean) _modeDirty = CurrentSwitchSettings != _savedSwitch;
            if (wasDirty != IsDirty) this.RaisePropertyChanged(nameof(IsDirty));
            if (!modeOnly && !IsDirty)
                _stats = await TryRefreshStorageStatsAsync(client);
            RaiseState();
            ActiveCardChanged?.Invoke();
            if (!IsDirty) break;
        }
        if (didSave) _saved();
        return true;
    }

    private async Task UseAsync()
    {
        if (Selected is null || _device.Client is not { } client) return;
        var target = Selected;
        await _saveGate.WaitAsync();
        try
        {
            if (!await SaveCoreLockedAsync(force: !HasStoredList)) return;
            if (!await _flushLegacy()) return;
            var index = Cards.IndexOf(target);
            if (index < 0) return;
            var sense = _hf ? TagSenseType.Hf : TagSenseType.Lf;
            var activeCard = Cards[index].Preview();
            try
            {
                await client.WithSlotLockAsync(async () =>
                {
                    try
                    {
                        if (_hf) await client.SelectHfProfileAsync(_slot, _revision, index);
                        else await client.SelectLfProfileAsync(_slot, _revision, index);
                    }
                    catch (ChameleonException ex) when (ex.Status == Status.StateConflict)
                    {
                        throw new ChameleonException(Strings.Profiles_Changed, Status.StateConflict);
                    }
                    var nick = ChameleonClient.SlotNickFor(activeCard);
                    if (!string.IsNullOrEmpty(nick))
                        try { await client.SetSlotNickAsync(_slot, sense, nick); } catch (ChameleonException) { }
                    await client.SaveSlotConfigAsync();
                });
            }
            catch (ChameleonException ex) when (ex.Status == Status.StateConflict)
            {
                try { await RefreshFromDeviceAsync(applyListToUi: false, applyModeToUi: false, refreshStats: false); }
                catch { }
                throw;
            }
            _revision++;
            if (_hf && _savedHf is not null) _savedHf = _savedHf with { SelectedIndex = index, Revision = _revision };
            else if (!_hf && _savedLf is not null) _savedLf = _savedLf with { SelectedIndex = index, Revision = _revision };
            if (Cards.Contains(target)) _active = target;
            RaiseState();
            ActiveCardChanged?.Invoke();
            _saved();
        }
        finally { _saveGate.Release(); }
    }

    public bool CanReorder => Cards.Count > 1 && !IsBusy;
    public IList ReorderItems => Cards;
    public string ReorderKey(object item) => ((StoredProfileRow)item).GetHashCode().ToString();
    public void OpenItem(object item) => Selected = (StoredProfileRow)item;
    public void MoveItem(int from, int to)
    {
        if (from < 0 || to < 0 || from >= Cards.Count || to >= Cards.Count) return;
        Cards.Move(from, to);
        MarkListDirty();
    }
    public void CommitOrder() { }
}
