using System.Diagnostics;
using ChameLab.Plugins;

namespace ChameLab.Cli;

/// <summary>Terminal rendering of the same requests used by the native plugin dialogs.</summary>
internal sealed class CliPluginDialogs(CliHost host, TextWriter output) : IPluginDialogs
{
    public async Task<PluginDumpFile?> OpenDumpAsync(string title, CancellationToken ct)
    {
        var path = await PromptForPathAsync(title.Length > 0 ? title : "Open card dump", ct);
        if (path is null) return null;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        var length = stream.Length;
        if (length > PluginDumpFile.MaxBytes) throw new IOException("Dump files are limited to 256 KiB.");
        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, ct);
        return new(Path.GetFileName(path), bytes);
    }

    public async Task<string?> SaveReportAsync(string title, string name, string extension, byte[] report, CancellationToken ct)
    {
        var path = await PromptForPathAsync(title.Length > 0 ? title : "Save report", ct, name);
        if (path is null) return null;
        if (!Path.HasExtension(path)) path += "." + extension;
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        await stream.WriteAsync(report);
        return Path.GetFileName(path);
    }

    private async Task<string?> PromptForPathAsync(string title, CancellationToken ct, string? suggestedName = null)
    {
        output.WriteLine(title);
        output.Write(suggestedName is null
            ? "File path or Enter to cancel: "
            : $"New file path (suggested: {suggestedName}) or Enter to cancel: ");
        output.Flush();
        var answer = (await host.ReadLineAsync(ct))?.Trim();
        ct.ThrowIfCancellationRequested();
        return string.IsNullOrEmpty(answer) ? null : host.ResolvePath(answer);
    }

    public async Task<PluginDialogResult> ShowAsync(PluginDialogRequest request, CancellationToken ct)
    {
        output.WriteLine($"[{request.PluginName}] {request.Title}");
        output.WriteLine(request.Message);
        if (request.Image is { } image)
        {
            await host.ShowImageAsync(image, ct);
            return new(true);
        }
        if (request is { Kind: PluginDialogKind.Dictionary, AllowMultiple: true })
        {
            for (var i = 0; i < request.Options.Count; i++)
                output.WriteLine($"  {i + 1}: {request.Options[i].Label} ({request.Options[i].Description})");
            if (request.Options.Count == 0) { output.WriteLine("No dictionaries available."); return new(false); }
            var defaultIndex = request.Options.ToList().FindIndex(o => o.Value == request.DefaultValue) + 1;
            var prompt = defaultIndex > 0 ? $" [{defaultIndex}]" : "";
            output.Write($"Choose one or more numbers separated by commas{prompt}, or 'cancel': ");
            var answer = await host.ReadLineAsync(ct);
            if (answer is null || answer.Trim().Equals("cancel", StringComparison.OrdinalIgnoreCase)) return new(false);
            var selected = new HashSet<int>();
            if (string.IsNullOrWhiteSpace(answer) && defaultIndex > 0) selected.Add(defaultIndex);
            else
            {
                foreach (var part in answer.Split(','))
                {
                    if (!int.TryParse(part, out var index) || index < 1 || index > request.Options.Count)
                        throw new ArgumentException("Unknown dictionary choice: " + part);
                    selected.Add(index);
                }
            }
            return new(true) { Values = selected.Order().Select(i => request.Options[i - 1].Value).ToArray() };
        }
        if (request.Kind is PluginDialogKind.CardFolder or PluginDialogKind.DictionaryFolder)
        {
            for (var i = 0; i < request.Options.Count; i++)
                output.WriteLine($"  {i + 1}: {request.Options[i].Label}");
            var defaultIndex = request.Options.ToList().FindIndex(o => o.Value == request.DefaultValue) + 1;
            output.Write($"Choose a number [{defaultIndex}], or 'cancel': ");
            var answer = await host.ReadLineAsync(ct);
            if (answer is null || answer.Equals("cancel", StringComparison.OrdinalIgnoreCase)) return new(false);
            var selected = answer.Length == 0 ? defaultIndex
                : int.TryParse(answer, out var index) ? index : 0;
            if (selected < 1 || selected > request.Options.Count) throw new ArgumentException("Unknown folder choice: " + answer);
            return new(true, request.Options[selected - 1].Value);
        }
        if (request.Kind is PluginDialogKind.Choice or PluginDialogKind.Slot or PluginDialogKind.Card or PluginDialogKind.Dictionary)
        {
            foreach (var option in request.Options) output.WriteLine($"  {option.Value}: {option.Label} {option.Description}");
            output.Write($"Choose a value{(request.DefaultValue.Length > 0 ? $" [{request.DefaultValue}]" : "")}, or 'cancel': ");
            var selected = await host.ReadLineAsync(ct);
            if (selected is null || selected.Equals("cancel", StringComparison.OrdinalIgnoreCase)) return new(false);
            if (selected.Length == 0) selected = request.DefaultValue;
            if (!request.Options.Any(o => o.Value == selected)) throw new ArgumentException("Unknown dialog choice: " + selected);
            return new(true, selected);
        }
        if (request.Kind == PluginDialogKind.Confirm)
        {
            output.Write("Confirm [y/N]: ");
            var answer = await host.ReadLineAsync(ct);
            return new(answer is not null && (answer.Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Equals("yes", StringComparison.OrdinalIgnoreCase)));
        }
        if (request.Kind == PluginDialogKind.Input)
        {
            output.Write($"Value [{request.DefaultValue}], or 'cancel': ");
            var answer = await host.ReadLineAsync(ct);
            return answer is null || answer.Equals("cancel", StringComparison.OrdinalIgnoreCase)
                ? new(false) : new(true, answer.Length > 0 ? answer : request.DefaultValue);
        }
        output.Write("Press Enter to continue: ");
        await host.ReadLineAsync(ct);
        return new(true);
    }

    public Task<IPluginProgressDialog> OpenProgressAsync(PluginProgressRequest request, Action cancel, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        output.WriteLine($"[{request.PluginName}] {request.Title}");
        output.WriteLine(request.Message);
        if (host.CanFinishPluginProgress)
        {
            if (request.NonceCollection) output.WriteLine("Press Enter to finish collection once a recoverable pair is available. Ctrl+C cancels the operation.");
            if (request.CombinationTrial) output.WriteLine("Press Enter to mark the displayed combination as successful. Ctrl+C cancels the operation.");
        }
        return Task.FromResult<IPluginProgressDialog>(new Progress(host, output, request.NonceCollection, request.CombinationTrial));
    }

    private sealed class Progress(CliHost host, TextWriter output, bool nonceCollection, bool combinationTrial) : IPluginProgressDialog
    {
        private long _lastReport;
        private PluginProgressState _state = new();
        public int? FinishedTrialIndex { get; private set; }
        public bool FinishRequested
        {
            get
            {
                if (!field && (nonceCollection || combinationTrial) && _state.CanFinish && host.TryFinishPluginProgress())
                {
                    FinishedTrialIndex = combinationTrial ? _state.TrialIndex : null;
                    field = true;
                }
                return field;
            }
        }
        public void Report(PluginProgressState state)
        {
            var changed = state.Nonces != _state.Nonces || state.Message != _state.Message || state.TrialIndex != _state.TrialIndex || state.FieldActive != _state.FieldActive;
            _state = state;
            if (!changed && _lastReport != 0 && Stopwatch.GetElapsedTime(_lastReport) < TimeSpan.FromSeconds(1)) return;
            _lastReport = Stopwatch.GetTimestamp();
            if (nonceCollection) output.WriteLine($"{state.Nonces} authentications, {state.ReadyGroups} recoverable groups; {state.SecondsRemaining}s remaining.");
            else if (combinationTrial) output.WriteLine($"Combination {state.TrialIndex}/{state.TrialCount}, field {(state.FieldActive ? "active" : "clear")}: {state.Message}");
            else if (state.Message.Length > 0) output.WriteLine(state.Message);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
