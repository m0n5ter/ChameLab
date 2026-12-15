using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

/// <summary>An identity field that differs, as shown above the blocks.</summary>
public sealed record CompareFieldRow(string Label, string A, string B);

/// <summary>The side of the dump comparison a card is chosen for.</summary>
public enum CompareSide { None, A, B }

/// <summary>
/// The dump comparison tool: two cards, each a saved card or a dump file, compared block by block
/// (MIFARE Classic) or page by page (Ultralight / NTAG).
/// </summary>
public sealed partial class ToolsViewModel
{
    private CardLibrary _cards = null!;
    private DumpComparison? _comparison;
    private CompareSide _pickingSide;
    // Cards read from dump files: not in the library, so not followed by its changes.
    private readonly HashSet<CardSave> _compareFiles = new(ReferenceEqualityComparer.Instance);

    public ICommand OpenCompareCommand { get; private set; } = null!;
    public ICommand ChooseCompareACommand { get; private set; } = null!;
    public ICommand ChooseCompareBCommand { get; private set; } = null!;
    public ICommand CloseComparePickerCommand { get; private set; } = null!;
    public ICommand CompareFileCommand { get; private set; } = null!;
    public ICommand CompareClearCommand { get; private set; } = null!;

    private void InitCompare(CardLibrary cards)
    {
        _cards = cards;
        OpenCompareCommand = ReactiveCommand.Create(() => { Tool = SniffTool.Compare; });
        ChooseCompareACommand = ReactiveCommand.Create(() => OpenComparePicker(CompareSide.A));
        ChooseCompareBCommand = ReactiveCommand.Create(() => OpenComparePicker(CompareSide.B));
        CloseComparePickerCommand = ReactiveCommand.Create(CloseComparePicker);
        CompareFileCommand = ReactiveCommand.CreateFromTask(CompareFileAsync);
        CompareClearCommand = ReactiveCommand.Create(() =>
        {
            CompareA = null;
            CompareB = null;
            _compareFiles.Clear();
        });
        _cards.Changed += () => DispatchOrRun(() => _ = OnCardsChangedAsync());
        _cards.StateChanged += () => DispatchOrRun(() => _ = OnCardsStateChangedAsync());
    }

    public bool IsCompare => _tool == SniffTool.Compare;

    /// <summary>Compare a saved card with a transient slot snapshot, without saving the snapshot.</summary>
    public void OpenComparison(CardSave saved, CardSave slot)
    {
        CloseComparePicker();
        _compareFiles.Clear();
        _compareFiles.Add(slot);
        CompareA = saved;
        CompareB = slot;
        Tool = SniffTool.Compare;
    }

    /// <summary>Side A: a saved card or a card read from a dump file.</summary>
    public CardSave? CompareA
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseSide();
        }
    }

    /// <summary>Side B: a saved card or a card read from a dump file.</summary>
    public CardSave? CompareB
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseSide();
        }
    }

    public CardItemViewModel? CompareItemA => CompareA is { } card ? new CardItemViewModel(card) : null;
    public CardItemViewModel? CompareItemB => CompareB is { } card ? new CardItemViewModel(card) : null;
    public bool HasCompareA => CompareA is not null;
    public bool HasCompareB => CompareB is not null;
    public bool HasCompareSide => CompareA is not null || CompareB is not null;

    /// <summary>Only the blocks that differ are listed (the default); otherwise every block.</summary>
    public bool CompareOnlyDifferences
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseComparison();
        }
    } = true;

    public bool HasComparison => _comparison is not null;

    public string? CompareSummary
    {
        get
        {
            if (_comparison is not { } c) return null;
            if (c.IsSame) return Strings.Compare_Identical;
            var pages = CompareA?.Tag.IsUltralight() == true;
            return string.Format(pages ? Strings.Compare_PagesDiffer : Strings.Compare_BlocksDiffer,
                c.DifferentBlocks, c.Blocks.Count, c.DifferentBytes);
        }
    }

    public IReadOnlyList<CompareFieldRow> CompareFields => _comparison?.Fields.Select(f => new CompareFieldRow(
        f.Field switch
        {
            DumpField.Type => Strings.Cards_Type,
            DumpField.Uid => "UID",
            DumpField.Sak => "SAK",
            DumpField.Atqa => "ATQA",
            DumpField.UltralightVersion => Strings.Sniff_Version,
            DumpField.UltralightSignature => Strings.Cards_Signature,
            DumpField.UltralightCounters => Strings.Cards_Counters,
            _ => "ATS",
        }, f.A, f.B)).ToList() ?? (IReadOnlyList<CompareFieldRow>)[];

    public bool HasCompareFields => _comparison?.Fields.Count > 0;

    /// <summary>
    /// Both dumps in one read-only hex view: each block (page) as a row of A over a row of B, labeled by
    /// its number and side, the bytes that differ marked; MIFARE Classic sectors under their headings.
    /// </summary>
    public Controls.HexBuffer? CompareMemory
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasCompareMemory));
        }
    }

    public bool HasCompareMemory => CompareMemory is not null;

    private Controls.HexBuffer? BuildCompareMemory()
    {
        if (_comparison is not { } c) return null;
        var classic = CompareA?.Tag.IsMifareClassic() == true;
        var length = classic ? 16 : 4;
        var blocks = c.Blocks.Where(b => !CompareOnlyDifferences || b.Differs).ToList();
        if (blocks.Count == 0) return null;
        var rows = new List<byte[]>(blocks.Count * 2);
        foreach (var b in blocks)
        {
            rows.Add(Fit(b.A, length));
            rows.Add(Fit(b.B, length));
        }
        int Sector(int row) => MifareClassic.SectorOfBlock(blocks[row / 2].Index);
        // A sector starts at its first block, or (only differences shown) at the first block listed in it.
        bool StartsSector(int row) => classic && row % 2 == 0 && (row == 0 || Sector(row) != Sector(row - 2));
        return new Controls.HexBuffer(rows, length)
        {
            IsReadOnly = true,
            RowLabel = row => $"{blocks[row / 2].Index:D3} {(row % 2 == 0 ? 'A' : 'B')}",
            StartsGroup = row => classic ? StartsSector(row) : row % 2 == 0 && row > 0,
            GroupHeader = row =>
            {
                if (!StartsSector(row)) return null;
                var sector = Sector(row);
                var first = MifareClassic.SectorFirstBlock(sector);
                return (string.Format(Strings.Common_SectorN, sector),
                    string.Format(Strings.Cards_BlocksRange, first, first + MifareClassic.BlocksInSector(sector) - 1));
            },
            Marked = (row, col) => blocks[row / 2].ByteDiffers(col),
        };
    }

    /// <summary>A block as a row of the hex view: empty (unread) stays empty, others padded or cut to the row length.</summary>
    private static byte[] Fit(byte[]? block, int length) =>
        block is not { Length: > 0 } ? []
        : block.Length == length ? block
        : block.Concat(new byte[Math.Max(0, length - block.Length)]).Take(length).ToArray();

    // ---- Choosing a card -------------------------------------------------

    /// <summary>The dialog choosing the card of one side is open.</summary>
    public bool IsComparePicking => _pickingSide != CompareSide.None;

    public string ComparePickerTitle => _pickingSide == CompareSide.B ? Strings.Compare_ChooseB : Strings.Compare_ChooseA;

    /// <summary>
    /// The saved cards with a dump the side can take (see <see cref="PickerKind"/>), but the other side's
    /// card. A new list each time the dialog opens, so its search starts over.
    /// </summary>
    public ObservableCollection<CardItemViewModel> ComparePickerCards
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = [];

    public string ComparePickerEmptyText => PickerKind() is null ? Strings.Compare_NoDumps : Strings.Compare_NoCards;

    /// <summary>Picking a card in the dialog puts it on the side being chosen.</summary>
    public CardItemViewModel? ComparePickerSelected
    {
        get => null;
        set
        {
            var side = _pickingSide;
            if (value is null || side == CompareSide.None) return;
            // The list is still committing the selection: emptying it now would break that.
            var items = ComparePickerCards;
            Dispatcher.UIThread.Post(() => _ = SelectCompareCardAsync(value, side, items));
        }
    }

    private async Task SelectCompareCardAsync(CardItemViewModel item, CompareSide side, ObservableCollection<CardItemViewModel> items)
    {
        if (_pickingSide != side || !ReferenceEquals(ComparePickerCards, items)) return;
        try
        {
            CloseComparePicker();
            var card = item.LoadedCard ?? (_cards.IsReady ? await _cards.GetCardAsync(item.Id) : null);
            if (card is not null && IsCompare && ReferenceEquals(ComparePickerCards, items)) SetSide(side, card);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Comparison card load failed", ex);
            ReportError(ex.Message);
        }
    }

    private CardSave? OtherSide(CompareSide side) => side switch
    {
        CompareSide.A => CompareB,
        CompareSide.B => CompareA,
        _ => null,
    };

    /// <summary>A card can be compared: it has a dump of a memory the comparison reads.</summary>
    private static bool HasDump(CardSave card) =>
        (card.Tag.IsMifareClassic() || card.Tag.IsUltralight()) && card.Data.Any(d => d.Length > 0);

    /// <summary>
    /// The card the side being chosen must match: the other side's while only that one is chosen. With
    /// both or neither chosen, any dump fits (a card of another kind then clears the other side).
    /// </summary>
    private CardSave? PickerKind() =>
        (_pickingSide == CompareSide.A ? CompareA : CompareB) is null ? OtherSide(_pickingSide) : null;

    private static bool HasDump(CardSummary card) =>
        (card.Tag.IsMifareClassic() || card.Tag.IsUltralight()) && card.HasData;

    private bool Fits(CardSummary card) =>
        HasDump(card) && OtherSide(_pickingSide)?.Id != card.Id
        && (PickerKind() is not { } kind || DumpComparison.CanCompare(card.Tag, kind.Tag));

    private void OpenComparePicker(CompareSide side)
    {
        _pickingSide = side;
        ComparePickerCards = [];
        RebuildComparePicker();
        this.RaisePropertyChanged(nameof(ComparePickerTitle));
        this.RaisePropertyChanged(nameof(ComparePickerEmptyText));
        this.RaisePropertyChanged(nameof(IsComparePicking));
    }

    private void CloseComparePicker()
    {
        _pickingSide = CompareSide.None;
        ComparePickerCards.Clear();
        this.RaisePropertyChanged(nameof(IsComparePicking));
    }

    private void RebuildComparePicker() => RunAsyncOrSyncInTests(RebuildComparePickerAsync);

    private async Task RebuildComparePickerAsync()
    {
        ComparePickerCards.Clear();
        if (!_cards.IsReady || _pickingSide == CompareSide.None) return;
        var side = _pickingSide;
        var summaries = await _cards.GetSummariesWithDataAsync();
        if (_pickingSide != side) return;
        foreach (var summary in summaries)
            if (Fits(summary)) ComparePickerCards.Add(new CardItemViewModel(summary));
    }

    /// <summary>Puts the card on the side; the other side goes if its kind of memory differs.</summary>
    private void SetSide(CompareSide side, CardSave card)
    {
        if (OtherSide(side) is { } other && !DumpComparison.CanCompare(card, other))
        {
            if (side == CompareSide.A) CompareB = null;
            else CompareA = null;
        }
        if (side == CompareSide.A) CompareA = card;
        else CompareB = card;
    }

    /// <summary>The saved cards changed: the sides follow their edits, the open dialog its list.</summary>
    private async Task OnCardsChangedAsync()
    {
        CompareA = await ResavedAsync(CompareA);
        CompareB = await ResavedAsync(CompareB);
        if (IsComparePicking) await RebuildComparePickerAsync();
    }

    private Task OnCardsStateChangedAsync() =>
        _cards.IsReady && IsComparePicking ? RebuildComparePickerAsync() : Task.CompletedTask;

    /// <summary>The saved card as it is now; a deleted card or one from a file stays as it was.</summary>
    private async Task<CardSave?> ResavedAsync(CardSave? card)
    {
        if (card is null || _compareFiles.Contains(card) || !_cards.IsReady) return card;
        var fresh = await _cards.GetCardAsync(card.Id);
        return fresh is not null && HasDump(fresh) ? fresh : card;
    }

    /// <summary>A dump file (any format the import reads) as the side being chosen.</summary>
    private Task CompareFileAsync() => RunAsync(async () =>
    {
        var side = _pickingSide;
        if (side == CompareSide.None) return;
        var picked = await StorageService.OpenAsync(Strings.Compare_OpenFileTitle, CardFormats.ImportExtensions);
        if (picked is not { } file) return;

        IReadOnlyList<CardSave> cards;
        try { cards = CardFormats.Import(file.Name, file.Data); }
        catch (Exception ex) { throw new FormatException(string.Format(Strings.Cards_UnsupportedFile, file.Name, ex.Message)); }
        // A card with the other side's kind of memory first; else, unless only the other side is chosen,
        // any, which clears the other side.
        var other = OtherSide(side);
        var kind = PickerKind();
        var dumps = cards.Where(HasDump).ToList();
        var card = dumps.FirstOrDefault(c => other is not null && DumpComparison.CanCompare(c, other))
            ?? (kind is null ? dumps.FirstOrDefault() : null)
            ?? throw new FormatException(string.Format(
                kind is null ? Strings.Compare_FileHasNoDump : Strings.Compare_FileHasNoMatch, file.Name));

        Dispatcher.UIThread.Post(() =>
        {
            if (_pickingSide != side) return;
            // Shown by the file's name.
            card.Name = file.Name;
            card.Folder = string.Empty;
            _compareFiles.Add(card);
            CloseComparePicker();
            SetSide(side, card);
        });
    });

    // ---- Comparing -------------------------------------------------------

    private void RaiseSide()
    {
        this.RaisePropertyChanged(nameof(CompareItemA));
        this.RaisePropertyChanged(nameof(CompareItemB));
        this.RaisePropertyChanged(nameof(HasCompareA));
        this.RaisePropertyChanged(nameof(HasCompareB));
        this.RaisePropertyChanged(nameof(HasCompareSide));
        _comparison = CompareA is { } a && CompareB is { } b && DumpComparison.CanCompare(a, b)
            ? DumpComparison.Compare(a, b)
            : null;
        RaiseComparison();
    }

    private void RaiseComparison()
    {
        this.RaisePropertyChanged(nameof(HasComparison));
        this.RaisePropertyChanged(nameof(CompareSummary));
        this.RaisePropertyChanged(nameof(CompareFields));
        this.RaisePropertyChanged(nameof(HasCompareFields));
        CompareMemory = BuildCompareMemory();
    }
}
