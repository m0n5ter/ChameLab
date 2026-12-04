using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using ChameLab.Controls;
using ChameLab.Localization;
using ChameLab.Services;
using ChameLab.ViewModels;

namespace ChameLab.Desktop;

/// <summary>A fixed window: only the page content changes during the setup session.</summary>
internal sealed class SetupWindow : Window
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly StackPanel _page = new() { Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _heading = new() { FontSize = 26, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100, Width = 420, Height = 8, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly WrapPanel _footer = new() { ItemSpacing = 12, LineSpacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private bool _installing;
    private bool _busy;
    private bool _portable;
    private TextBox? _installationFolder;
    private ToggleSwitch? _desktopShortcut;
    private TextBlock? _folderError;
    private double _navigationButtonWidth;

    internal SetupWindow()
    {
        Title = "ChameLab";
        Width = 640;
        Height = 460;
        CanResize = false;
        SizeToContent = SizeToContent.Manual;
        Styles.Add(new SetupStyles());
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        using (var icon = AssetLoader.Open(new Uri("avares://ChameLab/Assets/chameleon.ico"))) Icon = new WindowIcon(icon);
        var logo = new ChameleonLogo
        {
            Height = 96, Width = 114, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Fill = Brush.Parse("#BBA678"),
            Cursor = new Cursor(StandardCursorType.Hand), Focusable = true,
        };
        AutomationProperties.SetName(logo, "ChameLab");
        logo.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { logo.Play(); e.Handled = true; } };
        var header = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 12) };
        header.Children.Add(_heading);
        header.Children.Add(new TextBlock
        {
            Text = string.Format(Strings.Setup_Versions, DesktopSetup.Request.Version ?? DesktopSetup.ApplicationVersion, DesktopSetup.FirmwareVersion),
            FontSize = 13, Opacity = 0.7, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
        });
        var body = new Grid { RowDefinitions = new RowDefinitions("96,Auto,*,48"), Margin = new Thickness(32, 24, 32, 40) };
        body.Children.Add(logo);
        Grid.SetRow(header, 1); body.Children.Add(header);
        var page = new ScrollViewer { Content = _page, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(page, 2); body.Children.Add(page);
        Grid.SetRow(_footer, 3); body.Children.Add(_footer);
        var surface = new Grid { ClipToBounds = true };
        surface.Children.Add(new SetupBackground());
        surface.Children.Add(body);
        Content = surface;
        Closing += (_, e) => { if (_installing) e.Cancel = true; else _cancel.Cancel(); };
        Opened += async (_, _) =>
        {
            try
            {
                if (DesktopSetup.Request.Ready is { } ready) File.WriteAllText(ready + ".started", "started");
                if (DesktopSetup.Request.Uninstall) ShowUninstall();
                else if (DesktopSetup.Request.Complete) ShowReady(portable: DesktopSetup.Request.Portable);
                else if (DesktopSetup.Request.InstallingPreview) ShowInstalling(canCancel: false);
                else if (DesktopSetup.Request.Apply) await ExecuteAsync();
                else if (DesktopSetup.HasPackages && DesktopSetup.ExistingInstallation && !DesktopSetup.Request.Preview)
                {
                    if (DesktopSetup.InstalledVersion() is { } installed && AppUpdateService.CompareVersions(AppUpdateService.CurrentVersion, installed) is <= 0)
                    { DesktopSetup.OpenInstalled(); Close(); }
                    else await ExecuteAsync();
                }
                else ShowWelcome();
            }
            catch (Exception ex) { ShowError(ex); }
        };
    }

    private void ShowUninstall()
    {
        _heading.Text = Strings.Setup_UninstallTitle;
        _message.Text = Strings.Setup_UninstallChoose;
        _page.Children.Clear();
        _page.Children.Add(_message);
        var removeData = new CheckBox
        {
            Content = new TextBlock { Text = Strings.Setup_RemoveData, TextWrapping = TextWrapping.Wrap, MaxWidth = 430 },
            IsChecked = DesktopUninstall.RemoveData, HorizontalAlignment = HorizontalAlignment.Center,
        };
        var warning = new TextBlock
        {
            Text = Strings.Setup_RemoveDataWarning, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            FontSize = 13, IsVisible = removeData.IsChecked == true,
        };
        removeData.IsCheckedChanged += (_, _) => warning.IsVisible = removeData.IsChecked == true;
        _page.Children.Add(removeData);
        _page.Children.Add(warning);
        _footer.Children.Clear();
        AddAction(Strings.Setup_Uninstall, "delete", () => ExecuteUninstallAsync(removeData.IsChecked == true), primary: true);
        AddAction(Strings.Common_Cancel, "close", () => { Close(); return Task.CompletedTask; });
    }

    private async Task ExecuteUninstallAsync(bool removeData)
    {
        if (_busy) return;
        _busy = true;
        _installing = true;
        _heading.Text = Strings.Setup_Uninstalling;
        _message.Text = Strings.Setup_Waiting;
        _progress.IsIndeterminate = true;
        _page.Children.Clear();
        _page.Children.Add(_progress);
        _page.Children.Add(_message);
        _footer.Children.Clear();
        try
        {
            if (DesktopSetup.Request.Preview) await Task.Delay(1400, _cancel.Token);
            else await DesktopUninstall.ExecuteAsync(removeData, _cancel.Token);
            _heading.Text = Strings.Setup_Uninstalled;
            _message.Text = removeData ? Strings.Setup_DataRemoved : Strings.Setup_DataKept;
            _page.Children.Clear();
            _page.Children.Add(_message);
            AddAction(Strings.Common_Close, "close", () => { Close(); return Task.CompletedTask; });
        }
        catch (Exception ex)
        {
            ShowError(ex);
            AddAction(Strings.Setup_Retry, "delete", () => ExecuteUninstallAsync(removeData));
        }
        finally { _installing = false; _busy = false; }
    }

    private void ShowWelcome()
    {
        _heading.Text = Strings.Setup_Title;
        _message.Text = Strings.Setup_Choose;
        _page.Children.Clear();
        _page.Children.Add(new TextBlock
        {
            Text = Strings.Setup_Description, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, MaxWidth = 460,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        _page.Children.Add(_message);
        _footer.Children.Clear();
        AddAction(Strings.Setup_Install, "download", () =>
        {
            if (!DesktopSetup.CanConfigureInstallation) return ExecuteAsync();
            ShowInstallationOptions();
            return Task.CompletedTask;
        }, primary: true);
        if (DesktopSetup.Request.Preview || !DesktopSetup.ExistingInstallation)
            AddAction(Strings.Setup_Run, "play", JustRunAsync);
        AddAction(Strings.Common_Cancel, "close", () => { Close(); return Task.CompletedTask; });
        MatchNavigationButtons();
    }

    private void ShowInstallationOptions()
    {
        var folder = _installationFolder?.Text ?? Path.GetDirectoryName(DesktopSetup.TargetExecutable)!;
        var shortcut = _desktopShortcut?.IsChecked ?? true;
        _heading.Text = Strings.Setup_OptionsTitle;
        _page.Children.Clear();
        var options = new StackPanel { Spacing = 10, MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Stretch };
        options.Children.Add(new TextBlock { Text = Strings.Setup_InstallationFolder, FontSize = 13, Opacity = 0.8 });
        var location = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _installationFolder = new TextBox
        {
            Text = folder, Height = 40, CornerRadius = new CornerRadius(8),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(_installationFolder, Strings.Setup_InstallationFolder);
        location.Children.Add(_installationFolder);
        var browse = new Button { Content = new PathIcon { Data = (Geometry)this.FindResource("Icon.folder")! }, Margin = new Thickness(8, 0, 0, 0) };
        browse.Classes.Add("icon");
        AutomationProperties.SetName(browse, Strings.Setup_BrowseFolder);
        ToolTip.SetTip(browse, Strings.Setup_BrowseFolder);
        browse.Click += async (_, _) => await BrowseInstallationFolderAsync();
        Grid.SetColumn(browse, 1);
        location.Children.Add(browse);
        options.Children.Add(location);
        var shortcutRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var shortcutLabel = new TextBlock
        {
            Text = Strings.Setup_DesktopShortcut, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
        };
        Grid.SetColumn(shortcutLabel, 1);
        shortcutRow.Children.Add(shortcutLabel);
        _desktopShortcut = new ToggleSwitch
        {
            OnContent = "", OffContent = "", IsChecked = shortcut, Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetName(_desktopShortcut, Strings.Setup_DesktopShortcut);
        shortcutRow.Children.Add(_desktopShortcut);
        options.Children.Add(shortcutRow);
        _folderError = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, IsVisible = false };
        options.Children.Add(_folderError);
        _page.Children.Add(options);
        _footer.Children.Clear();
        AddAction(Strings.Setup_Install, "download", async () =>
        {
            try { DesktopSetup.SetInstallationOptions(_installationFolder.Text ?? "", _desktopShortcut.IsChecked == true); }
            catch (ArgumentException) { ShowFolderError(); return; }
            await ExecuteAsync();
        }, primary: true);
        AddAction(Strings.Setup_Back, "back", () => { ShowWelcome(); return Task.CompletedTask; });
        AddAction(Strings.Common_Cancel, "close", () => { Close(); return Task.CompletedTask; });
        MatchNavigationButtons();
    }

    private void MatchNavigationButtons()
    {
        if (_navigationButtonWidth == 0)
        {
            // Both pages use the same slots, sized for the widest localized navigation label.
            _navigationButtonWidth = 112;
            foreach (var label in new[] { Strings.Setup_Install, Strings.Setup_Run, Strings.Setup_Back, Strings.Common_Cancel })
            {
                var text = new TextBlock { Text = label, FontFamily = FontFamily, FontSize = FontSize, FontWeight = FontWeight.SemiBold };
                text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                _navigationButtonWidth = Math.Max(_navigationButtonWidth, Math.Ceiling(text.DesiredSize.Width) + 54);
            }
        }
        foreach (var button in _footer.Children.OfType<Button>())
        {
            button.Width = _navigationButtonWidth;
            button.Height = 40;
        }
    }

    private async Task BrowseInstallationFolderAsync()
    {
        try
        {
            var path = _installationFolder?.Text;
            var start = Directory.Exists(path) ? path! : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Strings.Setup_BrowseFolder, AllowMultiple = false,
                SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(start),
            });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } selected && _installationFolder is { } field)
            {
                field.Text = selected;
                if (_folderError is { } error) error.IsVisible = false;
            }
        }
        catch (Exception) { ShowFolderError(); }
    }

    private void ShowFolderError()
    {
        if (_folderError is not { } error) return;
        error.Text = Strings.Setup_InvalidFolder;
        error.IsVisible = true;
        _installationFolder?.Focus();
    }

    private Task JustRunAsync()
    {
        if (!DesktopSetup.Request.Preview && DesktopSetup.PortableReadySeen)
        { DesktopSetup.RunPortable(); Close(); }
        else ShowReady(portable: true);
        return Task.CompletedTask;
    }

    private void ShowInstalling(bool canCancel = true)
    {
        _portable = false;
        _heading.Text = Strings.Setup_Installing;
        _message.Text = Strings.Setup_Starting;
        _progress.Value = 0;
        _progress.IsIndeterminate = true;
        _page.Children.Clear();
        _page.Children.Add(_progress);
        _page.Children.Add(_message);
        _footer.Children.Clear();
        AddAction(canCancel ? Strings.Common_Cancel : Strings.Common_Close, "close", () =>
        { if (canCancel) _cancel.Cancel(); else Close(); return Task.CompletedTask; });
    }

    private async Task ExecuteAsync()
    {
        if (_busy) return;
        _busy = true;
        ShowInstalling();
        try
        {
            if (DesktopSetup.Request.Preview)
            {
                _progress.IsIndeterminate = false;
                for (var step = 1; step <= 10; step++)
                { await Task.Delay(140, _cancel.Token); _progress.Value = step * 10; }
                ShowReady(portable: false);
                return;
            }
            var directory = DesktopSetup.WorkDirectory();
            string package;
            if (DesktopSetup.Request.Download is { } update)
            {
                package = await DownloadAsync(update, directory);
                package = await DesktopSetup.UnwrapDownloadAsync(package, Path.Combine(directory, "native"), _cancel.Token);
            }
            else if (DesktopSetup.Request.Package is { } supplied) package = supplied;
            else if (DesktopSetup.HasPackages) package = await DesktopSetup.ExtractPackageAsync(directory, _cancel.Token);
            else
            {
                var release = await AppUpdateService.GetLatestAsync(AppUpdateService.Channel, _cancel.Token);
                package = await DownloadAsync(DesktopSetup.SelectAsset(release), directory);
                package = await DesktopSetup.UnwrapDownloadAsync(package, Path.Combine(directory, "native"), _cancel.Token);
            }
            if (DesktopSetup.Request.Apply)
            {
                _message.Text = Strings.Setup_Waiting;
                if (DesktopSetup.Request.Ready is { } ready) File.WriteAllText(ready, "ready");
                await DesktopSetup.WaitForParentAsync(_cancel.Token);
            }
            else await SingleInstance.RequestExitAsync(_cancel.Token);
            _cancel.Token.ThrowIfCancellationRequested();
            _installing = true;
            _message.Text = Strings.Setup_Installing;
            _progress.IsIndeterminate = true;
            _footer.Children.Clear();
            await DesktopSetup.InstallAsync(package, _cancel.Token);
            ShowReady(portable: false);
        }
        catch (OperationCanceledException) { Close(); }
        catch (Exception ex) { ShowError(ex); }
        finally { _busy = false; _installing = false; }
    }

    private async Task<string> DownloadAsync(AppInstallerAsset asset, string directory)
    {
        _message.Text = Strings.Setup_Downloading;
        _progress.IsIndeterminate = false;
        return await AppInstallerDownload.DownloadAsync(asset, directory,
            new Progress<double>(fraction => _progress.Value = fraction * 100), _cancel.Token);
    }

    private void ShowReady(bool portable)
    {
        _portable = portable;
        if (portable) DesktopSetup.RememberPortableReady();
        else DesktopSetup.Complete();
        _heading.Text = Strings.Setup_Complete;
        _message.Text = Strings.Setup_Thanks;
        _page.Children.Clear();
        _page.Children.Add(_message);
        var community = new WrapPanel { ItemSpacing = 12, LineSpacing = 10, HorizontalAlignment = HorizontalAlignment.Center };
        AddLink(community, Strings.Settings_Website, "web", SettingsViewModel.WebsiteUrl);
        AddLink(community, "Discord", "discord", "https://discord.gg/UBSReGd4Gc");
        if (CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru")
        {
            AddLink(community, "Telegram", "telegram", "https://t.me/chamelab");
            AddLink(community, "MAX", "max", "https://max.ru/channel_ChameLab");
        }
        AddLink(community, "Google Play", "googleplay", "https://play.google.com/store/apps/details?id=io.github.m0n5ter.chamelab");
        _page.Children.Add(community);
        var support = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        support.Children.Add(new PathIcon
        {
            Data = (Geometry)this.FindResource("Icon.heart")!, Width = 16, Height = 16,
            Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center,
        });
        foreach (var part in Regex.Split(Strings.Setup_Support, "(\\{[01]\\})"))
        {
            if (part is "{0}" or "{1}")
            {
                var link = new HyperlinkButton
                {
                    Content = SupportText(part == "{0}" ? "Boosty" : "Patreon"),
                    NavigateUri = new Uri(part == "{0}" ? "https://boosty.to/chamelab" : "https://www.patreon.com/ChameLab"),
                    FontSize = 15, Padding = new Thickness(1, 0, 2, 0), BorderThickness = new Thickness(0), MinHeight = 0, Height = 22,
                    VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                };
                support.Children.Add(link);
            }
            else support.Children.Add(SupportText(part));
        }
        _page.Children.Add(support);
        _footer.Children.Clear();
        AddAction(Strings.Setup_Open, "play", () =>
        {
            if (!DesktopSetup.Request.Preview)
            { if (_portable) DesktopSetup.RunPortable(); else DesktopSetup.OpenInstalled(); }
            Close();
            return Task.CompletedTask;
        }, primary: true);
        AddAction(Strings.Common_Close, "close", () => { Close(); return Task.CompletedTask; });
    }

    private static TextBlock SupportText(string text) => new()
    {
        Text = text, FontSize = 15, LineHeight = 22, Height = 22,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private void ShowError(Exception error)
    {
        _message.Text = string.Format(DesktopSetup.Request.Uninstall ? Strings.Setup_UninstallFailed : Strings.Setup_Failed, error.Message);
        _page.Children.Clear();
        _page.Children.Add(_message);
        _footer.Children.Clear();
        AddAction(Strings.Common_Close, "close", () => { Close(); return Task.CompletedTask; });
    }

    private Control IconLabel(string text, string icon, double maxWidth = 200)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new PathIcon { Data = (Geometry)this.FindResource("Icon." + icon)!, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = maxWidth, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center });
        return content;
    }

    private void AddAction(string label, string icon, Func<Task> action, bool primary = false)
    {
        var button = new Button { Content = IconLabel(label, icon), HorizontalContentAlignment = HorizontalAlignment.Center };
        AutomationProperties.SetName(button, label);
        if (primary) button.Classes.Add("accent");
        button.Click += async (_, _) =>
        { try { await action(); } catch (Exception ex) { ShowError(ex); } };
        _footer.Children.Add(button);
    }

    private void AddLink(WrapPanel panel, string label, string icon, string url)
    {
        var button = new Button { Content = IconLabel(label, icon, 150), MinWidth = 96, HorizontalContentAlignment = HorizontalAlignment.Center };
        AutomationProperties.SetName(button, label);
        button.Click += async (_, _) =>
        { try { await Launcher.LaunchUriAsync(new Uri(url)); } catch (Exception ex) { ShowError(ex); } };
        panel.Children.Add(button);
    }
}
