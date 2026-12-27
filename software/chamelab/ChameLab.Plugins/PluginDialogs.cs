using ChameLab.Services;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Plugins;

public enum PluginDialogKind { Message, Confirm, Input, Choice, Slot, Card, Dictionary, CardFolder, DictionaryFolder }
public sealed record PluginDialogOption(string Value, string Label, string Description = "");
public sealed record PluginDialogRequest(PluginDialogKind Kind, string PluginName, string Title, string Message)
{
    public byte[]? Image { get; init; }
    public IReadOnlyList<PluginDialogOption> Options { get; init; } = [];
    public string DefaultValue { get; init; } = "";
    public string? AcceptLabel { get; init; }
    public bool IsDestructive { get; init; }
    public bool AllowMultiple { get; init; }
    public string Presentation { get; init; } = "dropdown";
    public TagSenseType Sense { get; init; } = TagSenseType.Hf;
    public IReadOnlyList<SlotInfo> Slots { get; init; } = [];
    public IReadOnlyList<CardSummary> Cards { get; init; } = [];
    public IReadOnlyList<DictionarySummary> Dictionaries { get; init; } = [];
    public IReadOnlyList<string> Folders { get; init; } = [];
}

public static class PluginChoices
{
    public static void Validate(IReadOnlyList<PluginDialogOption>? options, string presentation)
    {
        if (presentation is not ("dropdown" or "radio" or "pills") || options is null || options.Count is < 1 or > 64
            || options.Any(o => o is null || o.Value is not { Length: > 0 and <= 80 }
                || o.Label is not { Length: > 0 and <= 200 } || o.Description is null || o.Description.Length > 1000)
            || options.Select(o => o.Value).Distinct(StringComparer.Ordinal).Count() != options.Count)
            throw new ArgumentException("Choices require 1-64 unique values, labels, and a dropdown, radio, or pills presentation.");
    }
}
public sealed record PluginDialogResult(bool Accepted, string? Value = null)
{
    public IReadOnlyList<string> Values { get; init; } = [];
}
public sealed record PluginDumpFile(string Name, byte[] Data)
{
    public const int MaxBytes = 256 * 1024;
}

public sealed record PluginProgressRequest(string PluginName, string Title, string Message, bool NonceCollection = false,
    bool CombinationTrial = false);
public sealed record PluginProgressState(string Message = "", double? Fraction = null)
{
    public int Nonces { get; init; }
    public int ReadyGroups { get; init; }
    public int SecondsRemaining { get; init; }
    public IReadOnlyList<Mfkey32NonceGroup> Groups { get; init; } = [];
    public bool CanFinish { get; init; }
    public int TrialIndex { get; init; }
    public int TrialCount { get; init; }
    public bool FieldActive { get; init; }
}

/// <summary>UI-independent requests. Plugins receive values, never native controls or view models.</summary>
public interface IPluginDialogs
{
    Task<PluginDumpFile?> OpenDumpAsync(string title, CancellationToken ct) =>
        throw new NotSupportedException("The dump picker is unavailable in this host.");
    Task<string?> SaveReportAsync(string title, string name, string extension, byte[] report, CancellationToken ct) =>
        throw new NotSupportedException("The report picker is unavailable in this host.");
    Task RequestWriteCardAsync(string cardId, CancellationToken ct) =>
        throw new NotSupportedException("The card writing dialog is available in the ChameLab GUI.");
    void CompleteInvocation(bool succeeded) { }
    Task<PluginDialogResult> ShowAsync(PluginDialogRequest request, CancellationToken ct);
    Task<IPluginProgressDialog> OpenProgressAsync(PluginProgressRequest request, Action cancel, CancellationToken ct);
}

public interface IPluginProgressDialog : IAsyncDisposable
{
    bool FinishRequested { get; }
    int? FinishedTrialIndex => null;
    void Report(PluginProgressState state);
    Task ReportAsync(PluginProgressState state) { Report(state); return Task.CompletedTask; }
}

/// <summary>A user cancelling a progress dialog is distinct from reaching the execution budget.</summary>
public sealed class PluginDialogCancelledException() : OperationCanceledException("Plugin cancelled.");
