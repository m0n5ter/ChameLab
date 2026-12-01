using System;
using System.Collections.Generic;
using Avalonia.Media;
using ChameLab.Converters;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>One key list offered before a dump (the built-in keys or a saved dictionary), with a check box.</summary>
public sealed class DumpKeySourceViewModel(string id, string name, int keyCount, IReadOnlyList<byte[]> keys, bool isSelected,
    string? color = null, bool separatorAfter = false, string folder = "")
    : ReactiveObject
{
    public DumpKeySourceViewModel(string id, string name, IReadOnlyList<byte[]> keys, bool isSelected,
        string? color = null, bool separatorAfter = false, string folder = "")
        : this(id, name, keys.Count, keys, isSelected, color, separatorAfter, folder)
    {
    }

    public DumpKeySourceViewModel(string id, string name, int keyCount, bool isSelected,
        string? color = null, bool separatorAfter = false, string folder = "")
        : this(id, name, keyCount, Array.Empty<byte[]>(), isSelected, color, separatorAfter, folder)
    {
    }

    /// <summary>Dictionary id, or <see cref="BuiltInId"/> for the built-in keys; keeps the choice across rebuilds.</summary>
    public string Id { get; } = id;

    public string Name { get; } = name;

    /// <summary>The path of the dictionary's folder (see <see cref="Models.FolderPath"/>); empty for none and for the special sources.</summary>
    public string Folder { get; } = folder;
    public bool IsKnownCardKeys => Id == Services.KnownCardKeys.Id;

    /// <summary>Draw a divider after this row, separating the special sources from the user's dictionaries.</summary>
    public bool SeparatorAfter { get; } = separatorAfter;
    public IReadOnlyList<byte[]> Keys { get; } = keys;
    public int KeyCount { get; } = keyCount;
    public string CountText => Loc.Plural(Strings.Plural_Keys, KeyCount);

    /// <summary>The dictionary's color; null for the built-in and the known card keys.</summary>
    public IBrush? ColorBrush { get; } = HexBrushConverter.Brush(color);

    public bool IsSelected
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = isSelected;

    public const string BuiltInId = "";
}
