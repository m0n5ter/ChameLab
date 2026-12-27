using ChameLab.Transport;
using ChameLab.Transport.Serial;

namespace ChameLab.Cli;

/// <summary>The terminal: opens serial ports too, and shows waveforms in a window of their own.</summary>
internal sealed class TerminalCliHost : StandaloneCliHost
{
    public override bool CanFinishPluginProgress => !Console.IsInputRedirected;
    public override bool TryFinishPluginProgress() => !Console.IsInputRedirected && Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Enter;
    protected override ITransportScanner SerialScanner { get; } = new SerialScanner();

    public override Task ShowWaveformAsync(byte[] samples, int offset, CancellationToken ct) => WaveformPlot.ShowAsync(samples, offset, ct);
    public override Task ShowImageAsync(byte[] image, CancellationToken ct) => WaveformPlot.ShowImageAsync(image, ct);
}
