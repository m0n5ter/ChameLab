using System;
using System.Collections.Generic;
using System.Linq;
using ChameLab.Models;
using ChameLab.Protocol;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>
/// One sector in the dump grid: the search state of its key A and key B, the
/// recovered keys as text, and whether all its blocks have been read.
/// </summary>
public sealed class DumpSectorRow : ReactiveObject, ISectorKeys, ISectorWriteProgress
{
    public DumpSectorRow(int sector)
    {
        Sector = sector;
        FirstBlock = MifareClassic.SectorFirstBlock(sector);
        LastBlock = FirstBlock + MifareClassic.BlocksInSector(sector) - 1;
    }

    public int Sector { get; }
    public int FirstBlock { get; }
    public int LastBlock { get; }

    private readonly Dictionary<int, MifareBlockState> _writeBlocks = new();
    private bool _sectorWriting;
    public SectorWriteState WriteState => _writeBlocks.Count == 0 ? SectorWriteState.None
        : _sectorWriting ? SectorWriteState.Writing
        : _writeBlocks.Values.Any(s => s is MifareBlockState.ReadError or MifareBlockState.NoKey) ? SectorWriteState.Error
        : _writeBlocks.Values.All(s => s == MifareBlockState.Read) ? SectorWriteState.Written
        : _writeBlocks.Values.Contains(MifareBlockState.Read) ? SectorWriteState.Partial
        : SectorWriteState.Pending;
    public double WriteProgress => _writeBlocks.Count == 0 ? 0
        : (double)_writeBlocks.Values.Count(s => s == MifareBlockState.Read) / _writeBlocks.Count;
    public string WriteText
    {
        get
        {
            if (WriteState == SectorWriteState.None) return string.Empty;
            var written = _writeBlocks.Values.Count(s => s == MifareBlockState.Read);
            var failed = _writeBlocks.Values.Count(s => s is MifareBlockState.ReadError or MifareBlockState.NoKey);
            var state = WriteState switch
            {
                SectorWriteState.Pending => Strings.Cards_NotWritten,
                SectorWriteState.Partial => Strings.Cards_PartlyWritten,
                SectorWriteState.Error => Strings.Cards_WriteError,
                _ => WriteState.ToString(),
            };
            return string.Format(Strings.Cards_SectorWriteState, state, written, _writeBlocks.Count) + (failed > 0 ? string.Format(Strings.Cards_FailedCount, failed) : string.Empty);
        }
    }

    public void BeginWrite(IEnumerable<int> blocks)
    {
        _writeBlocks.Clear();
        _sectorWriting = false;
        foreach (var b in blocks.Where(b => b >= FirstBlock && b <= LastBlock))
            _writeBlocks[b] = MifareBlockState.Pending;
        RaiseWriteProgress();
    }

    public void ApplyWrite(MifareBlockProgress p)
    {
        var changed = false;
        for (var b = Math.Max(FirstBlock, p.First); b <= LastBlock && b < p.First + p.Count; b++)
            if (_writeBlocks.ContainsKey(b)) { _writeBlocks[b] = p.State; changed = true; }
        if (changed)
        {
            if (p.State == MifareBlockState.Reading) _sectorWriting = true;
            if (_writeBlocks.Values.All(s => s is MifareBlockState.Read or MifareBlockState.ReadError or MifareBlockState.NoKey))
                _sectorWriting = false;
            RaiseWriteProgress();
        }
    }

    public void StopWrite()
    {
        _sectorWriting = false;
        foreach (var b in _writeBlocks.Keys.ToArray())
            if (_writeBlocks[b] == MifareBlockState.Reading) _writeBlocks[b] = MifareBlockState.Pending;
        RaiseWriteProgress();
    }

    private void RaiseWriteProgress()
    {
        this.RaisePropertyChanged(nameof(WriteState));
        this.RaisePropertyChanged(nameof(WriteProgress));
        this.RaisePropertyChanged(nameof(WriteText));
    }

    private bool _isRead;
    public bool IsRead => _isRead;

    public void UpdateReadState(MifareDump dump)
    {
        this.RaiseAndSetIfChanged(ref _isRead,
            Enumerable.Range(FirstBlock, LastBlock - FirstBlock + 1).All(b => dump.GetBlock(b) is { Length: 16 }),
            nameof(IsRead));
        var trailer = dump.GetBlock(LastBlock);
        // Display stored keys offline; authentication state still comes only from ApplyKey.
        // An unknown key's trailer bytes are zeros, not the key, so it shows as unknown.
        this.RaiseAndSetIfChanged(ref _savedKeyA,
            trailer is { Length: 16 } && !dump.KeyAUnknown[Sector] ? Convert.ToHexString(trailer.AsSpan(0, 6)) : null, nameof(KeyAText));
        this.RaiseAndSetIfChanged(ref _savedKeyB,
            trailer is { Length: 16 } && !dump.KeyBUnknown[Sector] ? Convert.ToHexString(trailer.AsSpan(10, 6)) : null, nameof(KeyBText));
    }

    private string? _savedKeyA;
    private string? _savedKeyB;
    public bool HasSavedKeyA => _savedKeyA is not null;
    public bool HasSavedKeyB => _savedKeyB is not null;

    /// <summary>Reset authentication and display the editor's current dump without replacing this row.</summary>
    internal void ResetRecovery(MifareDump? dump)
    {
        var oldA = KeyAText;
        var oldB = KeyBText;
        var trailer = dump?.GetBlock(LastBlock);
        _savedKeyA = trailer is { Length: 16 } && !dump!.KeyAUnknown[Sector] ? Convert.ToHexString(trailer.AsSpan(0, 6)) : null;
        _savedKeyB = trailer is { Length: 16 } && !dump!.KeyBUnknown[Sector] ? Convert.ToHexString(trailer.AsSpan(10, 6)) : null;
        _keyA = dump?.KeyA[Sector] is { } a ? Convert.ToHexString(a) : null;
        _keyB = dump?.KeyB[Sector] is { } b ? Convert.ToHexString(b) : null;
        _keyAProgress = _keyBProgress = null;
        this.RaiseAndSetIfChanged(ref _isRead, dump is not null
            && Enumerable.Range(FirstBlock, LastBlock - FirstBlock + 1).All(b => dump.GetBlock(b) is { Length: 16 }), nameof(IsRead));
        this.RaiseAndSetIfChanged(ref _keyAState, _keyA is null ? KeyCellState.Unknown : KeyCellState.Found, nameof(KeyAState));
        this.RaiseAndSetIfChanged(ref _keyBState, _keyB is null ? KeyCellState.Unknown : KeyCellState.Found, nameof(KeyBState));
        this.RaiseAndSetIfChanged(ref _keyAFraction, -1, nameof(KeyAProgress));
        this.RaiseAndSetIfChanged(ref _keyBFraction, -1, nameof(KeyBProgress));
        if (KeyAText != oldA) this.RaisePropertyChanged(nameof(KeyAText));
        if (KeyBText != oldB) this.RaisePropertyChanged(nameof(KeyBText));
    }

    private KeyCellState _keyAState;
    private string? _keyA;
    private string? _keyAProgress;
    private double _keyAFraction = -1;
    public KeyCellState KeyAState => _keyAState;
    public double KeyAProgress => _keyAFraction;
    public string KeyAText => CellText(_keyAState, _keyA ?? _savedKeyA, _keyAProgress);

    private KeyCellState _keyBState;
    private string? _keyB;
    private string? _keyBProgress;
    private double _keyBFraction = -1;
    public KeyCellState KeyBState => _keyBState;
    public double KeyBProgress => _keyBFraction;
    public string KeyBText => CellText(_keyBState, _keyB ?? _savedKeyB, _keyBProgress);

    private static string CellText(KeyCellState state, string? key, string? progress) => state switch
    {
        KeyCellState.Found => key ?? string.Empty,
        KeyCellState.Searching => progress is null ? Strings.Cards_Searching : string.Format(Strings.Cards_SearchingProgress, progress),
        KeyCellState.NotFound => Strings.Cards_NotFound,
        _ => key ?? "-",
    };

    /// <summary>Return interrupted searches to the untried state, keeping confirmed keys.</summary>
    public void StopSearch()
    {
        if (_keyAState == KeyCellState.Searching)
        {
            _keyAState = KeyCellState.Unknown;
            this.RaisePropertyChanged(nameof(KeyAState));
            this.RaisePropertyChanged(nameof(KeyAText));
        }
        if (_keyBState == KeyCellState.Searching)
        {
            _keyBState = KeyCellState.Unknown;
            this.RaisePropertyChanged(nameof(KeyBState));
            this.RaisePropertyChanged(nameof(KeyBText));
        }
    }

    /// <summary>Applies a key-search tick (searching progress, a found key, or a dead end).</summary>
    public void ApplyKey(MifareKeyProgress p)
    {
        var state = p.Phase switch
        {
            MifareKeyPhase.Found => KeyCellState.Found,
            MifareKeyPhase.NotFound => KeyCellState.NotFound,
            _ => KeyCellState.Searching,
        };
        var hex = p.Key is null ? null : Convert.ToHexString(p.Key);
        var progress = p.Total > 0 ? $"{p.Tried}/{p.Total}" : null;
        var fraction = p.Total > 0 ? Math.Clamp((double)p.Tried / p.Total, 0, 1) : -1;
        if (p.KeyType == MfKeyType.A)
        {
            if (hex is not null) _keyA = hex;
            _keyAProgress = progress;
            _keyAFraction = fraction;
            _keyAState = state;
            this.RaisePropertyChanged(nameof(KeyAState));
            this.RaisePropertyChanged(nameof(KeyAProgress));
            this.RaisePropertyChanged(nameof(KeyAText));
        }
        else
        {
            if (hex is not null) _keyB = hex;
            _keyBProgress = progress;
            _keyBFraction = fraction;
            _keyBState = state;
            this.RaisePropertyChanged(nameof(KeyBState));
            this.RaisePropertyChanged(nameof(KeyBProgress));
            this.RaisePropertyChanged(nameof(KeyBText));
        }
    }
}
