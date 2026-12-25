using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using ChameLab.Controls;
using ChameLab.Localization;
using ChameLab.Models;
using ReactiveUI;

namespace ChameLab.ViewModels;

public sealed record DesfireInfoCell(string Label, string Value, string CopyText, string? Tip, bool IsMono = false);

public sealed record DesfireBadgeItem(string Text, string? Tip, bool IsWarning = false);

public sealed record DesfireRecordDisplayItem(string IndexText, string PreviewHex, string CopyHex);

public sealed class DesfireFileViewModel : ViewModelBase
{
    private readonly DesfireFileSnapshot _file;
    private bool _isHexExpanded;
    private HexBuffer? _hexBuffer;

    public DesfireFileViewModel(DesfireFileSnapshot file)
    {
        _file = file;
        FileIdText = $"0x{file.FileId:X2}";
        FileTypeText = FormatFileType(file.FileType);
        CommModeText = FormatCommMode(file.CommMode);
        SizeText = FormatSize(file);
        AccessRightsSummary = FormatAccessRights(file);
        AccessRightsTip = $"AR 0x{file.AccessRights:X4}";
        StatusText = FormatStatus(file.Status);
        StatusTip = file.DesfireStatusCode.HasValue
            ? $"{StatusText} (0x{file.DesfireStatusCode.Value:X2})"
            : StatusText;
        IsStatusOk = file.Status == DesfireReadStatus.Ok;
        IsStatusLocked = file.Status == DesfireReadStatus.Unauthorized;
        IsStatusEmpty = file.Status == DesfireReadStatus.Empty;
        IsStatusWarn = file.Status is DesfireReadStatus.Interrupted or DesfireReadStatus.LimitExceeded or DesfireReadStatus.Unsupported;
        IsStatusError = file.Status == DesfireReadStatus.Error;
        IsReadable = file.Status is DesfireReadStatus.Ok or DesfireReadStatus.Empty;

        // Value file fields
        if (file.FileType == DesfireFileType.Value)
        {
            HasValue = file.Value.HasValue;
            ValueText = file.Value?.ToString("N0", CultureInfo.CurrentCulture) ?? string.Empty;
            if (file.LowerLimit.HasValue && file.UpperLimit.HasValue)
            {
                ValueLimitsText = string.Format(
                    Strings.Cards_DesfireValueLimits,
                    file.LowerLimit.Value.ToString("N0", CultureInfo.CurrentCulture),
                    file.UpperLimit.Value.ToString("N0", CultureInfo.CurrentCulture));
            }
            if (file.LimitedCreditEnabled is > 0 && file.LimitedCreditValue.HasValue)
            {
                LimitedCreditText = string.Format(
                    Strings.Cards_DesfireLimitedCredit,
                    file.LimitedCreditValue.Value.ToString("N0", CultureInfo.CurrentCulture));
            }
        }

        // Standard / Backup data
        if (file.Data.Length > 0)
        {
            HasData = true;
            CopyHexText = Hex.Spaced(file.Data);
            PreviewHex = FormatPreviewHex(file.Data, 32);
        }

        // Record files
        if (file.Records.Count > 0)
        {
            var items = new List<DesfireRecordDisplayItem>(file.Records.Count);
            for (var i = 0; i < file.Records.Count; i++)
            {
                var rec = file.Records[i];
                items.Add(new DesfireRecordDisplayItem(
                    string.Format(Strings.Cards_DesfireRecordIndex, i + 1),
                    FormatPreviewHex(rec, 32),
                    Hex.Spaced(rec)));
            }
            Records = items;
            HasRecords = true;
            CopyHexText = string.Join(Environment.NewLine, file.Records.Select(Hex.Spaced));
        }

        CanInspectHex = HasData || HasRecords;
        ToggleHexCommand = ReactiveCommand.Create(() =>
        {
            if (!CanInspectHex) return;
            IsHexExpanded = !IsHexExpanded;
        });
    }

    public string FileIdText { get; }
    public string FileTypeText { get; }
    public string CommModeText { get; }
    public string SizeText { get; }
    public string AccessRightsSummary { get; }
    public string AccessRightsTip { get; }
    public string StatusText { get; }
    public string StatusTip { get; }

    public bool IsStatusOk { get; }
    public bool IsStatusLocked { get; }
    public bool IsStatusEmpty { get; }
    public bool IsStatusWarn { get; }
    public bool IsStatusError { get; }
    public bool IsReadable { get; }

    public bool HasValue { get; }
    public string ValueText { get; } = string.Empty;
    public string? ValueLimitsText { get; }
    public string? LimitedCreditText { get; }
    public bool HasValueDetails => HasValue || ValueLimitsText is not null || LimitedCreditText is not null;

    public bool HasData { get; }
    public string PreviewHex { get; } = string.Empty;
    public string CopyHexText { get; } = string.Empty;

    public bool HasRecords { get; }
    public IReadOnlyList<DesfireRecordDisplayItem> Records { get; } = [];

    public bool CanInspectHex { get; }
    public ICommand ToggleHexCommand { get; }

    public bool IsHexExpanded
    {
        get => _isHexExpanded;
        set
        {
            if (_isHexExpanded == value) return;
            this.RaiseAndSetIfChanged(ref _isHexExpanded, value);
            this.RaisePropertyChanged(nameof(HexToggleLabel));
            if (value && _hexBuffer is null)
            {
                _hexBuffer = BuildHexBuffer(_file);
                this.RaisePropertyChanged(nameof(HexBuffer));
            }
        }
    }

    public string HexToggleLabel => _isHexExpanded ? Strings.Cards_DesfireHideHex : Strings.Cards_DesfireViewHex;

    public HexBuffer? HexBuffer => _hexBuffer;

    private static HexBuffer BuildHexBuffer(DesfireFileSnapshot file)
    {
        if (file.Records.Count > 0)
        {
            var rowLen = Math.Max(1, file.Records.Max(r => r.Length));
            var rows = file.Records.Select(r =>
            {
                if (r.Length == rowLen) return (byte[])r.Clone();
                var padded = new byte[rowLen];
                r.CopyTo(padded, 0);
                return padded;
            }).ToList();
            return new HexBuffer(rows, rowLen)
            {
                IsReadOnly = true,
                RowLabel = r => $"#{r + 1:D2}",
            };
        }

        const int bytesPerRow = 16;
        var data = file.Data;
        var rowCount = Math.Max(1, (data.Length + bytesPerRow - 1) / bytesPerRow);
        var chunks = new List<byte[]>(rowCount);
        for (var offset = 0; offset < data.Length; offset += bytesPerRow)
        {
            var len = Math.Min(bytesPerRow, data.Length - offset);
            chunks.Add(data[offset..(offset + len)]);
        }
        return new HexBuffer(chunks, bytesPerRow)
        {
            IsReadOnly = true,
            VariableRowLength = true,
            RowLabel = r => $"{r * bytesPerRow:X4}",
        };
    }

    internal static string FormatPreviewHex(byte[] bytes, int maxBytes)
    {
        var take = Math.Min(bytes.Length, maxBytes);
        var hex = Hex.Spaced(take == bytes.Length ? bytes : bytes[..take]);
        return bytes.Length > take ? hex + " …" : hex;
    }

    internal static string FormatStatus(DesfireReadStatus status) => status switch
    {
        DesfireReadStatus.Ok => Strings.Cards_DesfireStatusOk,
        DesfireReadStatus.Empty => Strings.Cards_DesfireStatusEmpty,
        DesfireReadStatus.Unauthorized => Strings.Cards_DesfireStatusLocked,
        DesfireReadStatus.Unsupported => Strings.Cards_DesfireStatusUnsupported,
        DesfireReadStatus.LimitExceeded => Strings.Cards_DesfireStatusLimit,
        DesfireReadStatus.Interrupted => Strings.Cards_DesfireStatusInterrupted,
        _ => Strings.Cards_DesfireStatusError,
    };

    private static string FormatFileType(DesfireFileType type) => type switch
    {
        DesfireFileType.StandardData => Strings.Cards_DesfireFileTypeStandard,
        DesfireFileType.BackupData => Strings.Cards_DesfireFileTypeBackup,
        DesfireFileType.Value => Strings.Cards_DesfireFileTypeValue,
        DesfireFileType.LinearRecord => Strings.Cards_DesfireFileTypeLinear,
        DesfireFileType.CyclicRecord => Strings.Cards_DesfireFileTypeCyclic,
        _ => Strings.Cards_DesfireFileTypeUnknown,
    };

    private static string FormatCommMode(DesfireCommMode mode) => mode switch
    {
        DesfireCommMode.Plain => "Plain",
        DesfireCommMode.Mac => "MAC",
        DesfireCommMode.Enciphered => "Enc",
        _ => "?",
    };

    private static string FormatSize(DesfireFileSnapshot file) => file.FileType switch
    {
        DesfireFileType.LinearRecord or DesfireFileType.CyclicRecord =>
            string.Format(Strings.Cards_DesfireRecordsCount, file.CurrentRecords, file.MaxRecords, file.Size),
        DesfireFileType.Value => "4 B",
        _ => $"{file.Size} B",
    };

    private static string FormatAccessRights(DesfireFileSnapshot file) =>
        $"R: {FormatNibble(file.ReadAccessNibble)} · W: {FormatNibble(file.WriteAccessNibble)} · RW: {FormatNibble(file.ReadWriteAccessNibble)} · Chg: {FormatNibble(file.ChangeAccessNibble)}";

    private static string FormatNibble(int nibble) => nibble switch
    {
        0x0E => Strings.Cards_DesfireAccessFree,
        0x0F => Strings.Cards_DesfireAccessNever,
        _ => string.Format(Strings.Cards_DesfireAccessKey, nibble),
    };
}

public sealed class DesfireAppViewModel : ViewModelBase
{
    private readonly IReadOnlyList<DesfireFileViewModel> _allFiles;
    private IReadOnlyList<DesfireFileViewModel> _visibleFiles;
    private bool _isExpanded;

    public DesfireAppViewModel(DesfireApplicationSnapshot app, bool defaultExpanded)
    {
        RawAid = app.Aid.ToUpperInvariant();
        AidDisplay = FormatAid(RawAid);
        AidHeader = $"AID {AidDisplay}";

        if (DesfireKeySettingsInfo.Decode(app.KeySettings, app.MaxKeys) is { } ks)
        {
            KeysText = string.Format(Strings.Cards_DesfireAppKeys, ks.KeyCount, ks.KeyType);
            KeysTip = $"KeySettings 0x{ks.KeySettings:X2}, MaxKeys 0x{ks.MaxKeys:X2}";
        }

        _allFiles = app.Files.Select(f => new DesfireFileViewModel(f)).ToList();
        _visibleFiles = _allFiles;
        ReadableFileCount = _allFiles.Count(f => f.IsReadable);
        TotalFileCount = _allFiles.Count;
        FilesCountText = TotalFileCount > 0
            ? string.Format(Strings.Cards_DesfireFilesReadCount, ReadableFileCount, TotalFileCount)
            : string.Empty;

        StatusText = DesfireFileViewModel.FormatStatus(app.FileListStatus);
        StatusTip = app.DesfireStatusCode.HasValue
            ? $"{StatusText} (0x{app.DesfireStatusCode.Value:X2})"
            : StatusText;
        IsStatusOk = app.FileListStatus == DesfireReadStatus.Ok;
        IsStatusLocked = app.FileListStatus == DesfireReadStatus.Unauthorized;
        IsStatusEmpty = app.FileListStatus == DesfireReadStatus.Empty;
        IsStatusWarn = app.FileListStatus is DesfireReadStatus.Interrupted or DesfireReadStatus.LimitExceeded or DesfireReadStatus.Unsupported;
        IsStatusError = app.FileListStatus == DesfireReadStatus.Error;

        if (_allFiles.Count == 0)
        {
            EmptyMessage = app.FileListStatus == DesfireReadStatus.Unauthorized
                ? Strings.Cards_DesfireAppLocked
                : Strings.Cards_DesfireAppEmpty;
        }

        _isExpanded = defaultExpanded;
    }

    public string RawAid { get; }
    public string AidDisplay { get; }
    public string AidHeader { get; }
    public string? KeysText { get; }
    public string? KeysTip { get; }
    public bool HasKeysText => !string.IsNullOrEmpty(KeysText);

    public int ReadableFileCount { get; }
    public int TotalFileCount { get; }
    public string FilesCountText { get; }
    public bool HasFilesCount => !string.IsNullOrEmpty(FilesCountText);

    public string StatusText { get; }
    public string StatusTip { get; }
    public bool IsStatusOk { get; }
    public bool IsStatusLocked { get; }
    public bool IsStatusEmpty { get; }
    public bool IsStatusWarn { get; }
    public bool IsStatusError { get; }

    public string? EmptyMessage { get; }
    public bool HasEmptyMessage => !string.IsNullOrEmpty(EmptyMessage) && _visibleFiles.Count == 0;

    public IReadOnlyList<DesfireFileViewModel> VisibleFiles => _visibleFiles;
    public bool HasVisibleFiles => _visibleFiles.Count > 0;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => this.RaiseAndSetIfChanged(ref _isExpanded, value);
    }

    public bool ApplyFilter(bool readableOnly)
    {
        _visibleFiles = readableOnly
            ? _allFiles.Where(f => f.IsReadable).ToList()
            : _allFiles;
        this.RaisePropertyChanged(nameof(VisibleFiles));
        this.RaisePropertyChanged(nameof(HasVisibleFiles));
        this.RaisePropertyChanged(nameof(HasEmptyMessage));
        return !readableOnly || _visibleFiles.Count > 0;
    }

    private static string FormatAid(string aid)
    {
        if (aid.Length == 6) return $"{aid[..2]} {aid[2..4]} {aid[4..6]}";
        return aid;
    }
}

public sealed class DesfireViewModel : ViewModelBase
{
    private DesfireSnapshot? _snapshot;
    private DesfireChipVersion? _probedVersion;
    private byte[] _uid = [];
    private bool _readableOnly;
    private IReadOnlyList<DesfireInfoCell> _infoCells = [];
    private IReadOnlyList<DesfireBadgeItem> _badges = [];
    private IReadOnlyList<DesfireAppViewModel> _allApps = [];
    private IReadOnlyList<DesfireAppViewModel> _visibleApps = [];

    public bool HasSnapshot => _snapshot is not null;
    public bool HasProbedVersion => _snapshot is null && _probedVersion is { IsValid: true };
    public bool IsPartial => _snapshot?.IsPartial == true;

    public string SummaryText
    {
        get
        {
            if (_snapshot is { } d)
                return string.Format(Strings.Cards_DesfireSummary, d.Version.VariantName, d.Applications.Count, d.ReadableFiles, d.TotalFiles);
            if (_probedVersion is { IsValid: true } v)
                return string.IsNullOrEmpty(v.StorageSizeText) ? v.VariantName : $"{v.VariantName} · {v.StorageSizeText}";
            return string.Empty;
        }
    }

    public bool HasSummaryText => !string.IsNullOrEmpty(SummaryText);
    public string ReadButtonLabel => HasSnapshot ? Strings.Cards_DesfireReadAgain : Strings.Cards_ReadDesfire;
    public string ReadHintText => HasProbedVersion ? Strings.Cards_DesfireProbedHint : Strings.Cards_DesfireReadHint;

    public IReadOnlyList<DesfireInfoCell> InfoCells => _infoCells;
    public bool HasInfoCells => _infoCells.Count > 0;

    public IReadOnlyList<DesfireBadgeItem> Badges => _badges;
    public bool HasBadges => _badges.Count > 0;

    public bool ShowFilter => _snapshot is { TotalFiles: > 0 };

    public bool IsFilterAll
    {
        get => !_readableOnly;
        set { if (value) ReadableOnly = false; }
    }

    public bool IsFilterReadable
    {
        get => _readableOnly;
        set { if (value) ReadableOnly = true; }
    }

    public bool ReadableOnly
    {
        get => _readableOnly;
        set
        {
            if (_readableOnly == value) return;
            this.RaiseAndSetIfChanged(ref _readableOnly, value);
            this.RaisePropertyChanged(nameof(IsFilterAll));
            this.RaisePropertyChanged(nameof(IsFilterReadable));
            RefreshVisibleApps();
        }
    }

    public string? DirectoryMessage { get; private set; }
    public bool HasDirectoryMessage => !string.IsNullOrEmpty(DirectoryMessage);
    public bool DirectoryMessageIsWarning { get; private set; }

    public IReadOnlyList<DesfireAppViewModel> VisibleApplications => _visibleApps;
    public bool HasVisibleApplications => _visibleApps.Count > 0;
    public bool ShowNoFilterMatches => HasSnapshot && _allApps.Count > 0 && _visibleApps.Count == 0 && _readableOnly;

    public void Update(DesfireSnapshot? snapshot, DesfireChipVersion? probedVersion, byte[] uid)
    {
        _snapshot = snapshot;
        _probedVersion = probedVersion;
        _uid = uid;
        if (snapshot is null) _readableOnly = false;

        BuildInfo();
        BuildApplications();
        RaiseAll();
    }

    private void BuildInfo()
    {
        var cells = new List<DesfireInfoCell>();
        var badges = new List<DesfireBadgeItem>();

        var version = _snapshot?.Version is { IsValid: true } sv ? sv
            : _probedVersion is { IsValid: true } pv ? pv
            : null;

        if (version is not null)
        {
            cells.Add(new DesfireInfoCell(Strings.Cards_DesfireChip, version.VariantName, version.VariantName, version.VendorName));
            if (!string.IsNullOrEmpty(version.StorageSizeText))
            {
                cells.Add(new DesfireInfoCell(
                    Strings.Cards_DesfireMemory,
                    version.StorageSizeText,
                    version.StorageSizeText,
                    $"{version.StorageSizeBytes} B"));
            }
            if (version.HardwareVersionText is { } hw && version.SoftwareVersionText is { } sw)
            {
                var verText = $"HW {hw} · SW {sw}";
                cells.Add(new DesfireInfoCell(Strings.Cards_DesfireVersion, verText, version.RawHex, version.RawHex, IsMono: true));
            }
            if (version.ProductionWeek is { } week && version.ProductionYear is { } year)
            {
                var prod = string.Format(Strings.Cards_DesfireProductionWeekYear, week, year);
                var tip = version.BatchHex is { } batch ? $"Batch {batch}" : null;
                cells.Add(new DesfireInfoCell(Strings.Cards_DesfireProduction, prod, prod, tip));
            }
        }

        if (_snapshot is not null && DesfireKeySettingsInfo.Decode(_snapshot.MasterKeySettings, _snapshot.MasterMaxKeys) is { } picc)
        {
            var keysVal = string.Format(Strings.Cards_DesfireAppKeys, picc.KeyCount, picc.KeyType);
            var raw = $"{picc.KeySettings:X2} {picc.MaxKeys:X2}";
            cells.Add(new DesfireInfoCell(Strings.Cards_DesfirePiccKeys, keysVal, raw, $"KeySettings 0x{picc.KeySettings:X2}, MaxKeys 0x{picc.MaxKeys:X2}"));

            badges.Add(new DesfireBadgeItem(
                picc.FreeDirectoryList ? Strings.Cards_DesfireFreeList : Strings.Cards_DesfireAuthList,
                null,
                IsWarning: !picc.FreeDirectoryList));
            if (picc.FreeCreateDelete)
                badges.Add(new DesfireBadgeItem(Strings.Cards_DesfireFreeCreateDelete, null));
            if (!picc.ConfigChangeable)
                badges.Add(new DesfireBadgeItem(Strings.Cards_DesfireConfigLocked, null));
        }

        if (_uid.Length == 4 && _uid[0] == 0x08 && (HasSnapshot || HasProbedVersion))
            badges.Insert(0, new DesfireBadgeItem(Strings.Cards_DesfireRandomUid, Strings.Cards_DesfireRandomUidTip, IsWarning: true));

        _infoCells = cells;
        _badges = badges;
    }

    private void BuildApplications()
    {
        DirectoryMessage = null;
        DirectoryMessageIsWarning = false;

        if (_snapshot is null)
        {
            _allApps = [];
            _visibleApps = [];
            return;
        }

        if (_snapshot.Applications.Count == 0)
        {
            _allApps = [];
            _visibleApps = [];
            switch (_snapshot.DirectoryStatus)
            {
                case DesfireReadStatus.Empty:
                case DesfireReadStatus.Ok:
                    DirectoryMessage = Strings.Cards_DesfireDirEmpty;
                    break;
                case DesfireReadStatus.Unauthorized:
                    DirectoryMessage = Strings.Cards_DesfireDirLocked;
                    DirectoryMessageIsWarning = true;
                    break;
                default:
                    var code = _snapshot.DirectoryStatusCode.HasValue
                        ? $"0x{_snapshot.DirectoryStatusCode.Value:X2}"
                        : DesfireFileViewModel.FormatStatus(_snapshot.DirectoryStatus);
                    DirectoryMessage = string.Format(Strings.Cards_DesfireDirError, code);
                    DirectoryMessageIsWarning = true;
                    break;
            }
            return;
        }

        var expandAll = _snapshot.Applications.Count <= 3;
        _allApps = _snapshot.Applications
            .Select(a => new DesfireAppViewModel(
                a,
                defaultExpanded: expandAll || a.Files.Any(f => f.Status == DesfireReadStatus.Ok)))
            .ToList();
        RefreshVisibleApps(notify: false);
    }

    private void RefreshVisibleApps(bool notify = true)
    {
        var visible = new List<DesfireAppViewModel>(_allApps.Count);
        foreach (var app in _allApps)
        {
            if (app.ApplyFilter(_readableOnly))
                visible.Add(app);
        }
        _visibleApps = visible;
        if (!notify) return;
        this.RaisePropertyChanged(nameof(VisibleApplications));
        this.RaisePropertyChanged(nameof(HasVisibleApplications));
        this.RaisePropertyChanged(nameof(ShowNoFilterMatches));
    }

    private void RaiseAll()
    {
        this.RaisePropertyChanged(nameof(HasSnapshot));
        this.RaisePropertyChanged(nameof(HasProbedVersion));
        this.RaisePropertyChanged(nameof(IsPartial));
        this.RaisePropertyChanged(nameof(SummaryText));
        this.RaisePropertyChanged(nameof(HasSummaryText));
        this.RaisePropertyChanged(nameof(ReadButtonLabel));
        this.RaisePropertyChanged(nameof(ReadHintText));
        this.RaisePropertyChanged(nameof(InfoCells));
        this.RaisePropertyChanged(nameof(HasInfoCells));
        this.RaisePropertyChanged(nameof(Badges));
        this.RaisePropertyChanged(nameof(HasBadges));
        this.RaisePropertyChanged(nameof(ShowFilter));
        this.RaisePropertyChanged(nameof(ReadableOnly));
        this.RaisePropertyChanged(nameof(IsFilterAll));
        this.RaisePropertyChanged(nameof(IsFilterReadable));
        this.RaisePropertyChanged(nameof(DirectoryMessage));
        this.RaisePropertyChanged(nameof(HasDirectoryMessage));
        this.RaisePropertyChanged(nameof(DirectoryMessageIsWarning));
        this.RaisePropertyChanged(nameof(VisibleApplications));
        this.RaisePropertyChanged(nameof(HasVisibleApplications));
        this.RaisePropertyChanged(nameof(ShowNoFilterMatches));
    }
}
