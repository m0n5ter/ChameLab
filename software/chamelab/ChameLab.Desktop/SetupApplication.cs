using ActiproSoftware.UI.Avalonia.Themes;
using ActiproSoftware.UI.Avalonia.Themes.Generation;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using ChameLab.Services;

namespace ChameLab.Desktop;

/// <summary>The install/update UI shares the application's actual theme engine and preferences.</summary>
internal sealed class SetupApplication : Application
{
    public override void Initialize()
    {
        DesktopSetup.InitializeLanguage();
        Styles.Add(new ModernTheme { Definition = new ThemeDefinition { AccentColorRampName = AppearanceService.DefaultAccent } });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        AppearanceService.ApplySaved();
        if (AppSettings.GetString("theme") is null)
            AppearanceService.ApplyTheme(DesktopSetup.ExistingInstallation && AppServices.Store.Read("settings") is not null
                ? AppearanceService.DefaultTheme : ThemeVariant.Default, persist: false);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new SetupWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
