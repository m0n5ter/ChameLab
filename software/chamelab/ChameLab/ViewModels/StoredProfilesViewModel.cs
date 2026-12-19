using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Buffers.Binary;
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
    public StoredProfileRow(StoredHfCard? hf, LfCycleCard? lf, Action changed)
    {
        Hf = hf;
        Lf = lf;
        _changed = changed;
    }
    public StoredHfCard? Hf { get; private set; }
    public LfCycleCard? Lf { get; private set; }
    public string Title => (Hf?.Card.Type ?? Lf!.Type).DisplayName();
    public string Uid => Convert.ToHexString(Hf?.Card.Uid ?? Lf!.Id);
    public string Size => $"{(Hf?.FlashBytes ?? 22)} B";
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
    internal string ContentKey => Hf is { } hf ? Convert.ToBase64String(HfCompactCodec.Encode(hf.Card))
        : $"{(ushort)Lf!.Type}:{Convert.ToHexString(Lf.Id)}:{Lf.EffectiveFrequencyHz}";

    internal void AdoptStorageKey(StoredProfileRow saved)
    {
        // An upload assigns a key to a pending card; its editor and contents stay the same.
        if (Hf is { } current && saved.Hf is { } stored && current.Key != stored.Key)
            Hf = current with { Key = stored.Key };
    }
    internal CardSave Card() => Hf is { } hf ? StoredCardLists.ToCardSave(hf.Card)
        : new CardSave { Tag = Lf!.Type, Uid = Lf.Id.ToArray(), Name = $"{Title} {Uid}" };
}

/// <summary>A manually selected card bank. Edits are staged until its Save action or navigation flush.</summary>
public sealed class StoredProfilesViewModel : PageViewModelBase, IReorderableList
{
    private readonly DeviceService _device;
    private readonly int _slot;
    private readonly bool _hf;
    private readonly Func<Task<bool>> _flushLegacy;
    private readonly Action _saved;
    private StoredProfileRow? _active;
    private HfCardList? _savedHf;
    private LfCardList? _savedLf;
    private DeviceStorageStats? _stats;
    private uint _revision;
    private bool _dirty;
    private LfCycleCard[] _legacyLf = [];
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public StoredProfilesViewModel(DeviceService device, int slot, bool hf, Action choose, Action<CardSave> open,
        Func<Task<bool>> flushLegacy, Action saved) : base(() => Strings.Profiles_Title, "cards")
    {
        _device = device; _slot = slot; _hf = hf; _flushLegacy = flushLegacy; _saved = saved;
        AddCommand = ReactiveCommand.Create(choose);
        SaveCommand = ReactiveCommand.CreateFromTask(() => RunAsync(async () => { await SaveCoreAsync(); }));
        ReloadCommand = ReactiveCommand.CreateFromTask(() => RunAsync(async () => { ClearDirty(); await LoadCoreAsync(); }));
        UseCommand = ReactiveCommand.CreateFromTask(() => RunAsync(UseAsync));
        RemoveCommand = ReactiveCommand.Create(() => { if (Selected is { } row) Remove(row); });
        ClearCommand = ReactiveCommand.Create(() => { Cards.Clear(); _active = null; Selected = null; MarkDirty(); });
        OpenCommand = ReactiveCommand.Create(() => { if (Selected is { } row) open(row.Card()); });
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(IsBusy)) this.RaisePropertyChanged(nameof(CanSave));
        };
    }

    public ObservableCollection<StoredProfileRow> Cards { get; } = [];
    public string Header => $"{(_hf ? "HF" : "LF")} · {Strings.Profiles_Title}";
    public bool Supported { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool HasStoredList { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool IsDirty => _dirty;
    public bool CanSave => _dirty && !IsBusy && Budget?.Fit != StorageFit.Insufficient;
    public bool CanAdd => Cards.Count < ushort.MaxValue;
    public string? LastSaveError { get; private set; }
    public StoredProfileRow? Selected
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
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
            byte[] HfEntry(StoredHfCard card) => [(byte)(card.Key >> 8), (byte)card.Key];
            byte[] LfEntry(LfCycleCard card)
            {
                var entry = new byte[22];
                BinaryPrimitives.WriteUInt16BigEndian(entry, (ushort)card.Type);
                card.Id.CopyTo(entry, 2);
                BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(18), (uint)card.EffectiveFrequencyHz);
                return entry;
            }
            var oldEntries = _hf ? (_savedHf?.Cards ?? []).Select(HfEntry).ToArray() : (_savedLf?.Cards ?? []).Select(LfEntry).ToArray();
            var newEntries = _hf ? Cards.Select(row => HfEntry(row.Hf!)).ToArray() : Cards.Select(row => LfEntry(row.Lf!)).ToArray();
            var pages = StorageBudgetCalculator.ProfilePages(oldEntries, newEntries, _hf ? _savedHf?.IsStored == true : _savedLf is not null);
            var sizes = pages.PayloadSizes.ToList();
            long replaced = pages.ReplacedBytes;
            if (_hf)
            {
                sizes.AddRange(Cards.Where(row => row.Hf!.Key == 0).Select(row => HfCompactCodec.Encode(row.Hf!.Card).Length));
                if (_savedHf is { IsStored: true } old)
                {
                    var retained = Cards.Select(row => row.Hf!.Key).ToHashSet();
                    replaced += old.Cards.Where(card => !retained.Contains(card.Key)).Sum(card => card.FlashBytes);
                }
            }
            else if (_savedLf is null) replaced += _stats.SlotLfBytes[_slot - 1];
            return StorageBudgetCalculator.Calculate(_stats, sizes, Math.Min(replaced, _stats.LiveBytes), (int)_stats.PageUsableBytes);
        }
    }
    public string DeltaText => Budget is { } budget
        ? string.Format(Strings.Profiles_DeltaFormat, budget.NewRecordBytes - (budget.ProjectedFreeBytes - budget.PeakFreeBytes)) : "";
    public string BudgetText => Budget?.Fit switch
    {
        StorageFit.Fits => Strings.Profiles_Fits,
        StorageFit.Insufficient => Strings.Profiles_Insufficient,
        _ => Strings.Profiles_Uncertain,
    };

    public bool CanImport(CardSave card) => _hf ? card.Sense == TagSenseType.Hf &&
        card.Uid.Length is 4 or 7 or 10 && (HfCompactCodec.MemorySize(card.Tag) > 0 || (ushort)card.Tag is 3000 or 3001) :
        new LfCycleCard(ChameleonClient.SlotTypeFor(card.Tag), card.Uid).IsValid;

    public bool CanImport(CardSummary card) => CanImport(new CardSave { Tag = card.Tag, Uid = card.Uid });

    internal void ApplySnapshot(StoredProfilesViewModel snapshot)
    {
        _stats = snapshot._stats;
        if (_dirty || IsBusy) { RaiseState(); return; }
        Supported = snapshot.Supported;
        HasStoredList = snapshot.HasStoredList;
        _revision = snapshot._revision;
        _savedHf = snapshot._savedHf;
        _savedLf = snapshot._savedLf;
        _stats = snapshot._stats;
        _legacyLf = snapshot._legacyLf;
        var activeIndex = snapshot._active is null ? 0 : snapshot.Cards.IndexOf(snapshot._active);
        ReconcileRows(snapshot.Cards.Select(row => new StoredProfileRow(row.Hf, row.Lf, MarkDirty)), activeIndex);
        RaiseState();
    }

    private void ReconcileRows(IEnumerable<StoredProfileRow> incoming, int activeIndex)
    {
        var selected = Selected;
        var editingIndex = selected is null ? -1 : Cards.IndexOf(selected);
        var existing = Cards.GroupBy(row => (row.Hf?.Key ?? 0, row.ContentKey))
            .ToDictionary(group => group.Key, group => new Queue<StoredProfileRow>(group));
        var desired = incoming.Select(saved =>
        {
            var content = saved.ContentKey;
            var key = saved.Hf?.Key ?? 0;
            if ((!existing.TryGetValue((key, content), out var matching) || matching.Count == 0) && key != 0)
                existing.TryGetValue((0, content), out matching);
            if (matching is not { Count: > 0 }) return saved;
            var retained = matching.Dequeue();
            retained.AdoptStorageKey(saved);
            return retained;
        }).ToArray();
        var keep = desired.ToHashSet();
        for (var i = Cards.Count - 1; i >= 0; i--) if (!keep.Contains(Cards[i])) Cards.RemoveAt(i);
        for (var i = 0; i < desired.Length; i++)
        {
            if (i < Cards.Count && ReferenceEquals(Cards[i], desired[i])) continue;
            var oldIndex = Cards.IndexOf(desired[i]);
            if (oldIndex >= 0) Cards.Move(oldIndex, i);
            else Cards.Insert(i, desired[i]);
        }
        _active = Cards.ElementAtOrDefault(activeIndex);
        Selected = selected is not null && keep.Contains(selected) ? selected
            : Cards.ElementAtOrDefault(editingIndex) ?? _active ?? Cards.FirstOrDefault();
    }

    public void Add(CardSave card)
    {
        if (!CanAdd || !CanImport(card)) return;
        var row = _hf ? new StoredProfileRow(new StoredHfCard(0, HfCompactCodec.FromCardSave(card)), null, MarkDirty)
            : new StoredProfileRow(null, new LfCycleCard(ChameleonClient.SlotTypeFor(card.Tag), card.Uid.ToArray()), MarkDirty);
        Cards.Add(row);
        _active ??= row;
        Selected = row;
        MarkDirty();
    }

    public void Remove(StoredProfileRow row)
    {
        var index = Cards.IndexOf(row);
        if (index < 0) return;
        Cards.RemoveAt(index);
        if (ReferenceEquals(_active, row)) _active = Cards.ElementAtOrDefault(Math.Min(index, Cards.Count - 1));
        if (ReferenceEquals(Selected, row)) Selected = Cards.ElementAtOrDefault(Math.Min(index, Cards.Count - 1));
        MarkDirty();
    }

    public Task LoadAsync(LfCycleCard[]? legacyLf = null) => IsBusy || _dirty ? Task.CompletedTask : RunAsync(() => LoadCoreAsync(legacyLf));

    private async Task LoadCoreAsync(LfCycleCard[]? legacyLf = null)
    {
        if (_dirty || _device.Client is not { } client) return;
        _legacyLf = legacyLf ?? _legacyLf;
        Supported = _hf ? await client.SupportsManualHfProfilesAsync() : await client.SupportsManualLfProfilesAsync();
        if (!Supported) return;
        if (_hf)
        {
            _savedHf = await client.GetHfProfilesAsync(_slot);
            _revision = _savedHf?.Revision ?? 0;
            HasStoredList = _savedHf?.IsStored == true;
            ReconcileRows((_savedHf?.Cards ?? []).Select(card => new StoredProfileRow(card, null, MarkDirty)), _savedHf?.SelectedIndex ?? 0);
        }
        else
        {
            _savedLf = await client.GetLfProfilesAsync(_slot);
            _revision = _savedLf?.Revision ?? 0;
            HasStoredList = _savedLf is not null;
            ReconcileRows((_savedLf?.Cards ?? _legacyLf).Select(card => new StoredProfileRow(null, card, MarkDirty)), _savedLf?.SelectedIndex ?? 0);
        }
        _stats = await _device.RefreshStorageStatsAsync(client);
        RaiseState();
    }

    private void MarkDirty() { _dirty = true; this.RaisePropertyChanged(nameof(IsDirty)); RaiseState(); }
    private void ClearDirty()
    {
        if (!_dirty) return;
        _dirty = false;
        this.RaisePropertyChanged(nameof(IsDirty));
    }
    private void RaiseState()
    {
        foreach (var row in Cards) row.SetActive(ReferenceEquals(row, _active));
        foreach (var property in new[] { nameof(CanSave), nameof(CanAdd), nameof(CanReorder),
                     nameof(Budget), nameof(BudgetText), nameof(DeltaText) }) this.RaisePropertyChanged(property);
    }

    public async Task<bool> SavePendingAsync()
    {
        if (!_dirty) return true;
        LastSaveError = null;
        var saved = false;
        await RunAsync(async () =>
        {
            try { saved = await SaveCoreAsync(); }
            catch (Exception exception) { LastSaveError = exception.Message; ReportError(exception.Message); }
        });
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
        if ((!_dirty && !force) || _device.Client is not { } client) return !_dirty;
        if (!await _flushLegacy()) return false;
        var selected = Math.Max(0, _active is null ? 0 : Cards.IndexOf(_active));
        await client.WithSlotLockAsync(async () =>
        {
            if (_hf) _savedHf = await client.GetHfProfilesAsync(_slot);
            else _savedLf = await client.GetLfProfilesAsync(_slot);
            var currentRevision = _hf ? _savedHf?.Revision ?? 0 : _savedLf?.Revision ?? 0;
            if (currentRevision != _revision) throw new ChameleonException(Strings.Profiles_Changed, Status.StateConflict);
            _stats = await _device.RefreshStorageStatsAsync(client);
            RaiseState();
            if (Budget?.Fit == StorageFit.Insufficient) throw new InvalidOperationException(Strings.Profiles_Insufficient);
            if (_hf) await client.SetHfProfilesAsync(_slot, new HfCardList(Cards.Select(row => row.Hf!).ToArray(), selected, _revision));
            else await client.SetLfProfilesAsync(_slot, new LfCardList(Cards.Select(row => row.Lf!).ToArray(), selected, _revision));
            if (!HasStoredList && Cards.Count > 0)
                await client.SetSlotEnableAsync(_slot, _hf ? TagSenseType.Hf : TagSenseType.Lf, true);
            await client.SaveSlotConfigAsync();
        });
        ClearDirty();
        await LoadCoreAsync();
        _saved();
        return true;
    }

    private async Task UseAsync()
    {
        if (Selected is null || _device.Client is not { } client) return;
        var index = Cards.IndexOf(Selected);
        if (!await SaveCoreAsync(force: !HasStoredList)) return;
        if (!await _flushLegacy()) return;
        await client.WithSlotLockAsync(async () =>
        {
            if (_hf) await client.SelectHfProfileAsync(_slot, _revision, index);
            else await client.SelectLfProfileAsync(_slot, _revision, index);
        });
        await LoadCoreAsync();
        _saved();
    }

    public bool CanReorder => Cards.Count > 1 && !IsBusy;
    public IList ReorderItems => Cards;
    public string ReorderKey(object item) => ((StoredProfileRow)item).GetHashCode().ToString();
    public void OpenItem(object item) => Selected = (StoredProfileRow)item;
    public void MoveItem(int from, int to)
    {
        if (from < 0 || to < 0 || from >= Cards.Count || to >= Cards.Count) return;
        Cards.Move(from, to);
        MarkDirty();
    }
    public void CommitOrder() { }
}
