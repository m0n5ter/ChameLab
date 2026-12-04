using System;
using System.Threading.Tasks;

namespace ChameLab.Services;

/// <summary>Desktop heads own package installation; other platforms keep their existing update flow.</summary>
public static class DesktopInstallation
{
    public static Func<AppRelease, Task>? UpdateAsync { get; set; }
    public static Action? OpenSetup { get; set; }
    public static Action? Uninstall { get; set; }
    public static bool IsInstalled => UpdateAsync is not null;
}
