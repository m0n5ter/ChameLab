using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media;
using ChameLab.Behaviors;
using ChameLab.Collections;
using ChameLab.Controls;
using ChameLab.Converters;
using ChameLab.Models;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>One dictionary in the list (summary-backed for SQLite paging, or wrapping an in-memory <see cref="KeyDictionary"/>).</summary>
public sealed class DictionaryItemViewModel : ViewModelBase
{
    public DictionaryItemViewModel(KeyDictionary dict)
    {
        LoadedDictionary = dict;
        DictionarySummary = new DictionarySummary(
            dict.Id,
            dict.Folder,
            0,
            dict.Name,
            dict.Color,
            dict.KeyLength,
            dict.Count,
            PredominantLength(dict),
            dict.Keys.Select(k => k.Length).Distinct().ToArray());
    }

    public DictionaryItemViewModel(DictionarySummary summary)
    {
        DictionarySummary = summary;
    }

    private static int PredominantLength(KeyDictionary dict) =>
        dict.Keys.Count == 0
            ? dict.KeyLength
            : dict.Keys.GroupBy(k => k.Length).OrderByDescending(g => g.Count()).First().Key;

    public DictionarySummary DictionarySummary { get; }
    public KeyDictionary? LoadedDictionary { get; }
    public KeyDictionary Dictionary => LoadedDictionary ?? throw new InvalidOperationException("Dictionary keys have not been loaded yet.");

    public string Id => DictionarySummary.Id;
    public string Folder => DictionarySummary.Folder;
    public string Name => string.IsNullOrWhiteSpace(DictionarySummary.Name) ? Strings.Common_NoName : DictionarySummary.Name;
    public string CountLabel => Loc.Plural(Strings.Plural_Keys, DictionarySummary.KeyCount);
    public IBrush ColorBrush => HexBrushConverter.Brush(DictionarySummary.Color) ?? Brushes.OrangeRed;

    /// <summary>The name contains the search, or (two hex digits or more) one of the keys does.</summary>
    public bool Matches(string? f)
    {
        if (string.IsNullOrWhiteSpace(f) || Name.Contains(f, StringComparison.OrdinalIgnoreCase)) return true;
        if (LoadedDictionary is null) return false;
        var hex = f.Replace(" ", string.Empty);
        return hex.Length >= 2 && hex.All(Uri.IsHexDigit)
            && LoadedDictionary.Keys.Any(k => Convert.ToHexString(k).Contains(hex, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Editable working copy of a dictionary: name, color and keys, edited in a hex editor with one
/// key per row; keys can differ in length (4-16 bytes). Supports paged editing over SQLite for
/// large dictionaries while keeping in-memory editing identical for unit tests and new entries.
/// </summary>
public sealed class DictionaryEditorViewModel : ViewModelBase
{
    public const int DefaultPageSize = 500;

    // What an empty dictionary is made for (the list's length filter when it was created).
    private readonly int _keyLength;

    private readonly string _id;
    private readonly string _folder;
    private readonly DictionaryLibrary? _library;
    private readonly Action<string>? _reportError;
    private readonly Action? _clearError;
    private readonly string _origName;
    private readonly string _origColor;
    private readonly int _originalTotalCount;
    private readonly bool _isPaged;
    private readonly string _baseline;
    private readonly Dictionary<int, IReadOnlyList<byte[]>> _modifiedPages = new();
    private readonly Dictionary<int, int> _pageCountDeltas = new();
    private readonly List<byte[]> _rows;
    // Rows whose key already appears higher up, with the row it repeats.
    private readonly Dictionary<int, int> _repeats = new();
    // Rows with bytes but fewer than a key has.
    private readonly SortedSet<int> _short = [];
    private string _name;
    private string _color;
    private int _emptyRows;
    private int _currentPage;
    private int _originalPageKeyCount;
    private string _currentPageBaseline = string.Empty;

    public DictionaryEditorViewModel(KeyDictionary source)
    {
        _id = source.Id;
        _folder = source.Folder;
        _origName = source.Name;
        _origColor = CardSave.NormalizeColor(source.Color);
        _name = source.Name;
        _color = source.Color;
        _keyLength = source.KeyLength;
        _isPaged = false;
        PageSize = int.MaxValue;
        _rows = source.Keys.Select(k => (byte[])k.Clone()).ToList();
        _originalTotalCount = _rows.Count;
        _originalPageKeyCount = _rows.Count;
        PrevPageCommand = ReactiveCommand.Create(() => { });
        NextPageCommand = ReactiveCommand.Create(() => { });
        Keys = CreateBuffer();
        Analyze();
        _baseline = Fingerprint();
        _currentPageBaseline = _baseline;
    }

    internal DictionaryEditorViewModel(
        DictionarySummary summary,
        DictionaryLibrary library,
        IReadOnlyList<byte[]> initialPageKeys,
        int pageSize = DefaultPageSize,
        Action<string>? reportError = null,
        Action? clearError = null)
    {
        _id = summary.Id;
        _folder = summary.Folder;
        _library = library;
        _reportError = reportError;
        _clearError = clearError;
        _origName = summary.Name;
        _origColor = CardSave.NormalizeColor(summary.Color);
        _name = summary.Name;
        _color = summary.Color;
        _keyLength = summary.EmptyKeyLength;
        _isPaged = true;
        PageSize = pageSize;
        _originalTotalCount = summary.KeyCount;
        _rows = initialPageKeys.Select(k => (byte[])k.Clone()).ToList();
        _originalPageKeyCount = _rows.Count;
        PrevPageCommand = ReactiveCommand.CreateFromTask(() => SwitchPageAsync(_currentPage - 1),
            this.WhenAnyValue(x => x.CanPrevPage));
        NextPageCommand = ReactiveCommand.CreateFromTask(() => SwitchPageAsync(_currentPage + 1),
            this.WhenAnyValue(x => x.CanNextPage));
        Keys = CreateBuffer();
        Analyze();
        _baseline = string.Empty;
        _currentPageBaseline = CurrentPageFingerprint();
    }

    public string Id => _id;
    public bool IsPaged => _isPaged;
    public int PageSize { get; }
    public int CurrentPage => _currentPage;

    public int EffectiveTotalCount => Math.Max(0, _originalTotalCount + _pageCountDeltas.Values.Sum() + CurrentPageDelta());

    public int TotalPages => !_isPaged ? 1 : Math.Max(1, (Math.Max(_originalTotalCount, EffectiveTotalCount) + PageSize - 1) / PageSize);
    public bool HasMultiplePages => _isPaged && TotalPages > 1;
    public bool CanPrevPage => _isPaged && _currentPage > 0;
    public bool CanNextPage => _isPaged && _currentPage + 1 < TotalPages;
    public string PageText => string.Format(Strings.Dictionaries_PageOf, _currentPage + 1, TotalPages);

    public ICommand PrevPageCommand { get; }
    public ICommand NextPageCommand { get; }

    private int CurrentPageDelta()
    {
        if (!_isPaged || _modifiedPages.ContainsKey(_currentPage)) return 0;
        var currentValid = _rows.Count(r => r.Length > 0);
        return currentValid - _originalPageKeyCount;
    }

    private HexBuffer CreateBuffer()
    {
        var buffer = new HexBuffer(_rows, KeyDictionary.MaxKeyLength)
        {
            VariableRowLength = true,
            CanResize = true,
            RowLabel = row => (_isPaged ? _currentPage * PageSize + row + 1 : row + 1).ToString(),
            // Repeated keys show in the access-bits color (see the legend).
            Classify = (row, _) => _repeats.ContainsKey(row) ? HexCellKind.AccessBits : HexCellKind.Data,
            Describe = (row, _) => Describe(row),
        };
        buffer.Changed += (_, _) => { Analyze(); Touch(); };
        return buffer;
    }

    /// <summary>Key lengths the dictionary list filters by.</summary>
    public static IReadOnlyList<int> AvailableKeyLengths { get; } = Array.AsReadOnly([4, 6, 8, 12, 16]);

    public string Name { get => _name; set { this.RaiseAndSetIfChanged(ref _name, value); Touch(); } }

    public string Color
    {
        get => _color;
        set
        {
            // The swatch list deselects (and writes null) when the color isn't in the palette.
            if (string.IsNullOrWhiteSpace(value)) return;
            this.RaiseAndSetIfChanged(ref _color, value);
            Touch();
        }
    }

    /// <summary>
    /// The keys, one per row, each as long as typed (up to 16 bytes). Typing into the empty row at
    /// the end adds a key; Enter opens a row, Delete removes rows, Backspace and Insert delete and
    /// insert bytes.
    /// </summary>
    public HexBuffer Keys { get; private set; }

    /// <summary>“12 keys · 2 repeated · 1 empty”.</summary>
    public string KeyCountText
    {
        get
        {
            var unique = _isPaged && HasMultiplePages
                ? EffectiveTotalCount
                : _rows.Count - _repeats.Count - _emptyRows;
            var parts = new List<string> { Loc.Plural(Strings.Plural_Keys, unique) };
            if (_repeats.Count > 0) parts.Add(string.Format(Strings.Dictionaries_Repeated2, _repeats.Count));
            if (_emptyRows > 0) parts.Add(Loc.Plural(Strings.Plural_EmptyRows, _emptyRows));
            return string.Join(" · ", parts);
        }
    }

    public bool IsDirty
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    private string? Describe(int row)
    {
        var rowNumber = (_isPaged ? _currentPage * PageSize : 0) + row + 1;
        if (row >= _rows.Count) return Strings.Dictionaries_NewKeyRow;
        if (_rows[row].Length == 0) return string.Format(Strings.Dictionaries_KeyEmpty, rowNumber);
        if (_short.Contains(row)) return string.Format(Strings.Dictionaries_KeyTooShort, rowNumber, KeyDictionary.MinKeyLength);
        return _repeats.TryGetValue(row, out var first)
            ? string.Format(Strings.Dictionaries_KeyRepeats, rowNumber, (_isPaged ? _currentPage * PageSize : 0) + first + 1)
            : string.Format(Strings.Dictionaries_KeyN, rowNumber);
    }

    private void Analyze()
    {
        _repeats.Clear();
        _short.Clear();
        _emptyRows = 0;
        var seen = new Dictionary<string, int>();
        for (var i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].Length == 0) { _emptyRows++; continue; }
            if (_rows[i].Length < KeyDictionary.MinKeyLength) _short.Add(i);
            var hex = Convert.ToHexString(_rows[i]);
            if (seen.TryGetValue(hex, out var first)) _repeats[i] = first;
            else seen[hex] = i;
        }
        this.RaisePropertyChanged(nameof(KeyCountText));
        if (_isPaged)
        {
            this.RaisePropertyChanged(nameof(TotalPages));
            this.RaisePropertyChanged(nameof(HasMultiplePages));
            this.RaisePropertyChanged(nameof(CanPrevPage));
            this.RaisePropertyChanged(nameof(CanNextPage));
            this.RaisePropertyChanged(nameof(PageText));
        }
    }

    private void Touch()
    {
        // Called from setters before the constructor sets the baseline.
        if (!_isPaged && _baseline is null) return;
        if (_isPaged)
        {
            IsDirty = _name.Trim() != _origName.Trim()
                || CardSave.NormalizeColor(_color) != _origColor
                || _modifiedPages.Count > 0
                || CurrentPageFingerprint() != _currentPageBaseline;
            return;
        }
        IsDirty = Fingerprint() != _baseline;
    }

    private string CurrentPageFingerprint() =>
        string.Join(",", _rows.Select(r => r.Length == 0 ? "-" : Convert.ToHexString(r)));

    private string Fingerprint() =>
        _name.Trim() + "|" + CardSave.NormalizeColor(_color) + "|" + CurrentPageFingerprint();

    private void ValidateCurrentPageRows()
    {
        if (_short.Count > 0)
        {
            var rowNum = (_isPaged ? _currentPage * PageSize : 0) + _short.Min + 1;
            throw new FormatException(string.Format(Strings.Dictionaries_KeyTooShort, rowNum, KeyDictionary.MinKeyLength));
        }
    }

    private void FlushCurrentPage()
    {
        if (!_isPaged) return;
        ValidateCurrentPageRows();
        if (CurrentPageFingerprint() != _currentPageBaseline || _modifiedPages.ContainsKey(_currentPage))
        {
            var valid = _rows.Where(r => r.Length > 0).Select(r => (byte[])r.Clone()).ToArray();
            _modifiedPages[_currentPage] = valid;
            _pageCountDeltas[_currentPage] = valid.Length - _originalPageKeyCount;
        }
    }

    private async Task SwitchPageAsync(int page)
    {
        _clearError?.Invoke();
        try
        {
            await GoToPageAsync(page);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Dictionary page switch failed", ex);
            _reportError?.Invoke(ex.Message);
        }
    }

    public async Task GoToPageAsync(int page)
    {
        if (!_isPaged || _library is null || page < 0 || page >= TotalPages || page == _currentPage) return;
        FlushCurrentPage();
        IReadOnlyList<byte[]> nextRows;
        if (_modifiedPages.TryGetValue(page, out var cached))
        {
            nextRows = cached;
            _originalPageKeyCount = cached.Count - _pageCountDeltas.GetValueOrDefault(page);
        }
        else
        {
            nextRows = await _library.GetKeysPageAsync(_id, page * PageSize, PageSize);
            _originalPageKeyCount = nextRows.Count;
        }
        _currentPage = page;
        _rows.Clear();
        foreach (var k in nextRows) _rows.Add((byte[])k.Clone());
        _currentPageBaseline = CurrentPageFingerprint();
        Keys = CreateBuffer();
        Analyze();
        this.RaisePropertyChanged(nameof(Keys));
        this.RaisePropertyChanged(nameof(CurrentPage));
        this.RaisePropertyChanged(nameof(TotalPages));
        this.RaisePropertyChanged(nameof(HasMultiplePages));
        this.RaisePropertyChanged(nameof(CanPrevPage));
        this.RaisePropertyChanged(nameof(CanNextPage));
        this.RaisePropertyChanged(nameof(PageText));
        Touch();
    }

    public async Task SavePagedAsync(DictionaryLibrary library, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_name)) throw new FormatException(Strings.Common_EnterName);
        FlushCurrentPage();
        await library.UpdatePagedAsync(_id, _name.Trim(), CardSave.NormalizeColor(_color), _keyLength,
            PageSize, _modifiedPages, truncatedEndCount: null, ct);
    }

    public async Task<KeyDictionary> BuildFullAsync(DictionaryLibrary? library = null, CancellationToken ct = default)
    {
        if (!_isPaged || (!HasMultiplePages && _modifiedPages.Count == 0))
            return Build();

        if (string.IsNullOrWhiteSpace(_name)) throw new FormatException(Strings.Common_EnterName);
        FlushCurrentPage();
        var lib = library ?? _library ?? throw new InvalidOperationException("Dictionary library is not available.");
        var stored = await lib.GetDictionaryAsync(_id, ct) ?? throw new InvalidOperationException("Dictionary no longer exists.");
        var totalPages = Math.Max((stored.Keys.Count + PageSize - 1) / PageSize, _modifiedPages.Count > 0 ? _modifiedPages.Keys.Max() + 1 : 0);
        var merged = new List<byte[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var p = 0; p < totalPages; p++)
        {
            IEnumerable<byte[]> pageRows = _modifiedPages.TryGetValue(p, out var edited)
                ? edited
                : stored.Keys.Skip(p * PageSize).Take(PageSize);
            foreach (var k in pageRows)
                if (k.Length >= KeyDictionary.MinKeyLength && seen.Add(Convert.ToHexString(k)))
                    merged.Add((byte[])k.Clone());
        }
        return new KeyDictionary
        {
            Id = _id,
            Name = _name.Trim(),
            Color = CardSave.NormalizeColor(_color),
            Folder = stored.Folder,
            KeyLength = _keyLength,
            Keys = merged,
        };
    }

    /// <summary>
    /// The dictionary as edited (same id; repeats and empty rows dropped); throws with a
    /// user-facing message when it can't be saved (no name, a key shorter than 4 bytes).
    /// </summary>
    public KeyDictionary Build()
    {
        if (string.IsNullOrWhiteSpace(_name)) throw new FormatException(Strings.Common_EnterName);
        ValidateCurrentPageRows();
        return new KeyDictionary
        {
            Id = _id,
            Name = _name.Trim(),
            Color = CardSave.NormalizeColor(_color),
            Folder = _folder,
            KeyLength = _keyLength,
            Keys = _rows.Where((r, i) => r.Length > 0 && !_repeats.ContainsKey(i)).Select(r => (byte[])r.Clone()).ToList(),
        };
    }
}

/// <summary>What the right-hand pane of the Dictionaries page shows.</summary>
/// <remarks><see cref="Add"/> offers where a new dictionary comes from; <see cref="Download"/> lists the known ones.</remarks>
public enum DictionariesPane { None, New, Dictionary, KnownKeys, Add, Download }

/// <summary>A known dictionary of the Proxmark3 or Flipper Zero project, downloaded with a click.</summary>
public sealed class KnownDictionaryItemViewModel : ViewModelBase
{
    public KnownDictionaryItemViewModel(KnownDictionary source, Action<KnownDictionaryItemViewModel> download)
    {
        Source = source;
        DownloadCommand = ReactiveCommand.Create(() => download(this));
    }

    public KnownDictionary Source { get; }

    /// <summary>The cards it is for (“MIFARE Classic”), its row's label under the project's heading.</summary>
    public string Card => Source.Card;

    public string FileName => Source.FileName;

    public ICommand DownloadCommand { get; }

    /// <summary>Being downloaded: its tile shows a progress ring.</summary>
    public bool IsDownloading
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }
}

/// <summary>The known dictionaries one project publishes, under its name.</summary>
public sealed record KnownDictionarySection(string Title, IReadOnlyList<KnownDictionaryItemViewModel> Items);

/// <summary>Order of the dictionary list; <see cref="Manual"/> is the library's own order, changed by dragging.</summary>
/// <remarks><see cref="Size"/> is largest first, <see cref="SizeAsc"/> smallest first.</remarks>
public enum DictionarySort { Manual, Name, NameDesc, Size, SizeAsc, AddedDesc, AddedAsc }

public static class KeyDictionaryTypeExtensions
{
    public static string Label(this KeyDictionaryType type) =>
        type switch { KeyDictionaryType.T55xx => "T55XX", KeyDictionaryType.MifareClassic => "MIFARE Classic", _ => Strings.Dictionaries_KeysHeader };
}

public sealed record DictionaryLengthFilter(int Length)
{
    public bool IsSeparator => Length < 0;
    public string Label => IsSeparator ? string.Empty : Length == 0
        ? Strings.Dictionaries_AllKeyLengths : Loc.Plural(Strings.Plural_Bytes, Length);
}

public static class DictionarySortExtensions
{
    public static string Label(this DictionarySort s) => s switch
    {
        DictionarySort.Name => Strings.Common_SortNameAz,
        DictionarySort.NameDesc => Strings.Common_SortNameZa,
        DictionarySort.Size => Strings.Dictionaries_SortMostKeys,
        DictionarySort.SizeAsc => Strings.Dictionaries_SortFewestKeys,
        DictionarySort.AddedDesc => Strings.Common_SortNewest,
        DictionarySort.AddedAsc => Strings.Common_SortOldest,
        _ => Strings.Common_SortManual,
    };
}

/// <summary>
/// Key-dictionary library in one place, laid out like the Cards page: the list of dictionaries
/// (search, sort, drag into place) and an editor for the open one (name, color and keys edited
/// in place, saved from the bar below) with duplicate / export / delete actions. Dumps use the
/// dictionaries (plus the built-in defaults) when recovering a card.
/// </summary>
public sealed class DictionariesViewModel : PageViewModelBase, IReorderableList, IDropOutList
{
    private readonly DictionaryLibrary _library;
    private readonly LibraryFolderTreeState<DictionaryItemViewModel, DictionaryFolderNodeViewModel> _folderNodes;
    private DictionaryItemViewModel? _selected;
    private DictionaryEditorViewModel? _form;
    private DictionariesPane _pane;
    private string? _filter;
    private DictionaryLengthFilter _keyLengthFilter = new(0);
    private DictionarySort _sort = LoadSort();
    private bool _rebuilding;
    private int _totalInScopeCount;
    private int _totalLibraryCount;
    private KnownCardCounts _knownCounts = new(0, 0, 0, 0);
    private bool _pendingRebuild;
    private int _rebuildGeneration;
    private CancellationTokenSource? _rebuildCts;
    private CancellationTokenSource? _openSelectionCts;

    internal Task PendingRefresh { get; private set; } = Task.CompletedTask;

    // Page margins 56 + list 280 + gap 18 + details 420 (see DictionariesView).
    public override double MinContentWidth => 774;

    /// <summary>Whether the view has room for only one library pane at a time.</summary>
    public bool IsSinglePane { get; set; } = true;

    public DictionariesViewModel(DictionaryLibrary library, CardLibrary? cards = null) : base(() => Strings.Nav_Dictionaries, "key")
    {
        _library = library;
        FolderTree = new FolderBrowser(library, "dictionaryFoldersExpanded", () => Strings.Nav_Dictionaries,
            n => Loc.Plural(Strings.Plural_Dictionaries, n),
            (n, name, to) => Loc.Plural(Strings.Plural_DeletedFolderDictionaries, n, name, to),
            Notify, ReportError);
        _folderNodes = new LibraryFolderTreeState<DictionaryItemViewModel, DictionaryFolderNodeViewModel>(
            FolderTree,
            folder => new DictionaryFolderNodeViewModel(
                folder,
                () => CanReorder,
                () => _selected,
                item => Selected = item,
                CommitFolderOrder,
                this,
                ToggleFolderNode),
            QueryFolderDictionariesAsync);
        FolderTree.CurrentChanged += Rebuild;
        FolderTree.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FolderBrowser.CurrentFolder)) this.RaisePropertyChanged(nameof(CurrentFolder));
            if (e.PropertyName == nameof(FolderBrowser.IsInFolder)) this.RaisePropertyChanged(nameof(IsRootCurrent));
        };
        KnownEditor = new KnownKeysEditorViewModel(library.KnownKeys, cards ?? AppServices.Cards);
        KnownEditor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(KnownKeysEditorViewModel.IsDirty))
                this.RaisePropertyChanged(nameof(IsDirty));
        };

        var open = this.WhenAnyValue(x => x.Selected).Select(s => s is not null);
        var hasForm = this.WhenAnyValue(x => x.Form).Select(f => f is not null);

        NewCommand = ReactiveCommand.Create(() => LeaveThen(() => RunAsyncOrSyncInTests(BeginNewAsync)));
        AddCommand = ReactiveCommand.Create(() => LeaveThen(BeginAdd),
            this.WhenAnyValue(x => x.Pane).Select(p => p != DictionariesPane.Add));
        ShowDownloadsCommand = ReactiveCommand.Create(() => { Pane = DictionariesPane.Download; });
        BackToAddCommand = ReactiveCommand.Create(BeginAdd);
        DownloadSections = KnownDictionaries.All.GroupBy(d => d.Project)
            .Select(g => new KnownDictionarySection(g.Key,
                g.Select(d => new KnownDictionaryItemViewModel(d, item => _ = DownloadAsync(item))).ToArray()))
            .ToArray();
        OpenKnownKeysCommand = ReactiveCommand.Create(() => LeaveThen(() =>
        {
            SetSelected(null);
            Form = null;
            RunAsyncOrSyncInTests(KnownEditor.ResetAsync);
            Pane = DictionariesPane.KnownKeys;
        }));
        ImportCommand = ReactiveCommand.Create(() => LeaveThen(() => _ = ImportAsync()));
        CloseCommand = ReactiveCommand.Create(() => LeaveThen(ClosePane));
        SaveAndLeaveCommand = AsyncCommand(async () => ResolveLeave(run: await SaveAsync()));
        DiscardAndLeaveCommand = ReactiveCommand.Create(() => ResolveLeave(run: true));
        StayCommand = ReactiveCommand.Create(() => ResolveLeave(run: false));

        SaveCommand = AsyncCommand(SaveAsync,
            this.WhenAnyValue(x => x.HasPane));
        DiscardCommand = AsyncCommand(DiscardAsync);
        CancelNewCommand = ReactiveCommand.Create(ClosePane);
        DuplicateCommand = AsyncCommand(DuplicateAsync, open);
        ExportCommand = ReactiveCommand.CreateFromTask(ExportAsync, hasForm);
        DeleteCommand = ReactiveCommand.Create(() => { IsConfirmingDelete = true; }, open);
        CancelDeleteCommand = ReactiveCommand.Create(() => { IsConfirmingDelete = false; });
        ConfirmDeleteCommand = AsyncCommand(ConfirmDeleteAsync);
        ResetFiltersCommand = ReactiveCommand.Create(() => { Filter = null; KeyLengthFilter = KeyLengthFilters[0]; },
            this.WhenAnyValue(x => x.Filter, x => x.KeyLengthFilter,
                (text, length) => !string.IsNullOrWhiteSpace(text) || length.Length != 0));

        _library.Changed += () => DispatchOrRun(Rebuild);
        _library.StateChanged += () => DispatchOrRun(() => PendingRefresh = OnLibraryStateChangedAsync());
        Rebuild();
        if (_library.LoadError is { } err) ReportError(err);
        if (_library.KnownKeys.LoadError is { } knownError) ReportError(knownError);
    }

    // ---- List ----------------------------------------------------------

    public BulkObservableCollection<DictionaryItemViewModel> Dictionaries { get; } = [];

    /// <summary>Expandable folders shown inline under the current folder's direct dictionaries.</summary>
    public ObservableCollection<DictionaryFolderNodeViewModel> FolderNodes => _folderNodes.RootNodes;

    /// <summary>True when there are loose dictionaries directly in the current folder.</summary>
    public bool HasDirectDictionaries => Dictionaries.Count > 0;

    /// <summary>True when there are expandable folders shown in the current list.</summary>
    public bool HasFolderNodes => _folderNodes.HasFolders;

    /// <summary>Selection projection for the root DictList (null when the selected dictionary lives inside an expanded folder).</summary>
    public DictionaryItemViewModel? SelectedInRoot
    {
        get => _selected is { } s ? Dictionaries.FirstOrDefault(d => d.Id == s.Id) : null;
        set
        {
            if (_rebuilding || value is null) return;
            Selected = value;
        }
    }

    private void RaiseSelectionChanged()
    {
        this.RaisePropertyChanged(nameof(Selected));
        this.RaisePropertyChanged(nameof(SelectedInRoot));
        _folderNodes.SyncSelections();
    }

    public ICommand OpenKnownKeysCommand { get; }
    public KnownKeysEditorViewModel KnownEditor { get; }

    public string KnownKeysCountText => string.Format(Strings.Dictionaries_KnownKeysCount,
            Loc.Plural(Strings.Plural_UidsKeys, _knownCounts.CardCount),
            Loc.Plural(Strings.Plural_Keys, _knownCounts.KeyCount))
        + (_knownCounts.PasswordCount > 0 ? Loc.Plural(Strings.Plural_NtagPasswords, _knownCounts.PasswordCount) : "")
        + (_knownCounts.T55xxPasswordCount > 0 ? Loc.Plural(Strings.Plural_T55xxPasswords, _knownCounts.T55xxPasswordCount) : "");

    public bool IsKnownKeys => _pane == DictionariesPane.KnownKeys;
    public bool IsEditorPane => _pane is DictionariesPane.New or DictionariesPane.Dictionary;

    public bool IsEmpty => _library.IsReady && _totalLibraryCount == 0 && !FolderTree.HasFolders;

    /// <summary>The search or the key length hides every dictionary and folder of the folder (or of Dictionaries) shown.</summary>
    public bool NoMatches => _library.IsReady && HasFilters && Dictionaries.Count == 0 && FolderNodes.Count == 0
        && (_totalInScopeCount > 0 || FolderTree.ShowsTiles);

    /// <summary>The open folder has no dictionaries and no folders.</summary>
    public bool IsFolderEmpty => _library.IsReady && FolderTree.IsInFolder && !HasFilters
        && !FolderTree.ShowsTiles && _totalInScopeCount == 0;

    private bool HasFilters => !string.IsNullOrWhiteSpace(_filter) || _keyLengthFilter.Length != 0;

    public string CountText => Loc.Plural(Strings.Plural_Dictionaries,
        FolderTree.IsInFolder ? (FolderTree.CurrentFolder?.Count ?? _totalInScopeCount) : _totalLibraryCount);

    public bool CanUseFiles => StorageService.IsAvailable;

    public string? Filter
    {
        get => _filter;
        set { this.RaiseAndSetIfChanged(ref _filter, value); Rebuild(); }
    }

    public ICommand ResetFiltersCommand { get; }

    public IReadOnlyList<DictionaryLengthFilter> KeyLengthFilters { get; } = new[] { 0, -1 }
        .Concat(DictionaryEditorViewModel.AvailableKeyLengths)
        .Select(length => new DictionaryLengthFilter(length)).ToArray();

    public DictionaryLengthFilter KeyLengthFilter
    {
        get => _keyLengthFilter;
        set
        {
            if (value is null || value.IsSeparator || !KeyLengthFilters.Contains(value) || _keyLengthFilter == value) return;
            this.RaiseAndSetIfChanged(ref _keyLengthFilter, value);
            Rebuild();
        }
    }

    public IReadOnlyList<DictionarySort> SortModes { get; } = Enum.GetValues<DictionarySort>();

    public DictionarySort Sort
    {
        get => _sort;
        set
        {
            if (_sort == value) return;
            this.RaiseAndSetIfChanged(ref _sort, value);
            this.RaisePropertyChanged(nameof(CanReorder));
            SaveSort(value);
            Rebuild();
        }
    }

    /// <summary>Dictionaries can be dragged into place only in the library's own order.</summary>
    public bool CanReorder => _sort == DictionarySort.Manual;

    private const string SortSetting = "dictionariesSort";

    private static DictionarySort LoadSort()
    {
        var saved = AppSettings.GetString(SortSetting);
        return Enum.TryParse<DictionarySort>(saved, out var sort) ? sort : DictionarySort.Name;
    }

    private static void SaveSort(DictionarySort sort)
    {
        AppSettings.Set(SortSetting, sort.ToString());
    }

    IList IReorderableList.ReorderItems => Dictionaries;
    string IReorderableList.ReorderKey(object item) => ((DictionaryItemViewModel)item).Id;
    void IReorderableList.OpenItem(object item) => Selected = (DictionaryItemViewModel)item;

    public void MoveItem(int from, int to)
    {
        if (!CanReorder || from == to || from < 0 || to < 0 || from >= Dictionaries.Count || to >= Dictionaries.Count) return;
        _rebuilding = true;
        try { Dictionaries.Move(from, to); }
        finally { _rebuilding = false; }
        // The list may have dropped its highlight while the item moved.
        RaiseSelectionChanged();
    }

    public void CommitOrder()
    {
        if (CanReorder && _library.IsReady)
            RunAsyncOrSyncInTests(() => _library.ReorderAsync(Dictionaries.Select(d => d.Id).ToList()));
    }

    private void CommitFolderOrder(IReadOnlyList<string> ids)
    {
        if (CanReorder && _library.IsReady)
            RunAsyncOrSyncInTests(() => _library.ReorderAsync(ids));
    }

    private async Task OnLibraryStateChangedAsync()
    {
        if (_library.IsReady)
        {
            if (_pendingRebuild || Dictionaries.Count == 0)
            {
                _pendingRebuild = false;
                await RebuildAsync();
            }
        }
        else if (_library.LoadError is { } err)
        {
            ReportError(err);
        }
        if (_library.KnownKeys.LoadError is { } knownErr)
            ReportError(knownErr);
    }

    private void Rebuild() =>
        RunAsyncOrSyncInTests(() => PendingRefresh = RebuildAsync());

    private static DictionarySortOrder ToSortOrder(DictionarySort sort) => sort switch
    {
        DictionarySort.Name => DictionarySortOrder.Name,
        DictionarySort.NameDesc => DictionarySortOrder.NameDesc,
        DictionarySort.Size => DictionarySortOrder.Size,
        DictionarySort.SizeAsc => DictionarySortOrder.SizeAsc,
        DictionarySort.AddedDesc => DictionarySortOrder.AddedDesc,
        DictionarySort.AddedAsc => DictionarySortOrder.AddedAsc,
        _ => DictionarySortOrder.Manual,
    };

    private DictionaryQuery BuildQuery(string? folder = null, bool includeSubfolders = false, bool ignoreTextFilter = false) => new(
        Folder: folder ?? FolderTree.Location,
        Filter: ignoreTextFilter ? null : _filter,
        KeyLengthFilter: _keyLengthFilter.Length,
        Sort: ToSortOrder(_sort),
        UnnamedLabel: Strings.Common_NoName,
        IncludeSubfolders: includeSubfolders);

    private async Task<IReadOnlyList<DictionaryItemViewModel>> QueryFolderDictionariesAsync(string folder, bool ignoreTextFilter, CancellationToken ct)
    {
        if (!_library.IsReady) return [];
        var page = await _library.QueryPageAsync(BuildQuery(folder: folder, includeSubfolders: false, ignoreTextFilter: ignoreTextFilter), 0, int.MaxValue, ct);
        return page.Items.Select(s => new DictionaryItemViewModel(s)).ToArray();
    }

    private void ToggleFolderNode(DictionaryFolderNodeViewModel node) =>
        RunAsyncOrSyncInTests(() => ToggleFolderNodeAsync(node));

    private async Task ToggleFolderNodeAsync(DictionaryFolderNodeViewModel node)
    {
        try
        {
            await _folderNodes.ToggleExpandAsync(node, HasFilters, () => RebuildAsync(), CancellationToken.None);
            node.SyncSelectionRecursive();
            this.RaisePropertyChanged(nameof(HasFolderNodes));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Expanding dictionary folder failed", ex);
            ReportError(ex.Message);
        }
    }

    internal async Task RebuildAsync(string? ensureIncludedId = null)
    {
        if (!_library.IsReady)
        {
            _pendingRebuild = true;
            _totalInScopeCount = 0;
            _totalLibraryCount = 0;
            RaiseListStateProperties();
            return;
        }

        _pendingRebuild = false;
        _rebuildCts?.Cancel();
        _rebuildCts?.Dispose();
        var cts = _rebuildCts = new CancellationTokenSource();
        var ct = cts.Token;
        var generation = ++_rebuildGeneration;
        var selectedId = _selected?.Id;

        try
        {
            await FolderTree.RebuildAsync();
            if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;

            var scope = FolderTree.Location;
            var hasFilters = HasFilters;
            _folderNodes.UpdateFilterKey(hasFilters ? $"{_filter}|{_keyLengthFilter.Length}|{scope}" : $"|{scope}");

            var countsTask = _library.KnownKeys.GetCountsAsync(ct);
            var page = await _library.QueryPageAsync(BuildQuery(folder: scope, includeSubfolders: hasFilters), 0, int.MaxValue, ct);
            var knownCounts = await countsTask;
            if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;

            _knownCounts = knownCounts;
            this.RaisePropertyChanged(nameof(KnownKeysCountText));

            IReadOnlyList<DictionarySummary> items = page.Items;
            if (ensureIncludedId is not null && items.All(d => d.Id != ensureIncludedId))
            {
                var target = await _library.GetSummaryAsync(ensureIncludedId, ct);
                if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;
                if (target is not null)
                    items = items.Append(target).ToArray();
            }

            _totalInScopeCount = page.TotalInScopeCount;
            _totalLibraryCount = page.TotalLibraryCount;

            if (!hasFilters)
            {
                _rebuilding = true;
                try
                {
                    Dictionaries.ReplaceAll(items.Select(summary => new DictionaryItemViewModel(summary)));
                }
                finally { _rebuilding = false; }

                await _folderNodes.RebuildNormalAsync(scope, ct);
                if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;
            }
            else
            {
                var directItems = new List<DictionaryItemViewModel>();
                var matchedByFolder = new Dictionary<string, List<DictionaryItemViewModel>>(StringComparer.Ordinal);
                foreach (var summary in items)
                {
                    var vm = new DictionaryItemViewModel(summary);
                    if (string.Equals(summary.Folder, scope, StringComparison.Ordinal))
                    {
                        directItems.Add(vm);
                    }
                    else
                    {
                        if (!matchedByFolder.TryGetValue(summary.Folder, out var list))
                            matchedByFolder[summary.Folder] = list = [];
                        list.Add(vm);
                    }
                }

                var hasText = !string.IsNullOrWhiteSpace(_filter);
                var hasNonText = _keyLengthFilter.Length != 0;
                Dictionary<string, List<DictionaryItemViewModel>>? nonTextByFolder = null;
                if (hasText && hasNonText)
                {
                    var trimmed = _filter!.Trim();
                    var anyFolderNameMatches = FolderTree.Folders.Any(f =>
                        f.Path.Length > 0
                        && (scope.Length == 0 || (FolderPath.IsWithin(f.Path, scope) && !FolderPath.Same(f.Path, scope)))
                        && FolderPath.Name(f.Path).Contains(trimmed, StringComparison.OrdinalIgnoreCase));
                    if (anyFolderNameMatches)
                    {
                        var nonTextPage = await _library.QueryPageAsync(
                            BuildQuery(folder: scope, includeSubfolders: true, ignoreTextFilter: true), 0, int.MaxValue, ct);
                        if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;
                        nonTextByFolder = new Dictionary<string, List<DictionaryItemViewModel>>(StringComparer.Ordinal);
                        foreach (var summary in nonTextPage.Items)
                        {
                            if (string.Equals(summary.Folder, scope, StringComparison.Ordinal)) continue;
                            if (!nonTextByFolder.TryGetValue(summary.Folder, out var list))
                                nonTextByFolder[summary.Folder] = list = [];
                            list.Add(new DictionaryItemViewModel(summary));
                        }
                    }
                }

                _rebuilding = true;
                try
                {
                    Dictionaries.ReplaceAll(directItems);
                }
                finally { _rebuilding = false; }

                await _folderNodes.RebuildFilteredAsync(scope, _filter, hasNonText, matchedByFolder, nonTextByFolder, ct);
                if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;
            }

            if (_selected?.Id != selectedId)
            {
                RaiseListStateProperties();
                return;
            }
            var reselect = selectedId is null ? null : (Dictionaries.FirstOrDefault(d => d.Id == selectedId) ?? _folderNodes.FindVisibleItem(selectedId));
            if (reselect is not null && _form is not null && _pane == DictionariesPane.Dictionary)
            {
                // Same dictionary, new list item: keep the editor (and any unsaved edits) as they are.
                _selected = reselect;
                RaiseSelectionChanged();
            }
            else if (selectedId is not null && _form is not null && _pane == DictionariesPane.Dictionary)
            {
                var filteredSummary = await _library.GetSummaryAsync(selectedId, ct);
                if (ct.IsCancellationRequested || generation != _rebuildGeneration || _selected?.Id != selectedId) return;
                // Filtering the list must not discard the open editor or its unsaved keys.
                if (filteredSummary is not null)
                {
                    _selected = new DictionaryItemViewModel(filteredSummary);
                    RaiseSelectionChanged();
                }
                else SetSelected(null);
            }
            else if (!ReferenceEquals(reselect, _selected))
            {
                SetSelected(reselect);
            }

            RaiseListStateProperties();
        }
        catch (OperationCanceledException) { }
    }

    private void RaiseListStateProperties()
    {
        this.RaisePropertyChanged(nameof(HasDirectDictionaries));
        this.RaisePropertyChanged(nameof(HasFolderNodes));
        this.RaisePropertyChanged(nameof(IsEmpty));
        this.RaisePropertyChanged(nameof(NoMatches));
        this.RaisePropertyChanged(nameof(IsFolderEmpty));
        this.RaisePropertyChanged(nameof(CountText));
        this.RaisePropertyChanged(nameof(SelectedDictionaryFolder));
        this.RaisePropertyChanged(nameof(DictionaryFolderLabel));
        this.RaisePropertyChanged(nameof(SelectedInRoot));
        _folderNodes.SyncSelections();
    }

    // ---- Folders ---------------------------------------------------------

    /// <summary>The dictionaries' nested folders: the one shown, the navigation pane's rows, the tiles and the pickers.</summary>
    public FolderBrowser FolderTree { get; }

    /// <summary>The folder shown, or null for the dictionaries in no folder.</summary>
    public FolderViewModel? CurrentFolder => FolderTree.CurrentFolder;

    /// <summary>The dictionaries root itself is the current folder (no nested folder is open).</summary>
    public bool IsRootCurrent => !FolderTree.IsInFolder;

    /// <summary>Shows the dictionaries of a folder, or those in no folder for null.</summary>
    public void ShowFolder(FolderViewModel? folder) => FolderTree.Show(folder?.Path);

    /// <summary>Menu navigation leaves the editor and opens a folder list.</summary>
    internal Task ShowFolderFromNavigationAsync(string? path, Action folderShown)
    {
        var navigation = Task.CompletedTask;
        LeaveThen(() => navigation = ShowFolderListAsync(path, folderShown));
        return navigation;
    }

    private async Task ShowFolderListAsync(string? path, Action folderShown)
    {
        try
        {
            SetSelected(null);
            Form = null;
            Pane = DictionariesPane.None;
            await FolderTree.ShowAsync(path);
            folderShown();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Opening dictionary folder failed", ex);
            ReportError(ex.Message);
        }
    }

    /// <summary>The open dictionary's folder; picking another moves it, and the list follows it there.</summary>
    public FolderOption? SelectedDictionaryFolder
    {
        get => _selected is { } s ? new FolderOption(s.Folder, string.Empty) : null;
        set
        {
            if (_rebuilding || value is null || _selected is not { } s || s.Folder == value.Path || !_library.IsReady) return;
            RunAsyncOrSyncInTests(() => MoveSelectedDictionaryAsync(s, value.Path));
        }
    }

    private async Task MoveSelectedDictionaryAsync(DictionaryItemViewModel item, string folder)
    {
        await FolderTree.ShowAsync(folder);
        await _library.MoveToFolderAsync(item.Id, folder);
        Notify(MovedText(item.Name, folder));
    }

    /// <summary>Label of the open dictionary's folder button.</summary>
    public string DictionaryFolderLabel =>
        _selected is { Folder: { Length: > 0 } folder } ? FolderPath.Name(folder) : Strings.Cards_Folder;

    private static string MovedText(string name, string folder) => folder.Length == 0
        ? string.Format(Strings.Cards_MovedOutOfFolder, name)
        : string.Format(Strings.Cards_MovedToFolder, name, FolderPath.Name(folder));

    /// <summary>
    /// Moves a dictionary to a folder (empty for none). Taking the open one out of the folder shown
    /// closes it, so unsaved edits are asked about first.
    /// </summary>
    private void MoveDictionary(DictionaryItemViewModel dict, string folder)
    {
        var name = dict.Name;
        void Move()
        {
            RunAsyncOrSyncInTests(() => MoveDictionaryCoreAsync(dict.Id, folder, name));
        }
        if (folder != FolderTree.Location && _selected?.Id == dict.Id) LeaveThen(Move);
        else Move();
    }

    private async Task MoveDictionaryCoreAsync(string id, string folder, string name)
    {
        if (!_library.IsReady) return;
        await _library.MoveToFolderAsync(id, folder);
        Notify(MovedText(name, folder));
    }

    // Dictionaries are dropped onto a folder (its row in the navigation pane, its tile), or onto Dictionaries
    // to take them out of theirs.
    bool IDropOutList.CanDropOut(object item, object target) =>
        item is DictionaryItemViewModel d && TargetFolder(target) is { } folder && d.Folder != folder;

    void IDropOutList.DropOut(object item, object target)
    {
        if (item is DictionaryItemViewModel d && TargetFolder(target) is { } folder) MoveDictionary(d, folder);
    }

    private string? TargetFolder(object target) => target switch
    {
        FolderViewModel f when ReferenceEquals(f.Owner, FolderTree) => f.Path,
        ILibraryFolderNode n when ReferenceEquals(n.Owner, FolderTree) => n.Path,
        DictionariesViewModel d when ReferenceEquals(d, this) => string.Empty,
        _ => null,
    };

    private async Task SelectByIdAsync(string id)
    {
        await RebuildAsync();
        SetSelected(Dictionaries.FirstOrDefault(d => d.Id == id) ?? _folderNodes.FindVisibleItem(id));
    }

    /// <summary>The saved dictionary open in the editor; picking another one with unsaved edits asks first.</summary>
    public DictionaryItemViewModel? Selected
    {
        get => _selected;
        set
        {
            // Detaching the view can clear the list selection. Only an actual dictionary
            // pick changes the editor; closing it goes through CloseCommand instead.
            if (value is null) return;
            if (ReferenceEquals(value, _selected)) return;
            // Clearing the list during a rebuild resets the ListBox selection; Rebuild restores it itself.
            if (_rebuilding) return;
            if (HasUnsavedWork)
            {
                LeaveThen(() => SetSelected(value));
                // The list has already moved its highlight; put it back on the open dictionary.
                Avalonia.Threading.Dispatcher.UIThread.Post(RaiseSelectionChanged);
                return;
            }
            SetSelected(value);
        }
    }

    private void SetSelected(DictionaryItemViewModel? value)
    {
        if (ReferenceEquals(value, _selected)) return;
        _openSelectionCts?.Cancel();
        _openSelectionCts?.Dispose();
        _openSelectionCts = null;

        this.RaiseAndSetIfChanged(ref _selected, value, nameof(Selected));
        this.RaisePropertyChanged(nameof(SelectedInRoot));
        _folderNodes.SyncSelections();
        this.RaisePropertyChanged(nameof(SelectedDictionaryFolder));
        this.RaisePropertyChanged(nameof(DictionaryFolderLabel));
        IsConfirmingDelete = false;
        if (value is not null)
        {
            if (value.LoadedDictionary is { } loaded)
            {
                Form = new DictionaryEditorViewModel(loaded);
                Pane = DictionariesPane.Dictionary;
                return;
            }
            var cts = _openSelectionCts = new CancellationTokenSource();
            RunAsyncOrSyncInTests(() => OpenSelectedSummaryAsync(value, cts.Token));
            return;
        }
        if (_pane == DictionariesPane.Dictionary)
        {
            Form = null;
            Pane = DictionariesPane.None;
        }
    }

    private async Task OpenSelectedSummaryAsync(DictionaryItemViewModel row, CancellationToken ct)
    {
        try
        {
            var firstPage = await _library.GetKeysPageAsync(row.Id, 0, DictionaryEditorViewModel.DefaultPageSize, ct);
            var latestSummary = await _library.GetSummaryAsync(row.Id, ct) ?? row.DictionarySummary;
            if (ct.IsCancellationRequested || !ReferenceEquals(_selected, row)) return;
            Form = new DictionaryEditorViewModel(latestSummary, _library, firstPage,
                reportError: ReportSaveError, clearError: ClearSaveError);
            Pane = DictionariesPane.Dictionary;
        }
        catch (OperationCanceledException) { }
    }

    private void ClosePane()
    {
        if (_pane == DictionariesPane.Dictionary) { SetSelected(null); return; }
        // A new dictionary dropped unsaved goes back to where it came from: the downloads (to pick
        // another) or the choice of source. The source choice and the downloads step back as well.
        var back = _pane switch
        {
            DictionariesPane.New => _newFromDownload ? DictionariesPane.Download : DictionariesPane.Add,
            DictionariesPane.Download => DictionariesPane.Add,
            _ => DictionariesPane.None,
        };
        Form = null;
        Pane = back;
    }

    // ---- Pane ----------------------------------------------------------

    public DictionaryEditorViewModel? Form
    {
        get => _form;
        private set
        {
            if (_form is not null) _form.PropertyChanged -= OnFormPropertyChanged;
            // Another dictionary (or the saved state of this one): an earlier save error is moot.
            if (!ReferenceEquals(_form, value)) ClearSaveError();
            this.RaiseAndSetIfChanged(ref _form, value);
            if (_form is not null) _form.PropertyChanged += OnFormPropertyChanged;
            this.RaisePropertyChanged(nameof(IsDirty));
        }
    }

    private void OnFormPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DictionaryEditorViewModel.IsDirty))
            this.RaisePropertyChanged(nameof(IsDirty));
    }

    public DictionariesPane Pane
    {
        get => _pane;
        private set
        {
            this.RaiseAndSetIfChanged(ref _pane, value);
            this.RaisePropertyChanged(nameof(HasPane));
            this.RaisePropertyChanged(nameof(IsKnownKeys));
            this.RaisePropertyChanged(nameof(IsEditorPane));
            this.RaisePropertyChanged(nameof(IsNew));
            this.RaisePropertyChanged(nameof(IsOpen));
            this.RaisePropertyChanged(nameof(IsDirty));
            this.RaisePropertyChanged(nameof(IsPickingSource));
            this.RaisePropertyChanged(nameof(IsPickingDownload));
            this.RaisePropertyChanged(nameof(EditorBackTip));
            IsConfirmingDelete = false;
        }
    }

    /// <summary>The right-hand pane is in use; on phones it replaces the list.</summary>
    public bool HasPane => _pane != DictionariesPane.None;

    /// <summary>A new (or imported) dictionary is open; leaving it asks to save or discard it.</summary>
    public bool IsNew => _pane == DictionariesPane.New;

    public bool IsOpen => _pane == DictionariesPane.Dictionary;

    /// <summary>A saved dictionary is open and has unsaved edits (drives the save bar).</summary>
    public bool IsDirty => _pane == DictionariesPane.KnownKeys ? KnownEditor.IsDirty
        : _pane == DictionariesPane.Dictionary && _form?.IsDirty == true;

    /// <summary>Where the new dictionary came from (“Imported from x.dic”); null for one typed by hand.</summary>
    public string? FormSource
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public static IReadOnlyList<string> Palette => CardEditorViewModel.Palette;

    /// <summary>A new, empty dictionary, its keys typed by hand.</summary>
    public ICommand NewCommand { get; }
    public ICommand ImportCommand { get; }

    /// <summary>The list's Add: offers importing a file, typing the keys or downloading a known dictionary.</summary>
    public ICommand AddCommand { get; }
    public ICommand ShowDownloadsCommand { get; }

    /// <summary>From the downloads back to where a new dictionary comes from.</summary>
    public ICommand BackToAddCommand { get; }

    /// <summary>Choosing where a new dictionary comes from.</summary>
    public bool IsPickingSource => _pane == DictionariesPane.Add;

    /// <summary>Choosing a known dictionary to download.</summary>
    public bool IsPickingDownload => _pane == DictionariesPane.Download;

    /// <summary>The known dictionaries, a section per project (Proxmark3, Flipper Zero, Flipper Unleashed).</summary>
    public IReadOnlyList<KnownDictionarySection> DownloadSections { get; }

    public string DownloadBackTip => string.Format(Strings.Common_BackTo, Strings.Dictionaries_AddADictionary);

    /// <summary>The editor's Back: a new dictionary returns to where it came from, a saved one to the list.</summary>
    public string EditorBackTip => _pane != DictionariesPane.New ? Strings.Common_BackToTheList
        : _newFromDownload ? string.Format(Strings.Common_BackTo, Strings.Dictionaries_DownloadTitle)
        : DownloadBackTip;

    private void BeginAdd()
    {
        if (_selected is not null) SetSelected(null);
        Form = null;
        Pane = DictionariesPane.Add;
    }

    /// <summary>Downloads a known dictionary and opens it, like an imported one, to be reviewed before it is saved.</summary>
    private Task DownloadAsync(KnownDictionaryItemViewModel item) => RunAsync(async () =>
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() => item.IsDownloading = true);
        try
        {
            KeyDictionary dict;
            try { dict = await KnownDictionaries.DownloadAsync(item.Source, item.Source.Name); }
            catch (Exception ex) when (ex is not FormatException)
            {
                throw new InvalidOperationException(string.Format(Strings.Dictionaries_DlFailed, item.FileName, ex.Message), ex);
            }
            var freeName = _library.IsReady ? await _library.FreeNameAsync(dict.Name) : dict.Name;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                // Only while the downloads are still shown: going elsewhere meanwhile drops it.
                if (_pane != DictionariesPane.Download) return;
                dict.Folder = FolderTree.Location;
                dict.Name = freeName;
                OpenNew(dict, null);
                _newFromDownload = true;
                this.RaisePropertyChanged(nameof(EditorBackTip));
            });
        }
        finally { Avalonia.Threading.Dispatcher.UIThread.Post(() => item.IsDownloading = false); }
    });
    public ICommand CloseCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand DiscardCommand { get; }
    public ICommand CancelNewCommand { get; }
    public ICommand DuplicateCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }
    public ICommand ConfirmDeleteCommand { get; }

    /// <summary>The new dictionary was downloaded: dropping it returns to the downloads.</summary>
    private bool _newFromDownload;

    private async Task BeginNewAsync()
    {
        var name = _library.IsReady
            ? await _library.FreeNameAsync(Strings.Dictionaries_NewDictionary)
            : Strings.Dictionaries_NewDictionary;
        OpenNew(new KeyDictionary
        {
            Name = name,
            Folder = FolderTree.Location,
            KeyLength = _keyLengthFilter.Length == 0 ? 6 : _keyLengthFilter.Length,
        }, null);
    }

    /// <param name="source">Where it came from, under its name; none for one typed by hand.</param>
    private void OpenNew(KeyDictionary dict, string? source)
    {
        _newFromDownload = false;
        if (_selected is not null) SetSelected(null);
        Form = new DictionaryEditorViewModel(dict);
        FormSource = source;
        Pane = DictionariesPane.New;
    }

    // ---- Leaving unsaved work -------------------------------------------

    private Action? _pendingLeave;

    /// <summary>The open dictionary (saved and edited, or new) would be lost by navigating away.</summary>
    private bool HasUnsavedWork => _pane switch
    {
        DictionariesPane.Dictionary => _form?.IsDirty == true,
        DictionariesPane.New => _form is not null,
        DictionariesPane.KnownKeys => KnownEditor.IsDirty,
        _ => false,
    };

    /// <summary>Runs <paramref name="next"/> now, or holds it until the user saves or discards.</summary>
    private void LeaveThen(Action next)
    {
        if (!HasUnsavedWork) { next(); return; }
        _pendingLeave = next;
        this.RaisePropertyChanged(nameof(IsConfirmingLeave));
        this.RaisePropertyChanged(nameof(LeaveText));
        this.RaisePropertyChanged(nameof(IsAsking));
    }

    private void ResolveLeave(bool run)
    {
        var next = _pendingLeave;
        _pendingLeave = null;
        this.RaisePropertyChanged(nameof(IsConfirmingLeave));
        this.RaisePropertyChanged(nameof(IsAsking));
        if (run) next?.Invoke();
    }

    /// <summary>Asking whether to save before switching dictionary, closing or starting a new one.</summary>
    public bool IsConfirmingLeave => _pendingLeave is not null;

    public string LeaveText => _pane == DictionariesPane.New
        ? Strings.Dictionaries_SaveNewBeforeLeaving
        : _pane == DictionariesPane.KnownKeys ? Strings.Dictionaries_SaveKnownKeys
        : string.Format(Strings.Common_SaveChangesTo, _selected?.Name);

    public ICommand SaveAndLeaveCommand { get; }
    public ICommand DiscardAndLeaveCommand { get; }
    public ICommand StayCommand { get; }

    public bool IsConfirmingDelete
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsAsking));
        }
    }

    /// <summary>A question waits for an answer; the editor is dimmed until then.</summary>
    public bool IsAsking => IsConfirmingLeave || IsConfirmingDelete;

    // ---- Save / actions ---------------------------------------------------

    /// <returns>False when the dictionary could not be saved (it stays open).</returns>
    private async Task<bool> SaveAsync()
    {
        if (IsKnownKeys)
        {
            ClearSaveError();
            try { await KnownEditor.SaveAsync(); return true; }
            catch (Exception ex) { ReportSaveError(string.Format(Strings.Common_CouldNotSave, ex.Message)); return false; }
        }
        if (_form is not { } form || !_library.IsReady) return false;
        ClearSaveError();

        var isNew = _pane == DictionariesPane.New;
        if (!isNew && form.IsPaged)
        {
            try
            {
                await form.SavePagedAsync(_library);
            }
            catch (FormatException ex) { ReportSaveError(ex.Message); return false; }
            catch (Exception ex) { ReportSaveError(string.Format(Strings.Common_CouldNotSave, ex.Message)); return false; }

            try
            {
                var freshSummary = await _library.GetSummaryAsync(form.Id);
                if (freshSummary is not null)
                {
                    var firstPage = await _library.GetKeysPageAsync(freshSummary.Id, 0, DictionaryEditorViewModel.DefaultPageSize);
                    _selected = Dictionaries.FirstOrDefault(item => item.Id == freshSummary.Id)
                        ?? _folderNodes.FindVisibleItem(freshSummary.Id)
                        ?? new DictionaryItemViewModel(freshSummary);
                    RaiseSelectionChanged();
                    Form = new DictionaryEditorViewModel(freshSummary, _library, firstPage,
                        reportError: ReportSaveError, clearError: ClearSaveError);
                }
            }
            catch (Exception ex)
            {
                DiagnosticLog.Record("Refreshing saved paged dictionary failed", ex);
                ReportError(ex.Message);
            }
            return true;
        }

        KeyDictionary dict;
        try { dict = form.Build(); }
        catch (FormatException ex) { ReportSaveError(ex.Message); return false; }

        if (isNew) dict.Folder = FolderTree.Location;
        try
        {
            if (isNew) await _library.AddAsync(dict); else await _library.UpdateAsync(dict);
        }
        catch (Exception ex) { ReportSaveError(string.Format(Strings.Common_CouldNotSave, ex.Message)); return false; }

        if (isNew)
        {
            if (_keyLengthFilter.Length != 0 && !dict.HasKeysOfLength(_keyLengthFilter.Length))
                KeyLengthFilter = KeyLengthFilters[0];
            if (!new DictionaryItemViewModel(dict).Matches(_filter)) Filter = null;
            Pane = DictionariesPane.None;
            Form = null;
            await SelectByIdAsync(dict.Id);
            return true;
        }

        // Fresh editor so the saved state becomes the new baseline.
        _selected = Dictionaries.FirstOrDefault(item => item.Id == dict.Id)
            ?? _folderNodes.FindVisibleItem(dict.Id)
            ?? new DictionaryItemViewModel(dict);
        RaiseSelectionChanged();
        Form = new DictionaryEditorViewModel(dict);
        return true;
    }

    private async Task DiscardAsync()
    {
        ClearSaveError();
        try
        {
            if (IsKnownKeys) { await KnownEditor.ResetAsync(); return; }
            if (_selected is not { } s) return;
            if (s.LoadedDictionary is { } loaded)
                Form = new DictionaryEditorViewModel(loaded);
            else if (_library.IsReady)
            {
                var firstPage = await _library.GetKeysPageAsync(s.Id, 0, DictionaryEditorViewModel.DefaultPageSize);
                var summary = await _library.GetSummaryAsync(s.Id) ?? s.DictionarySummary;
                Form = new DictionaryEditorViewModel(summary, _library, firstPage,
                    reportError: ReportSaveError, clearError: ClearSaveError);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Discarding dictionary edits failed", ex);
            ReportError(ex.Message);
        }
    }

    private async Task DuplicateAsync()
    {
        if (_form is not { } form || !_library.IsReady) return;
        KeyDictionary dict;
        try { dict = await form.BuildFullAsync(_library); }
        catch (FormatException ex) { ReportError(ex.Message); return; }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Preparing dictionary copy failed", ex);
            ReportError(ex.Message);
            return;
        }
        try
        {
            // The copy takes the unsaved edits; the original stays as last saved.
            var copy = dict.Clone();
            copy.Name = await _library.FreeNameAsync(dict.Name);
            await _library.AddAsync(copy);
            await SelectByIdAsync(copy.Id);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Duplicating dictionary failed", ex);
            ReportError(ex.Message);
        }
    }

    private async Task ConfirmDeleteAsync()
    {
        if (_selected is not { } s || !_library.IsReady) return;
        var id = s.Id;
        SetSelected(null);
        try
        {
            await _library.RemoveAsync(id);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Deleting dictionary failed", ex);
            ReportError(ex.Message);
        }
    }

    private Task ImportAsync() => RunAsync(async () =>
    {
        var picked = await StorageService.OpenAsync(Strings.Dictionaries_ImportTitle, "json", "dic", "keys", "txt");
        if (picked is not { } file) return;

        var dicts = ParseImportedDictionaries(file.Name, file.Data);
        await ApplyImportedDictionariesAsync(file.Name, dicts);
    });

    internal static IReadOnlyList<KeyDictionary> ParseImportedDictionaries(string fileName, byte[] data)
    {
        var fallbackName = System.IO.Path.GetFileNameWithoutExtension(fileName);
        var text = Encoding.UTF8.GetString(data).TrimStart('﻿');
        List<KeyDictionary> dicts;
        try
        {
            if (fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(text) ?? throw new FormatException(Strings.Import_EmptyJson);
                if (ChameleonGuiImport.TryRead(node) is { Dictionaries.Count: > 0 } gui)
                    dicts = gui.Dictionaries.ToList();
                else if (node is System.Text.Json.Nodes.JsonArray list)
                    dicts = list.Where(n => n is not null).Select(n => KeyDictionary.FromJson(n!)).ToList();
                else if (node["dictionaries"] is System.Text.Json.Nodes.JsonArray wrapped)
                    dicts = wrapped.Where(n => n is not null).Select(n => KeyDictionary.FromJson(n!)).ToList();
                else
                    dicts = [KeyDictionary.FromJson(node)];
            }
            else
            {
                dicts = [KeyDictionary.FromText(fallbackName, text)];
            }
        }
        catch (Exception ex) { throw new FormatException($"{fileName}: {ex.Message}"); }

        var nonEmpty = dicts.Where(d => d.Count > 0).ToList();
        if (nonEmpty.Count == 0) throw new FormatException(string.Format(Strings.Dictionaries_NoValidKeys, fileName));
        foreach (var d in nonEmpty)
        {
            if (string.IsNullOrWhiteSpace(d.Name)) d.Name = fallbackName;
            d.Id = Guid.NewGuid().ToString();
        }
        return nonEmpty;
    }

    internal void ApplyImportedDictionaries(string fileName, IReadOnlyList<KeyDictionary> dicts) =>
        RunAsyncOrSyncInTests(() => ApplyImportedDictionariesAsync(fileName, dicts));

    internal async Task ApplyImportedDictionariesAsync(string fileName, IReadOnlyList<KeyDictionary> dicts)
    {
        var target = FolderTree.Location;
        if (dicts.Count == 1)
        {
            var dict = dicts[0];
            if (_library.IsReady) dict.Name = await _library.FreeNameAsync(dict.Name);
            dict.Folder = target;
            // Reviewed (name, color, keys) before it is saved, like a new one.
            OpenNew(dict, string.Format(Strings.Common_ImportedFrom, fileName));
            return;
        }
        if (target.Length > 0)
            foreach (var d in dicts)
                d.Folder = FolderPath.Combine(target, FolderPath.Normalize(d.Folder));
        await _library.EnsureUniqueNamesAsync(dicts);
        await _library.AddRangeAsync(dicts);
        await SelectByIdAsync(dicts[^1].Id);
        Notify(string.Format(Strings.Common_ImportedFrom, fileName));
    }

    private Task ExportAsync() => RunAsync(async () =>
    {
        if (_form is not { } form) return;
        var dict = await form.BuildFullAsync(_library);
        var safe = string.Concat(dict.Name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var data = Encoding.UTF8.GetBytes(dict.ToText());
        var name = await StorageService.SaveAsync(Strings.Dictionaries_ExportTitle, $"{safe}.dic", data, "dic");
        if (name is not null) Notify(string.Format(Strings.Common_SavedFile, name));
    });
}
