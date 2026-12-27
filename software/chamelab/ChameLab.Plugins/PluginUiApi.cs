using System.Diagnostics;
using System.Globalization;
using ChameLab.Protocol;
using ChameLab.Models;
using Lua;

namespace ChameLab.Plugins;

internal sealed partial class PluginUiApi(string pluginName, PluginHost host, PluginMifareApi mifare,
    Func<string, ChameleonClient> device, Action<string> demand, Action checkCall, CancellationTokenSource lifetime)
{
    private IPluginProgressDialog? _activeProgress;
    public bool UserCancelled { get; private set; }

    public LuaTable CreateTable() => new()
    {
        ["available"] = host.Dialogs is not null,
        ["open_dump"] = new LuaFunction(OpenDumpAsync),
        ["save_report"] = new LuaFunction(SaveReportAsync),
        ["write_card"] = new LuaFunction(async (context, ct) =>
        {
            checkCall();
            demand(PluginPermissions.LibraryRead);
            device(PluginPermissions.DeviceRead);
            demand(PluginPermissions.DeviceWrite);
            var id = Text(context.GetArgument<string>(0), 80);
            var list = host.ListCards ?? throw new NotSupportedException("Card library access is unavailable.");
            var cards = await list(ct).ConfigureAwait(false);
            if (!cards.Any(card => card.Id == id && card.Tag.CanWriteToTag()))
                throw new ArgumentException("Select a writable card from the library.");
            await Dialogs().RequestWriteCardAsync(id, ct).ConfigureAwait(false);
            return context.Return();
        }),
        ["trial_combinations"] = new LuaFunction(TrialCombinationsAsync),
        ["select_card"] = new LuaFunction(SelectCardAsync),
        ["select_dictionary"] = new LuaFunction((context, ct) => SelectDictionaryAsync(context, ct, false)),
        ["select_dictionaries"] = new LuaFunction((context, ct) => SelectDictionaryAsync(context, ct, true)),
        ["select_card_folder"] = new LuaFunction((context, ct) => SelectFolderAsync(context, ct, true)),
        ["select_dictionary_folder"] = new LuaFunction((context, ct) => SelectFolderAsync(context, ct, false)),
        ["message"] = new LuaFunction(async (context, ct) =>
        {
            checkCall();
            await Dialogs().ShowAsync(Request(PluginDialogKind.Message, context), ct).ConfigureAwait(false);
            return context.Return();
        }),
        ["image"] = new LuaFunction(async (context, ct) =>
        {
            checkCall();
            var request = Request(PluginDialogKind.Message, context);
            var encoded = context.GetArgument<string>(2);
            if (encoded.Length is 0 or > 4 * ((PluginImage.MaxBytes + 2) / 3))
                throw new ArgumentException("Expected a base64 image of up to 1 MiB.");
            var image = Convert.FromBase64String(encoded);
            PluginImage.Validate(image);
            await Dialogs().ShowAsync(request with { Image = image }, ct).ConfigureAwait(false);
            return context.Return();
        }),
        ["confirm"] = new LuaFunction(async (context, ct) =>
        {
            checkCall();
            var result = await Dialogs().ShowAsync(Request(PluginDialogKind.Confirm, context), ct).ConfigureAwait(false);
            return context.Return(result.Accepted);
        }),
        ["input"] = new LuaFunction(async (context, ct) =>
        {
            checkCall();
            var request = Request(PluginDialogKind.Input, context) with
            {
                DefaultValue = context.HasArgument(2) ? Text(context.GetArgument<string>(2), 8192) : "",
            };
            var result = await Dialogs().ShowAsync(request, ct).ConfigureAwait(false);
            return context.Return(result.Accepted ? (LuaValue)Text(result.Value ?? "", 8192) : LuaValue.Nil);
        }),
        ["choose"] = new LuaFunction(async (context, ct) =>
        {
            checkCall();
            var choices = context.GetArgument<LuaTable>(2);
            var entries = choices.Take(65).ToArray();
            if (entries.Length is < 1 or > 64 || entries.Any(p => !p.Key.TryRead<double>(out var key)
                || key < 1 || key > entries.Length || key != Math.Truncate(key)))
                throw new ArgumentException("Dialog choices must be a contiguous array of 1-64 records.");
            var options = new List<PluginDialogOption>();
            for (var i = 1; i <= entries.Length; i++)
            {
                var choice = choices[i].Read<LuaTable>();
                options.Add(new(Text(choice["id"].Read<string>(), 80), Text(choice["label"].Read<string>(), 200),
                    OptionalText(choice, "description", 1000)));
            }
            if (options.Any(o => o.Value.Length == 0) || options.Select(o => o.Value).Distinct(StringComparer.Ordinal).Count() != options.Count)
                throw new ArgumentException("Dialog choice IDs must be nonempty and unique.");
            var settings = context.HasArgument(3) ? context.GetArgument<LuaTable>(3) : new LuaTable();
            var presentation = OptionalText(settings, "presentation", 20);
            if (presentation.Length == 0) presentation = "dropdown";
            PluginChoices.Validate(options, presentation);
            var defaultValue = OptionalText(settings, "default", 80);
            if (defaultValue.Length > 0 && !options.Any(o => o.Value == defaultValue)) throw new ArgumentException("Unknown default choice.");
            var result = await Dialogs().ShowAsync(Request(PluginDialogKind.Choice, context) with
            {
                Options = options, Presentation = presentation, DefaultValue = defaultValue,
            }, ct).ConfigureAwait(false);
            if (!result.Accepted) return context.Return(LuaValue.Nil);
            if (!options.Any(o => o.Value == result.Value)) throw new InvalidOperationException("The dialog returned an unknown choice.");
            return context.Return(result.Value!);
        }),
        ["select_slot"] = new LuaFunction(async (context, ct) =>
        {
            checkCall();
            var dialogs = Dialogs();
            var options = context.HasArgument(0) && context.GetArgument(0).Type != LuaValueType.Nil ? context.GetArgument<LuaTable>(0) : new LuaTable();
            var sense = OptionalText(options, "sense", 2);
            if (sense is not ("" or "hf" or "lf")) throw new ArgumentException("Slot sense must be hf or lf.");
            var client = device(PluginPermissions.DeviceRead);
            var slots = await client.GetAllSlotsAsync(ct).ConfigureAwait(false);
            if (sense == "lf")
            {
                await client.ReadLfProfileSummariesAsync(slots, ct).ConfigureAwait(false);
                await client.ReadLfCyclesAsync(slots, ct).ConfigureAwait(false);
            }
            else
            {
                await client.ReadHfProfileSummariesAsync(slots, ct).ConfigureAwait(false);
            }
            var choices = slots.Select(slot => new PluginDialogOption(slot.Index.ToString(CultureInfo.InvariantCulture),
                slot.Index.ToString(CultureInfo.InvariantCulture) + ". " + (sense == "lf" ? slot.LfNick : slot.HfNick),
                (sense == "lf" ? slot.LfType : slot.HfType).DisplayName())).ToArray();
            var request = new PluginDialogRequest(PluginDialogKind.Slot, pluginName,
                OptionalText(options, "title", 200), OptionalText(options, "message", 4096))
            {
                Options = choices,
                Slots = slots,
                Sense = sense == "lf" ? TagSenseType.Lf : TagSenseType.Hf,
                DefaultValue = slots.FirstOrDefault(s => s.IsActive)?.Index.ToString(CultureInfo.InvariantCulture) ?? "1",
            };
            var result = await dialogs.ShowAsync(request, ct).ConfigureAwait(false);
            if (!result.Accepted) return context.Return(LuaValue.Nil);
            if (!choices.Any(o => o.Value == result.Value) || !int.TryParse(result.Value, CultureInfo.InvariantCulture, out var slotIndex))
                throw new InvalidOperationException("The dialog returned an unknown slot.");
            return context.Return(slotIndex);
        }),
        ["progress"] = new LuaFunction(async (context, ct) =>
        {
            checkCall();
            var title = Text(context.GetArgument<string>(0), 200);
            var message = Text(context.GetArgument<string>(1), 4096);
            var callback = context.GetArgument<LuaFunction>(2);
            await using var progress = await Dialogs().OpenProgressAsync(new(pluginName, title, message), Cancel, ct).ConfigureAwait(false);
            var report = new LuaFunction((reportContext, _) =>
            {
                checkCall();
                var state = reportContext.GetArgument<LuaTable>(0);
                double? fraction = null;
                if (state["current"].TryRead<double>(out var current) && state["total"].TryRead<double>(out var total))
                {
                    if (!double.IsFinite(current) || !double.IsFinite(total) || total <= 0 || current < 0 || current > total)
                        throw new ArgumentException("Progress requires finite values with 0 <= current <= total and total > 0.");
                    fraction = current / total;
                }
                progress.Report(new(OptionalText(state, "message", 4096), fraction));
                return new(reportContext.Return());
            });
            _activeProgress = progress;
            try
            {
                var results = await context.State.CallAsync(callback, [report], ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return context.Return(results);
            }
            finally { _activeProgress = null; }
        }),
        ["collect_nonces"] = new LuaFunction(async (context, ct) =>
        {
            checkCall();
            var options = context.HasArgument(0) && context.GetArgument(0).Type != LuaValueType.Nil ? context.GetArgument<LuaTable>(0) : new LuaTable();
            var seconds = options["timeout_seconds"].Type == LuaValueType.Nil ? 30 : options["timeout_seconds"].Read<double>();
            if (!double.IsFinite(seconds) || seconds is < 5 or > 120 || seconds != Math.Truncate(seconds))
                throw new ArgumentException("Nonce capture timeout must be an integer from 5 to 120 seconds.");
            var title = OptionalText(options, "title", 200);
            var message = OptionalText(options, "message", 4096);
            await using var progress = await Dialogs().OpenProgressAsync(new(pluginName, title, message, true), Cancel, ct).ConfigureAwait(false);
            var clock = Stopwatch.StartNew();
            PluginProgressState status;
            bool finished;
            while (true)
            {
                status = await mifare.PollAsync(ct).ConfigureAwait(false);
                status = status with
                {
                    Fraction = Math.Clamp(clock.Elapsed.TotalSeconds / seconds, 0, 1),
                    SecondsRemaining = Math.Max(0, (int)Math.Ceiling(seconds - clock.Elapsed.TotalSeconds)),
                    CanFinish = status.ReadyGroups > 0,
                };
                progress.Report(status);
                finished = progress.FinishRequested && status.CanFinish;
                if (finished || clock.Elapsed.TotalSeconds >= seconds) break;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp((seconds - clock.Elapsed.TotalSeconds) * 1000, 1, 500)), ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            return context.Return(new LuaTable
            {
                ["nonces"] = status.Nonces, ["ready_groups"] = status.ReadyGroups, ["finished_early"] = finished,
            });
        }),
    };

    public void ReportUpload(MifareProgress progress) => _activeProgress?.Report(new(Fraction:
        progress.Total > 0 ? Math.Clamp((double)progress.Done / progress.Total, 0, 1) : null));

    public void ReportRecovery(ChameLab.Services.KeyRecoveryProgress progress)
    {
        var prefix = progress.Sector >= 0 ? $"Sector {progress.Sector} ({progress.KeyType}): " : "";
        var detail = string.IsNullOrEmpty(progress.Detail) ? "" : $" - {progress.Detail}";
        double? fraction = progress.Total > 0 ? Math.Clamp((double)progress.Tried / progress.Total, 0, 1) : null;
        _activeProgress?.Report(new(prefix + progress.Status + detail, fraction));
    }

    private PluginDialogRequest Request(PluginDialogKind kind, LuaFunctionExecutionContext context) => new(kind, pluginName,
        Text(context.GetArgument<string>(0), 200), Text(context.GetArgument<string>(1), 4096));
    private IPluginDialogs Dialogs()
    {
        if (_activeProgress is not null) throw new InvalidOperationException("Close the current progress dialog before opening another dialog.");
        return host.Dialogs ?? throw new NotSupportedException("Interactive plugin dialogs are unavailable in this host.");
    }
    private void Cancel() { UserCancelled = true; lifetime.Cancel(); }
    private static string Text(string value, int maximum) => value.Length <= maximum
        ? value : throw new ArgumentException("Plugin dialog text exceeds its size limit.");
    private static string OptionalText(LuaTable table, string key, int maximum) => table[key].Type == LuaValueType.Nil
        ? "" : Text(table[key].Read<string>(), maximum);
}
