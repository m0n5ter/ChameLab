using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media;
using ChameLab.Converters;
using ChameLab.Localization;
using ChameLab.Models;
using ReactiveUI;

namespace ChameLab.ViewModels;

/// <summary>One card row shown in a slot's HF or LF card list and its selected-card editor.</summary>
public abstract class SlotCardViewModel : ViewModelBase
{
    private readonly SlotCardSectionViewModel _section;

    protected SlotCardViewModel(SlotCardSectionViewModel section)
    {
        _section = section;
    }

    public abstract string Title { get; }
    public virtual string FrequencyPrefix => string.Empty;
    public virtual string FrequencyPrefixSeparator => string.Empty;
    public abstract string Subtitle { get; }
    public abstract IBrush ColorBrush { get; }
    public abstract bool HasReadCard { get; }
    public bool IsReading
    {
        get;
        internal set => this.RaiseAndSetIfChanged(ref field, value);
    }
    public abstract bool HasMatch { get; }
    public virtual bool HasChangedMatch => false;
    public virtual string MatchStatus => Strings.Slots_MatchUnknown;
    public virtual bool IsFullMatch => HasMatch;
    public virtual bool IsDataChanged => false;
    public virtual bool IsKeysChanged => false;
    public virtual bool IsUnknownCard => !HasMatch;
    public virtual bool IsCurrentCycleCard => false;
    public virtual CardParserResultsViewModel? ParserResults => null;
    public virtual string SizeLabel => string.Empty;

    public abstract string EditLabel { get; }
    public abstract string EditTip { get; }
    public abstract string SaveLabel { get; }
    public abstract string SaveTip { get; }

    public ICommand AddCommand => _section.AddCommand;
    public bool CanAdd => _section.CanAdd;
    public abstract ICommand OpenCommand { get; }
    public abstract ICommand SaveCommand { get; }
    public abstract ICommand RemoveCommand { get; }
    public virtual bool CanUse => false;
    public virtual ICommand? UseCommand => null;
    public virtual ICommand? UpdateCommand => null;
    public virtual ICommand? CompareCommand => null;

    public virtual bool SupportsFrequency => false;
    public virtual IReadOnlyList<LfFrequencyPreset> FrequencyOptions => [];
    public virtual LfFrequencyPreset? SelectedFrequencyOption { get => null; set { } }
    public virtual bool IsCustomFrequency => false;
    public virtual decimal FrequencyKHz { get => LfFrequencies.DefaultHz / 1000m; set { } }

    internal void RaiseCanAdd() => this.RaisePropertyChanged(nameof(CanAdd));
}

/// <summary>Common list + selected-card editor section shared by the HF and LF slot panes.</summary>
public abstract class SlotCardSectionViewModel : ViewModelBase
{
    internal event Action<CardSave>? CardSaved;
    internal void OnCardSaved(CardSave card) => CardSaved?.Invoke(card);

    public abstract string Label { get; }
    public abstract bool IsHf { get; }
    public abstract bool IsLf { get; }
    public abstract string Band { get; }
    public virtual bool ShowCount => false;
    public virtual string CountLabel => string.Empty;

    public abstract ObservableCollection<SlotCardViewModel> Cards { get; }
    public abstract SlotCardViewModel? SelectedCard { get; set; }
    public bool HasSelectedCard => SelectedCard is not null;
    public virtual CardParserResultsViewModel? ParserResults => null;
    public virtual SlotCardViewModel? RevealCard => null;
    public bool HasCards => Cards.Count > 0;
    public abstract bool CanAdd { get; }
    public virtual bool CanReorder => false;
    public abstract ICommand AddCommand { get; }
    public virtual bool IsBusy => false;
    public virtual bool HasPendingChanges => false;
    public virtual string? Error => null;
    public virtual ICommand? RetrySaveCommand => null;
    public virtual bool CanSave => false;
}

public sealed class HfSlotCardViewModel : SlotCardViewModel
{
    private readonly SlotSideViewModel _side;

    internal HfSlotCardViewModel(SlotSideViewModel side, SlotCardSectionViewModel section)
        : base(section)
    {
        _side = side;
        ParserResults.ScheduleParse(_side.SlotCard);
    }

    public override CardParserResultsViewModel ParserResults { get; } = new();

    public override string Title => _side.Match?.Name ?? _side.Name;

    public override string Subtitle => _side.Match?.Summary
        ?? (_side.SlotCard is { Uid.Length: > 0 } card
            ? $"{_side.TypeLabel} · UID {Hex.Spaced(card.Uid)}"
            : _side.TypeLabel);

    public override IBrush ColorBrush => _side.Match?.ColorBrush
        ?? HexBrushConverter.Brush(_side.SlotCard?.Color ?? CardSave.DefaultColor)
        ?? Brushes.OrangeRed;

    public override bool HasReadCard => _side.HasReadCard;
    public override bool HasMatch => _side.HasMatch;
    public override bool HasChangedMatch => _side.HasChangedMatch;
    public override string MatchStatus => _side.MatchStatus;
    public override bool IsFullMatch => _side.IsFullMatch;
    public override bool IsDataChanged => _side.IsDataChanged;
    public override bool IsKeysChanged => _side.IsKeysChanged;
    public override bool IsUnknownCard => _side.IsUnknownCard;
    public override string EditLabel => _side.EditLabel;
    public override string EditTip => _side.EditTip;
    public override string SaveLabel => _side.SaveLabel;
    public override string SaveTip => _side.SaveTip;

    public override ICommand OpenCommand => _side.OpenCardCommand;
    public override ICommand SaveCommand => _side.SaveToLibraryCommand;
    public override ICommand RemoveCommand => _side.ClearCommand;
    public override ICommand? UpdateCommand => _side.UpdateSavedCommand;
    public override ICommand? CompareCommand => _side.CompareCommand;

    internal Task EnsureParsedAsync() => ParserResults.ParseAsync(_side.SlotCard);

    internal void Refresh()
    {
        foreach (var name in new[]
                 {
                     nameof(Title), nameof(Subtitle), nameof(ColorBrush), nameof(HasReadCard),
                     nameof(HasMatch), nameof(HasChangedMatch), nameof(MatchStatus), nameof(IsFullMatch),
                     nameof(IsDataChanged), nameof(IsKeysChanged), nameof(IsUnknownCard),
                     nameof(EditLabel), nameof(EditTip),
                     nameof(SaveLabel), nameof(SaveTip), nameof(CanAdd),
                 })
            this.RaisePropertyChanged(name);
        ParserResults.ScheduleParse(_side.SlotCard);
    }
}

/// <summary>HF slot card section (currently holds at most one card, rendered identically to LF).</summary>
public sealed class HfSlotListViewModel : SlotCardSectionViewModel
{
    private readonly SlotSideViewModel _side;
    private readonly HfSlotCardViewModel _card;

    public HfSlotListViewModel(SlotSideViewModel side)
    {
        _side = side;
        AddCommand = side.PickCommand;
        _card = new HfSlotCardViewModel(side, this);
        Sync();
    }

    public override string Label => _side.Label;
    public override bool IsHf => true;
    public override bool IsLf => false;
    public override string Band => _side.Band;
    public override ObservableCollection<SlotCardViewModel> Cards { get; } = [];
    public override CardParserResultsViewModel ParserResults => _card.ParserResults;

    public override SlotCardViewModel? SelectedCard
    {
        get;
        set
        {
            if (value is null && HasCards)
            {
                if (field is not null && Cards.Contains(field)) return;
                value = Cards[0];
            }

            if (ReferenceEquals(field, value)) return;
            field = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(HasSelectedCard));
        }
    }

    public override bool CanAdd => !_side.HasCard;
    public override ICommand AddCommand { get; }

    internal Task EnsureParsedAsync() => _side.HasCard ? _card.EnsureParsedAsync() : Task.CompletedTask;

    internal void Sync()
    {
        if (!_side.HasCard)
        {
            if (Cards.Count > 0) Cards.Clear();
            SelectedCard = null;
        }
        else
        {
            if (Cards.Count == 0)
            {
                Cards.Add(_card);
                SelectedCard = _card;
            }
            else if (SelectedCard is null)
            {
                SelectedCard = _card;
            }
            _card.Refresh();
        }
        this.RaisePropertyChanged(nameof(HasCards));
        this.RaisePropertyChanged(nameof(CanAdd));
    }
}
