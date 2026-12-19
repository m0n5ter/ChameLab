using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

/// <summary>App-side settings: appearance, scan feedback, backup and about. Device settings live on the Chameleon page.</summary>
public sealed class SettingsViewModel : PageViewModelBase
{
    private readonly CardLibrary _cards;
    private readonly DictionaryLibrary _dictionaries;

    public SettingsViewModel(CardLibrary cards, DictionaryLibrary dictionaries, AppUpdateViewModel appUpdate)
        : base(() => Strings.Settings_Settings, "settings")
    {
        AppUpdate = appUpdate;
        _cards = cards;
        _dictionaries = dictionaries;

        ExportBackupCommand = ReactiveCommand.CreateFromTask(ExportBackupAsync);
        ExportDiagnosticLogCommand = ReactiveCommand.CreateFromTask(ExportDiagnosticLogAsync);
        ImportBackupCommand = ReactiveCommand.CreateFromTask(ImportBackupAsync);
        ConfirmBackupImportCommand = ReactiveCommand.CreateFromTask(ConfirmBackupImportAsync);
        CancelBackupImportCommand = ReactiveCommand.Create(CancelBackupImport);
        OpenLinkCommand = ReactiveCommand.CreateFromTask<string>(OpenLinkAsync);
        _theme = Themes.First(t => t.Variant == AppearanceService.LoadTheme());
        LocalizationService.LanguageChanged += OnLanguageChanged;
        Sync = new SyncViewModel(AppServices.Sync, ReportError, Notify);
        Sync.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SyncViewModel.IsDialogOpen))
                this.RaisePropertyChanged(nameof(IsDialogOpen));
        };
    }

    /// <summary>The Device sync card.</summary>
    public SyncViewModel Sync { get; }

    /// <summary>
    /// The lists are rebuilt in the new language and the choices move to their new entries. Nothing
    /// is raised: the views are rebuilt over this view model and read both afresh, while the old
    /// pickers must not react (they would write their stale selections back).
    /// </summary>
    private void OnLanguageChanged()
    {
        _language = Languages.First(l => l.Code == _language.Code);
        _theme = Themes.First(t => t.Variant == _theme.Variant);
    }

    public bool CanUseFiles => StorageService.IsAvailable;
    public bool CanSaveFiles => StorageService.CanSave;

    /// <summary>Read afresh when the views are rebuilt for a new language.</summary>
    public IReadOnlyList<ThemeOption> Themes =>
    [
        new(ThemeVariant.Default, Strings.Settings_ThemeSystem),
        new(ThemeVariant.Light, Strings.Settings_ThemeLight),
        new(ThemeVariant.Dark, Strings.Settings_ThemeDark),
    ];

    private ThemeOption _theme;

    /// <summary>App theme; applied and remembered as soon as it changes.</summary>
    public ThemeOption Theme
    {
        get => _theme;
        set
        {
            if (value is null || value.Variant == _theme.Variant) return;
            this.RaiseAndSetIfChanged(ref _theme, value);
            AppearanceService.ApplyTheme(value.Variant);
        }
    }

    private bool _highContrast = AppearanceService.LoadHighContrast();

    /// <summary>High contrast palette toggle; applied and remembered as soon as it changes.</summary>
    public bool HighContrast
    {
        get => _highContrast;
        set
        {
            if (value == _highContrast) return;
            _highContrast = value;
            this.RaisePropertyChanged();
            AppearanceService.ApplyHighContrast(value);
        }
    }

    public IReadOnlyList<AccentOption> Accents => AppearanceService.Accents;

    /// <summary>App accent color; applied and remembered as soon as it changes.</summary>
    public AccentOption Accent
    {
        get;
        set
        {
            if (value is null || value == field) return;
            this.RaiseAndSetIfChanged(ref field, value);
            AppearanceService.Apply(value.Name);
        }
    } = AppearanceService.Accents.First(a => a.Name == AppearanceService.LoadAccent());

    public IReadOnlyList<SlotStyleOption> SlotStyles =>
    [
        new(false, Strings.Settings_SlotStyleTwoColumns),
        new(true, Strings.Settings_SlotStyleList),
    ];

    public SlotStyleOption SlotStyle
    {
        get => SlotStyles.First(option => option.IsList == AppearanceService.LoadListSlotStyle());
        set
        {
            if (value is null || value.IsList == AppearanceService.LoadListSlotStyle()) return;
            AppearanceService.SaveListSlotStyle(value.IsList);
            this.RaisePropertyChanged();
        }
    }

    public IReadOnlyList<LanguageOption> Languages => LocalizationService.Languages;

    private LanguageOption _language = LocalizationService.Languages.First(l => l.Code == LocalizationService.LoadLanguage());

    /// <summary>
    /// UI language; remembered and applied as soon as it changes. Applied once the picker has
    /// finished its selection, since applying rebuilds the views, the picker included.
    /// </summary>
    public LanguageOption Language
    {
        get => _language;
        set
        {
            if (value is null || value.Code == _language.Code) return;
            this.RaiseAndSetIfChanged(ref _language, value);
            var code = value.Code;
            Dispatcher.UIThread.Post(() => LocalizationService.SaveLanguage(code));
        }
    }

    /// <summary>Beep when a card scan or dump finishes; remembered as soon as it changes.</summary>
    public bool ScanSound
    {
        get => ScanFeedback.SoundEnabled;
        set
        {
            if (value == ScanFeedback.SoundEnabled) return;
            ScanFeedback.SoundEnabled = value;
            this.RaisePropertyChanged();
        }
    }

    /// <summary>Vibrate when a card scan or dump finishes (phones only).</summary>
    public bool ScanVibration
    {
        get => ScanFeedback.VibrationEnabled;
        set
        {
            if (value == ScanFeedback.VibrationEnabled) return;
            ScanFeedback.VibrationEnabled = value;
            this.RaisePropertyChanged();
        }
    }

    public bool CanVibrate => ScanFeedback.CanVibrate;

    private BackupImportPlan? _pendingBackupPlan;
    private bool _isBackupImportDialogOpen;

    public bool IsBackupImportDialogOpen
    {
        get => _isBackupImportDialogOpen;
        private set
        {
            if (_isBackupImportDialogOpen == value) return;
            _isBackupImportDialogOpen = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(IsDialogOpen));
        }
    }

    public bool IsDialogOpen => Sync.IsDialogOpen || IsBackupImportDialogOpen;

    public ObservableCollection<BackupConflictItem> CardConflicts { get; } = [];
    public ObservableCollection<BackupConflictItem> DictionaryConflicts { get; } = [];
    public bool HasBothConflictKinds => CardConflicts.Count > 0 && DictionaryConflicts.Count > 0;

    private IEnumerable<BackupConflictItem> AllConflicts => CardConflicts.Concat(DictionaryConflicts);

    public bool AllSkip
    {
        get => AllConflicts.Any() && AllConflicts.All(c => c.Resolution == BackupConflictResolution.Skip);
        set { if (value) SetAllResolutions(BackupConflictResolution.Skip); }
    }

    public bool AllOverwrite
    {
        get => AllConflicts.Any() && AllConflicts.All(c => c.Resolution == BackupConflictResolution.Overwrite);
        set { if (value) SetAllResolutions(BackupConflictResolution.Overwrite); }
    }

    public bool AllKeepBoth
    {
        get => AllConflicts.Any() && AllConflicts.All(c => c.Resolution == BackupConflictResolution.KeepBoth);
        set { if (value) SetAllResolutions(BackupConflictResolution.KeepBoth); }
    }

    private void SetAllResolutions(BackupConflictResolution resolution)
    {
        foreach (var item in AllConflicts)
            item.SetResolutionSilent(resolution);
        RaiseAllResolutionProps();
    }

    private void RaiseAllResolutionProps()
    {
        this.RaisePropertyChanged(nameof(AllSkip));
        this.RaisePropertyChanged(nameof(AllOverwrite));
        this.RaisePropertyChanged(nameof(AllKeepBoth));
    }

    public ICommand ExportBackupCommand { get; }
    public ICommand ExportDiagnosticLogCommand { get; }
    public ICommand ImportBackupCommand { get; }
    public ICommand ConfirmBackupImportCommand { get; }
    public ICommand CancelBackupImportCommand { get; }

    private Task ExportBackupAsync() => RunAsync(async () =>
    {
        var data = await BackupService.ExportAsync(_cards, _dictionaries);
        var name = await StorageService.SaveAsync(Strings.Settings_ExportBackup, "chamelab-backup.json", data, "json");
        if (name is not null) Notify(string.Format(Strings.Settings_BackupSaved, name));
    });

    private Task ExportDiagnosticLogAsync() => RunAsync(async () =>
    {
        // The browser's localStorage and download picker run on the UI thread.
        var data = OperatingSystem.IsBrowser()
            ? DiagnosticLog.Export()
            : await Task.Run(DiagnosticLog.Export);
        var name = await StorageService.SaveAsync(Strings.Settings_ExportDiagnosticLog,
            $"chamelab-diagnostics-{DateTimeOffset.UtcNow:yyyy-MM-dd_HHmmss}.txt", data, "txt");
        if (name is not null) Notify(string.Format(Strings.Common_SavedFile, name));
    });

    private Task ImportBackupAsync() => RunAsync(async () =>
    {
        var picked = await StorageService.OpenAsync(Strings.Settings_ImportBackup, "json");
        if (picked is not { } file) return;
        var plan = await BackupService.PlanImportAsync(file.Data, _cards, _dictionaries);
        if (!plan.HasConflicts)
        {
            var (c, d) = await BackupService.ApplyImportAsync(plan, _cards, _dictionaries);
            Notify(string.Format(Strings.Settings_ImportedBackup, Loc.Plural(Strings.Plural_Cards, c), Loc.Plural(Strings.Plural_Dictionaries, d)));
            return;
        }

        _pendingBackupPlan = plan;
        CardConflicts.Clear();
        DictionaryConflicts.Clear();
        foreach (var card in plan.CardConflicts)
            CardConflicts.Add(new BackupConflictItem(card, RaiseAllResolutionProps));
        foreach (var dict in plan.DictionaryConflicts)
            DictionaryConflicts.Add(new BackupConflictItem(dict, RaiseAllResolutionProps));
        this.RaisePropertyChanged(nameof(HasBothConflictKinds));
        RaiseAllResolutionProps();
        IsBackupImportDialogOpen = true;
    });

    private Task ConfirmBackupImportAsync() => RunAsync(async () =>
    {
        if (_pendingBackupPlan is not { } plan) return;
        _pendingBackupPlan = null;
        CardConflicts.Clear();
        DictionaryConflicts.Clear();
        IsBackupImportDialogOpen = false;
        var (c, d) = await BackupService.ApplyImportAsync(plan, _cards, _dictionaries);
        Notify(string.Format(Strings.Settings_ImportedBackup, Loc.Plural(Strings.Plural_Cards, c), Loc.Plural(Strings.Plural_Dictionaries, d)));
    });

    private void CancelBackupImport()
    {
        _pendingBackupPlan = null;
        CardConflicts.Clear();
        DictionaryConflicts.Clear();
        IsBackupImportDialogOpen = false;
    }

    /// <summary>Application version, from the assembly's informational version.</summary>
    public string AppVersion => AppUpdateService.CurrentVersion;

    /// <summary>The app's own update check, shown in the About card.</summary>
    public AppUpdateViewModel AppUpdate { get; }

    public static string TrademarkNotice => Strings.Settings_TrademarkNotice;

    private static readonly SocialLink Discord = new("Discord", "https://discord.gg/UBSReGd4Gc", "discord", 1);

    private static readonly SocialLink[] RussianLinks =
    [
        new("Telegram", "https://t.me/chamelab", "telegram", 2),
        new("MAX", "https://max.ru/channel_ChameLab", "max", 0),
    ];

    public const string WebsiteUrl = "https://m0n5ter.github.io/ChameLab/";

    // Boosty takes Russian cards, Patreon the rest of the world
    private static readonly SocialLink Boosty = new("Boosty", "https://boosty.to/chamelab", "heart", 5, Accent: true);
    private static readonly SocialLink Patreon = new("Patreon", "https://www.patreon.com/ChameLab", "heart", 5, Accent: true);

    /// <summary>
    /// Store copies leave the support link out: Google Play and the App Store want payments to the
    /// developer from inside the app to go through their own billing.
    /// </summary>
    private static bool ShowsSupportLink => !AppUpdateService.UpdatedByStore && !OperatingSystem.IsIOS();

    /// <summary>
    /// Links for the About card: the website first, then the support page (Boosty in the Russian UI,
    /// Patreon in the others), then the Russian-speaking channels in the Russian UI and Discord in
    /// every other language. Read afresh when the views are rebuilt for a
    /// new language (the website's name is localized).
    /// </summary>
    public IReadOnlyList<SocialLink> SocialLinks =>
    [
        new(Strings.Settings_Website, WebsiteUrl, "web", 4),
        .. SupportLink is { } support ? [support] : Array.Empty<SocialLink>(),
        .. Russian ? RussianLinks : [Discord],
    ];

    private static bool Russian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";

    /// <summary>
    /// The support page for this language (Boosty in Russian, Patreon in the others), or null in
    /// store copies. Shown in the About card and at the foot of the navigation pane.
    /// </summary>
    public SocialLink? SupportLink => ShowsSupportLink ? (Russian ? Boosty : Patreon) : null;

    /// <summary>The navigation pane's support button: "Support us on Patreon".</summary>
    public string? SupportLabel => SupportLink is { } link ? string.Format(Strings.Main_SupportUs, link.Name) : null;

    /// <summary>Opens a community link in the browser.</summary>
    public ICommand OpenLinkCommand { get; }

    private async Task OpenLinkAsync(string url)
    {
        try
        {
            if (StorageService.TopLevelAccessor?.Invoke()?.Launcher is { } launcher)
                await launcher.LaunchUriAsync(new Uri(url));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Opening external link failed", ex);
            ReportError(ex.Message);
        }
    }
}

/// <summary>
/// A theme choice as the Settings picker lists it. Equal by variant alone, so the choice
/// still matches its entry once the list is rebuilt in another language.
/// </summary>
public sealed record ThemeOption(ThemeVariant Variant, string Name)
{
    public bool Equals(ThemeOption? other) => other is not null && other.Variant == Variant;

    public override int GetHashCode() => Variant.GetHashCode();
}

public sealed record SlotStyleOption(bool IsList, string Name)
{
    public bool Equals(SlotStyleOption? other) => other is not null && other.IsList == IsList;

    public override int GetHashCode() => IsList.GetHashCode();
}

/// <summary>
/// A link shown in the About card, with its <c>Icon.*</c> mark. Short of room, lower
/// <paramref name="Priority"/> drops its label first (see <see cref="Controls.ActionRow"/>).
/// <paramref name="Accent"/> draws the icon in the accent color.
/// </summary>
public sealed record SocialLink(string Name, string Url, string IconKey, int Priority, bool Accent = false);

public sealed class BackupConflictItem : ReactiveObject
{
    private readonly BackupCardConflict? _cardConflict;
    private readonly BackupDictionaryConflict? _dictConflict;
    private readonly Action _onChanged;
    private BackupConflictResolution _resolution;

    public BackupConflictItem(BackupCardConflict conflict, Action onChanged)
    {
        _cardConflict = conflict;
        _onChanged = onChanged;
        _resolution = conflict.Resolution;
        IconKey = "card";
        KindLabel = Strings.Backup_CardLabel;
        DisplayPath = FormatPath(conflict.Imported.Folder, conflict.Imported.Name, conflict.Existing.Folder, conflict.Existing.Name, conflict.Imported.UidHex);
        LineA = $"A: {FormatCard(conflict.Existing)}";
        LineB = $"B: {FormatCard(conflict.Imported)}";
    }

    public BackupConflictItem(BackupDictionaryConflict conflict, Action onChanged)
    {
        _dictConflict = conflict;
        _onChanged = onChanged;
        _resolution = conflict.Resolution;
        IconKey = "key";
        KindLabel = Strings.Backup_DictionaryLabel;
        DisplayPath = FormatPath(conflict.Imported.Folder, conflict.Imported.Name, conflict.Existing.Folder, conflict.Existing.Name, Strings.Common_NoName);
        LineA = $"A: {FormatDict(conflict.Existing)}";
        LineB = $"B: {FormatDict(conflict.Imported)}";
    }

    public string GroupId { get; } = Guid.NewGuid().ToString("N");
    public string IconKey { get; }
    public string KindLabel { get; }
    public string DisplayPath { get; }
    public string LineA { get; }
    public string LineB { get; }

    public BackupConflictResolution Resolution => _resolution;

    public bool IsSkip
    {
        get => _resolution == BackupConflictResolution.Skip;
        set { if (value) SetResolution(BackupConflictResolution.Skip); }
    }

    public bool IsOverwrite
    {
        get => _resolution == BackupConflictResolution.Overwrite;
        set { if (value) SetResolution(BackupConflictResolution.Overwrite); }
    }

    public bool IsKeepBoth
    {
        get => _resolution == BackupConflictResolution.KeepBoth;
        set { if (value) SetResolution(BackupConflictResolution.KeepBoth); }
    }

    public bool IsLineAHighlighted => _resolution is BackupConflictResolution.Skip or BackupConflictResolution.KeepBoth;
    public bool IsLineBHighlighted => _resolution is BackupConflictResolution.Overwrite or BackupConflictResolution.KeepBoth;

    public void SetResolutionSilent(BackupConflictResolution value)
    {
        if (_resolution == value) return;
        _resolution = value;
        if (_cardConflict is not null) _cardConflict.Resolution = value;
        if (_dictConflict is not null) _dictConflict.Resolution = value;
        this.RaisePropertyChanged(nameof(IsSkip));
        this.RaisePropertyChanged(nameof(IsOverwrite));
        this.RaisePropertyChanged(nameof(IsKeepBoth));
        this.RaisePropertyChanged(nameof(IsLineAHighlighted));
        this.RaisePropertyChanged(nameof(IsLineBHighlighted));
    }

    private void SetResolution(BackupConflictResolution value)
    {
        SetResolutionSilent(value);
        _onChanged();
    }

    private static string FormatPath(string folder, string name, string fallbackFolder, string fallbackName, string fallback)
    {
        var n = string.IsNullOrWhiteSpace(name) ? fallbackName : name;
        if (string.IsNullOrWhiteSpace(n)) n = fallback;
        var f = string.IsNullOrWhiteSpace(folder) ? fallbackFolder : folder;
        return string.IsNullOrWhiteSpace(f) ? n : $"{f}/{n}";
    }

    private static string FormatCard(CardSave c) => $"{c.Tag.ShortName()} ({c.UidHex})";

    private static string FormatDict(KeyDictionary d)
    {
        var name = string.IsNullOrWhiteSpace(d.Name) ? Strings.Common_NoName : d.Name;
        return $"{name} ({Loc.Plural(Strings.Plural_Keys, d.Count)})";
    }
}
