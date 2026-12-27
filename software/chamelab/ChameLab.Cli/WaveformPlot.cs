using System.Diagnostics;

namespace ChameLab.Cli;

internal static class WaveformPlot
{
    public static Task ShowImageAsync(byte[] image, CancellationToken ct) => OpenWindowAsync(["--show-image"], image, ct);

    public static async Task ShowAsync(byte[] samples, int offset, CancellationToken ct)
    {
        var file = Path.Combine(Path.GetTempPath(), "chamelab-lf-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await File.WriteAllBytesAsync(file, samples, ct);
            await OpenWindowAsync(["--plot-capture", file, offset.ToString(System.Globalization.CultureInfo.InvariantCulture)], null, ct);
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    private static async Task OpenWindowAsync(string[] args, byte[]? image, CancellationToken ct)
    {
        var host = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate CLI host.");
        var start = new ProcessStartInfo(host) { UseShellExecute = false, RedirectStandardInput = image != null };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "chamelab.dll"));
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not open viewer window.");
        try
        {
            if (image != null)
            {
                await process.StandardInput.BaseStream.WriteAsync(image, ct);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0) throw new IOException("Viewer exited with code " + process.ExitCode);
    }
}
