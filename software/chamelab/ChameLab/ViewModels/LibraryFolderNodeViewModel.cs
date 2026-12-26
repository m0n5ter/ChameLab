using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Behaviors;
using ChameLab.Collections;
using ChameLab.Models;
using ReactiveUI;

namespace ChameLab.ViewModels;

/// <summary>
/// Common marker for an expandable folder row in the Cards or Dictionaries list, used by drag-and-drop
/// targets so cards and dictionaries can be dropped onto any folder header in the list.
/// </summary>
public interface ILibraryFolderNode
{
    FolderBrowser Owner { get; }
    string Path { get; }
}

/// <summary>
/// An expandable folder entry displayed inline in a library list (Cards or Dictionaries).
/// Clicking toggles inline expansion to reveal direct items and nested expandable subfolders,
/// and supports drag-reordering within the folder as well as dragging items out onto other folders.
/// </summary>
public abstract class LibraryFolderNodeViewModel<TItem, TSelf> : ViewModelBase, ILibraryFolderNode, IReorderableList, IDropOutList
    where TItem : class
    where TSelf : LibraryFolderNodeViewModel<TItem, TSelf>
{
    private readonly Func<TItem, string> _itemId;
    private readonly Func<bool> _canReorder;
    private readonly Func<TItem?> _getSelected;
    private readonly Action<TItem> _selectItem;
    private readonly Action<IReadOnlyList<string>> _commitOrder;
    private readonly IDropOutList _dropOut;
    private readonly Action<TSelf> _toggleExpand;
    private bool _isExpanded;
    private bool _isLoading;
    private bool _isLoaded;
    private int _displayCount;
    private bool _syncingSelection;

    protected LibraryFolderNodeViewModel(
        FolderViewModel folder,
        Func<TItem, string> itemId,
        Func<bool> canReorder,
        Func<TItem?> getSelected,
        Action<TItem> selectItem,
        Action<IReadOnlyList<string>> commitOrder,
        IDropOutList dropOut,
        Action<TSelf> toggleExpand)
    {
        Folder = folder;
        _itemId = itemId;
        _canReorder = canReorder;
        _getSelected = getSelected;
        _selectItem = selectItem;
        _commitOrder = commitOrder;
        _dropOut = dropOut;
        _toggleExpand = toggleExpand;
        _displayCount = folder.Count;
        ToggleExpandCommand = ReactiveCommand.Create(() => _toggleExpand((TSelf)this));
    }

    public FolderViewModel Folder { get; }
    public FolderBrowser Owner => Folder.Owner;
    public string Path => Folder.Path;
    public string Name => Folder.Name;
    public ICommand ToggleExpandCommand { get; }
    public ICommand OpenCommand => Folder.OpenCommand;

    /// <summary>Direct items inside this folder (populated when expanded).</summary>
    public BulkObservableCollection<TItem> Items { get; } = [];

    /// <summary>Direct child folders inside this folder (populated when expanded).</summary>
    public ObservableCollection<TSelf> Subfolders { get; } = [];

    /// <summary>Whether the folder's contents are currently expanded inline.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            this.RaiseAndSetIfChanged(ref _isExpanded, value);
            this.RaisePropertyChanged(nameof(ShowEmptyMessage));
        }
    }

    /// <summary>True while lazily loading items after the user expands a folder.</summary>
    public bool IsLoading
    {
        get => _isLoading;
        internal set
        {
            if (_isLoading == value) return;
            this.RaiseAndSetIfChanged(ref _isLoading, value);
            this.RaisePropertyChanged(nameof(ShowEmptyMessage));
        }
    }

    /// <summary>Whether this node's contents have been populated for the current filter/view state.</summary>
    internal bool IsLoaded
    {
        get => _isLoaded;
        set => _isLoaded = value;
    }

    /// <summary>Whether this node matched by folder name in filter mode (so expanding shows all items passing non-text filters).</summary>
    internal bool IsNameMatchedBranch { get; set; }

    /// <summary>Item count displayed in the folder's badge (total recursive count, or matched count while filtering).</summary>
    public int DisplayCount
    {
        get => _displayCount;
        internal set
        {
            if (_displayCount == value) return;
            this.RaiseAndSetIfChanged(ref _displayCount, value);
            this.RaisePropertyChanged(nameof(CountText));
            this.RaisePropertyChanged(nameof(IsEmpty));
        }
    }

    public string CountText => Owner.CountText(_displayCount);
    public bool IsEmpty => _displayCount == 0 && !Folder.HasChildren;
    public bool HasItems => Items.Count > 0;
    public bool HasSubfolders => Subfolders.Count > 0;
    public bool ShowEmptyMessage => _isExpanded && !_isLoading && _isLoaded && Items.Count == 0 && Subfolders.Count == 0;

    /// <summary>
    /// Selection projection for the folder's inner ListBox: returns the page's selected item only
    /// when it lives in this folder's direct <see cref="Items"/>, and forwards picks back to the page.
    /// </summary>
    public TItem? SelectedItem
    {
        get
        {
            var selected = _getSelected();
            if (selected is null) return null;
            var id = _itemId(selected);
            return Items.FirstOrDefault(item => _itemId(item) == id);
        }
        set
        {
            if (_syncingSelection || value is null) return;
            _selectItem(value);
        }
    }

    internal void NotifyMetadataChanged()
    {
        this.RaisePropertyChanged(nameof(Path));
        this.RaisePropertyChanged(nameof(Name));
        this.RaisePropertyChanged(nameof(CountText));
        this.RaisePropertyChanged(nameof(IsEmpty));
    }

    internal void SetItems(IEnumerable<TItem> items)
    {
        _syncingSelection = true;
        try { Items.ReplaceAll(items); }
        finally { _syncingSelection = false; }
        this.RaisePropertyChanged(nameof(HasItems));
        this.RaisePropertyChanged(nameof(ShowEmptyMessage));
        this.RaisePropertyChanged(nameof(SelectedItem));
    }

    internal void ClearContents()
    {
        _isLoaded = false;
        _syncingSelection = true;
        try { Items.Clear(); }
        finally { _syncingSelection = false; }
        Subfolders.Clear();
        this.RaisePropertyChanged(nameof(HasItems));
        this.RaisePropertyChanged(nameof(HasSubfolders));
        this.RaisePropertyChanged(nameof(ShowEmptyMessage));
        this.RaisePropertyChanged(nameof(SelectedItem));
    }

    internal void SyncSubfolders(IReadOnlyList<TSelf> wanted)
    {
        for (var i = Subfolders.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Subfolders[i])) Subfolders.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = Subfolders.IndexOf(wanted[i]);
            if (at < 0) Subfolders.Insert(i, wanted[i]);
            else if (at != i) Subfolders.Move(at, i);
        }
        this.RaisePropertyChanged(nameof(HasSubfolders));
        this.RaisePropertyChanged(nameof(ShowEmptyMessage));
    }

    internal void SyncSelectionRecursive()
    {
        this.RaisePropertyChanged(nameof(SelectedItem));
        foreach (var child in Subfolders)
            child.SyncSelectionRecursive();
    }

    internal TItem? FindItemRecursive(string id)
    {
        foreach (var item in Items)
            if (_itemId(item) == id) return item;
        foreach (var child in Subfolders)
            if (child.FindItemRecursive(id) is { } found) return found;
        return null;
    }

    // ---- IReorderableList / IDropOutList ---------------------------------

    public bool CanReorder => _canReorder();
    IList IReorderableList.ReorderItems => Items;
    string IReorderableList.ReorderKey(object item) => _itemId((TItem)item);
    void IReorderableList.OpenItem(object item) => _selectItem((TItem)item);

    public void MoveItem(int from, int to)
    {
        if (!CanReorder || from == to || from < 0 || to < 0 || from >= Items.Count || to >= Items.Count) return;
        _syncingSelection = true;
        try { Items.Move(from, to); }
        finally { _syncingSelection = false; }
        this.RaisePropertyChanged(nameof(SelectedItem));
    }

    public void CommitOrder()
    {
        if (CanReorder)
            _commitOrder(Items.Select(_itemId).ToList());
    }

    bool IDropOutList.CanDropOut(object item, object target) => _dropOut.CanDropOut(item, target);
    void IDropOutList.DropOut(object item, object target) => _dropOut.DropOut(item, target);
}

/// <summary>Concrete expandable folder node for the Cards list (compiled XAML binding friendly).</summary>
public sealed class CardFolderNodeViewModel(
    FolderViewModel folder,
    Func<bool> canReorder,
    Func<CardItemViewModel?> getSelected,
    Action<CardItemViewModel> selectItem,
    Action<IReadOnlyList<string>> commitOrder,
    IDropOutList dropOut,
    Action<CardFolderNodeViewModel> toggleExpand)
    : LibraryFolderNodeViewModel<CardItemViewModel, CardFolderNodeViewModel>(
        folder, c => c.Id, canReorder, getSelected, selectItem, commitOrder, dropOut, toggleExpand);

/// <summary>Concrete expandable folder node for the Dictionaries list (compiled XAML binding friendly).</summary>
public sealed class DictionaryFolderNodeViewModel(
    FolderViewModel folder,
    Func<bool> canReorder,
    Func<DictionaryItemViewModel?> getSelected,
    Action<DictionaryItemViewModel> selectItem,
    Action<IReadOnlyList<string>> commitOrder,
    IDropOutList dropOut,
    Action<DictionaryFolderNodeViewModel> toggleExpand)
    : LibraryFolderNodeViewModel<DictionaryItemViewModel, DictionaryFolderNodeViewModel>(
        folder, d => d.Id, canReorder, getSelected, selectItem, commitOrder, dropOut, toggleExpand);

/// <summary>
/// Shared tree-building and expand/collapse logic for inline expandable folders in both
/// <see cref="CardsViewModel"/> and <see cref="DictionariesViewModel"/>.
/// </summary>
internal sealed class LibraryFolderTreeState<TItem, TNode>
    where TItem : class
    where TNode : LibraryFolderNodeViewModel<TItem, TNode>
{
    private readonly FolderBrowser _folderTree;
    private readonly Func<FolderViewModel, TNode> _createNode;
    private readonly Func<string, bool, CancellationToken, Task<IReadOnlyList<TItem>>> _queryFolderItems;
    private readonly Dictionary<string, TNode> _nodesByPath = new(StringComparer.Ordinal);
    private readonly HashSet<string> _searchExpanded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _searchCollapsed = new(StringComparer.Ordinal);
    private string _lastFilterKey = string.Empty;

    public LibraryFolderTreeState(
        FolderBrowser folderTree,
        Func<FolderViewModel, TNode> createNode,
        Func<string, bool, CancellationToken, Task<IReadOnlyList<TItem>>> queryFolderItems)
    {
        _folderTree = folderTree;
        _createNode = createNode;
        _queryFolderItems = queryFolderItems;
    }

    public ObservableCollection<TNode> RootNodes { get; } = [];

    public bool HasFolders => RootNodes.Count > 0;

    public void UpdateFilterKey(string filterKey)
    {
        if (string.Equals(_lastFilterKey, filterKey, StringComparison.Ordinal)) return;
        _lastFilterKey = filterKey;
        _searchExpanded.Clear();
        _searchCollapsed.Clear();
    }

    public TItem? FindVisibleItem(string id)
    {
        foreach (var node in RootNodes)
            if (node.FindItemRecursive(id) is { } found) return found;
        return null;
    }

    public void SyncSelections()
    {
        foreach (var node in RootNodes)
            node.SyncSelectionRecursive();
    }

    /// <summary>Rebuilds inline expandable folders for normal (unfiltered) browsing.</summary>
    public async Task RebuildNormalAsync(string scope, CancellationToken ct)
    {
        var childrenByParent = GroupScopeFolders(scope);
        PruneStaleNodes();
        var rootList = await BuildNormalChildrenAsync(scope, childrenByParent, ct);
        if (ct.IsCancellationRequested) return;
        SyncCollection(RootNodes, rootList);
    }

    /// <summary>
    /// Rebuilds inline expandable folders for filtered / searched browsing.
    /// Folders with matching items inside are auto-expanded; folders matching only by name are shown
    /// (with their ancestors auto-expanded) and can be expanded to inspect their contents.
    /// </summary>
    public async Task RebuildFilteredAsync(
        string scope,
        string? textFilter,
        bool hasNonTextFilter,
        IReadOnlyDictionary<string, List<TItem>> matchedByFolder,
        IReadOnlyDictionary<string, List<TItem>>? nonTextByFolder,
        CancellationToken ct)
    {
        var childrenByParent = GroupScopeFolders(scope);
        PruneStaleNodes();

        var matchedSubtreeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (folderPath, items) in matchedByFolder)
        {
            if (items.Count == 0 || folderPath.Length == 0) continue;
            foreach (var ancestor in FolderPath.SelfAndAncestors(folderPath))
                matchedSubtreeCounts[ancestor] = matchedSubtreeCounts.GetValueOrDefault(ancestor) + items.Count;
        }

        Dictionary<string, int>? nonTextSubtreeCounts = null;
        if (nonTextByFolder is not null)
        {
            nonTextSubtreeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (folderPath, items) in nonTextByFolder)
            {
                if (items.Count == 0 || folderPath.Length == 0) continue;
                foreach (var ancestor in FolderPath.SelfAndAncestors(folderPath))
                    nonTextSubtreeCounts[ancestor] = nonTextSubtreeCounts.GetValueOrDefault(ancestor) + items.Count;
            }
        }

        var trimmed = textFilter?.Trim();
        var hasText = !string.IsNullOrEmpty(trimmed);
        var nameMatched = new HashSet<string>(StringComparer.Ordinal);
        var hasNameMatchDescendant = new HashSet<string>(StringComparer.Ordinal);
        if (hasText)
        {
            foreach (var folder in _folderTree.Folders)
            {
                if (folder.Path.Length == 0 || !IsStrictlyUnder(folder.Path, scope)) continue;
                if (!FolderPath.Name(folder.Path).Contains(trimmed!, StringComparison.OrdinalIgnoreCase)) continue;
                if (hasNonTextFilter && nonTextSubtreeCounts is not null
                    && nonTextSubtreeCounts.GetValueOrDefault(folder.Path) == 0)
                    continue;
                nameMatched.Add(folder.Path);
                foreach (var ancestor in FolderPath.SelfAndAncestors(folder.Path).SkipLast(1))
                    if (IsStrictlyUnder(ancestor, scope))
                        hasNameMatchDescendant.Add(ancestor);
            }
        }

        var rootList = await BuildFilteredChildrenAsync(
            scope,
            insideNameMatchedBranch: false,
            childrenByParent,
            hasNonTextFilter,
            matchedByFolder,
            matchedSubtreeCounts,
            nonTextByFolder,
            nonTextSubtreeCounts,
            nameMatched,
            hasNameMatchDescendant,
            ct);
        if (ct.IsCancellationRequested) return;
        SyncCollection(RootNodes, rootList);
    }

    /// <summary>Toggles a folder node inline, lazily loading its items and child folders when expanded.</summary>
    public async Task ToggleExpandAsync(TNode node, bool hasFilters, Func<Task> rebuildFilteredAsync, CancellationToken ct)
    {
        var expanding = !node.IsExpanded;
        if (!hasFilters)
        {
            _folderTree.SetListExpanded(node.Path, expanding);
            node.IsExpanded = expanding;
            if (!expanding) return;

            var childrenByParent = GroupScopeFolders(node.Path);
            node.IsLoading = true;
            try
            {
                var items = await _queryFolderItems(node.Path, false, ct);
                if (ct.IsCancellationRequested || !node.IsExpanded) return;
                node.SetItems(items);
                var children = await BuildNormalChildrenAsync(node.Path, childrenByParent, ct);
                if (ct.IsCancellationRequested || !node.IsExpanded) return;
                node.SyncSubfolders(children);
                node.IsLoaded = true;
            }
            finally
            {
                node.IsLoading = false;
            }
            return;
        }

        // Filtered mode: record session override without mutating persistent manual expansion state.
        if (expanding)
        {
            _searchCollapsed.Remove(node.Path);
            _searchExpanded.Add(node.Path);
        }
        else
        {
            _searchExpanded.Remove(node.Path);
            _searchCollapsed.Add(node.Path);
        }

        if (!expanding || node.IsLoaded)
        {
            node.IsExpanded = expanding;
            return;
        }

        await rebuildFilteredAsync();
    }

    private async Task<List<TNode>> BuildNormalChildrenAsync(
        string parentPath,
        Dictionary<string, List<FolderViewModel>> childrenByParent,
        CancellationToken ct)
    {
        if (!childrenByParent.TryGetValue(parentPath, out var folders))
            return [];

        var result = new List<TNode>(folders.Count);
        foreach (var folder in folders)
        {
            var node = GetOrCreateNode(folder);
            node.IsNameMatchedBranch = false;
            node.DisplayCount = folder.Count;
            var expanded = _folderTree.IsListExpanded(folder.Path);
            node.IsExpanded = expanded;
            if (expanded)
            {
                var items = await _queryFolderItems(folder.Path, false, ct);
                if (ct.IsCancellationRequested) return result;
                node.SetItems(items);
                var subNodes = await BuildNormalChildrenAsync(folder.Path, childrenByParent, ct);
                if (ct.IsCancellationRequested) return result;
                node.SyncSubfolders(subNodes);
                node.IsLoaded = true;
            }
            else
            {
                node.ClearContents();
            }
            result.Add(node);
        }
        return result;
    }

    private async Task<List<TNode>> BuildFilteredChildrenAsync(
        string parentPath,
        bool insideNameMatchedBranch,
        Dictionary<string, List<FolderViewModel>> childrenByParent,
        bool hasNonTextFilter,
        IReadOnlyDictionary<string, List<TItem>> matchedByFolder,
        IReadOnlyDictionary<string, int> matchedSubtreeCounts,
        IReadOnlyDictionary<string, List<TItem>>? nonTextByFolder,
        IReadOnlyDictionary<string, int>? nonTextSubtreeCounts,
        HashSet<string> nameMatched,
        HashSet<string> hasNameMatchDescendant,
        CancellationToken ct)
    {
        if (!childrenByParent.TryGetValue(parentPath, out var folders))
            return [];

        var result = new List<TNode>();
        foreach (var folder in folders)
        {
            var matchedCount = matchedSubtreeCounts.GetValueOrDefault(folder.Path);
            var hasItemMatch = matchedCount > 0;
            var isNameMatch = nameMatched.Contains(folder.Path);
            var hasNameDesc = hasNameMatchDescendant.Contains(folder.Path);
            var nonTextCount = nonTextSubtreeCounts is not null
                ? nonTextSubtreeCounts.GetValueOrDefault(folder.Path)
                : folder.Count;

            var include = hasItemMatch || isNameMatch || hasNameDesc
                || (insideNameMatchedBranch && (!hasNonTextFilter || nonTextCount > 0));
            if (!include) continue;

            var node = GetOrCreateNode(folder);
            var nameBranch = !hasItemMatch && (isNameMatch || insideNameMatchedBranch);
            node.IsNameMatchedBranch = nameBranch;
            node.DisplayCount = hasItemMatch ? matchedCount : nonTextCount;

            var defaultExpanded = hasItemMatch || hasNameDesc;
            var expanded = _searchCollapsed.Contains(folder.Path) ? false
                : _searchExpanded.Contains(folder.Path) ? true
                : defaultExpanded;
            node.IsExpanded = expanded;

            if (expanded)
            {
                if (hasItemMatch)
                {
                    node.SetItems(matchedByFolder.TryGetValue(folder.Path, out var matchedItems) ? matchedItems : []);
                }
                else if (nameBranch)
                {
                    IReadOnlyList<TItem> items = nonTextByFolder is not null
                        ? (nonTextByFolder.TryGetValue(folder.Path, out var nonTextItems) ? nonTextItems : [])
                        : await _queryFolderItems(folder.Path, true, ct);
                    if (ct.IsCancellationRequested) return result;
                    node.SetItems(items);
                }
                else
                {
                    node.SetItems([]);
                }

                var subNodes = await BuildFilteredChildrenAsync(
                    folder.Path,
                    insideNameMatchedBranch: nameBranch,
                    childrenByParent,
                    hasNonTextFilter,
                    matchedByFolder,
                    matchedSubtreeCounts,
                    nonTextByFolder,
                    nonTextSubtreeCounts,
                    nameMatched,
                    hasNameMatchDescendant,
                    ct);
                if (ct.IsCancellationRequested) return result;
                node.SyncSubfolders(subNodes);
                node.IsLoaded = true;
            }
            else
            {
                node.ClearContents();
            }

            result.Add(node);
        }
        return result;
    }

    private Dictionary<string, List<FolderViewModel>> GroupScopeFolders(string scope)
    {
        var map = new Dictionary<string, List<FolderViewModel>>(StringComparer.Ordinal);
        foreach (var folder in _folderTree.Folders)
        {
            if (folder.Path.Length == 0 || !IsStrictlyUnder(folder.Path, scope)) continue;
            var parent = FolderPath.Parent(folder.Path);
            if (!map.TryGetValue(parent, out var list))
                map[parent] = list = [];
            list.Add(folder);
        }
        return map;
    }

    private static bool IsStrictlyUnder(string path, string scope) =>
        scope.Length == 0 || (FolderPath.IsWithin(path, scope) && !FolderPath.Same(path, scope));

    private TNode GetOrCreateNode(FolderViewModel folder)
    {
        if (_nodesByPath.TryGetValue(folder.Path, out var existing) && ReferenceEquals(existing.Folder, folder))
        {
            existing.NotifyMetadataChanged();
            return existing;
        }
        var created = _createNode(folder);
        _nodesByPath[folder.Path] = created;
        return created;
    }

    private void PruneStaleNodes()
    {
        var active = _folderTree.Folders.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var path in _nodesByPath.Keys.Where(p => !active.Contains(p)).ToList())
            _nodesByPath.Remove(path);
    }

    private static void SyncCollection(ObservableCollection<TNode> target, IReadOnlyList<TNode> wanted)
    {
        for (var i = target.Count - 1; i >= 0; i--)
            if (!wanted.Contains(target[i])) target.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = target.IndexOf(wanted[i]);
            if (at < 0) target.Insert(i, wanted[i]);
            else if (at != i) target.Move(at, i);
        }
    }
}
