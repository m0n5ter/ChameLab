using System.Diagnostics;
using ChameLab.Protocol;
using Lua;

namespace ChameLab.Plugins;

internal sealed partial class PluginUiApi
{
    private async ValueTask<int> TrialCombinationsAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        checkCall();
        var plan = PluginTrialPlan.Build(PluginMifareApi.ReadKeys(context.GetArgument<LuaTable>(0)));
        var options = context.HasArgument(1) ? context.GetArgument<LuaTable>(1) : new LuaTable();
        var seconds = options["timeout_seconds"].Type == LuaValueType.Nil ? 900 : options["timeout_seconds"].Read<double>();
        if (!double.IsFinite(seconds) || seconds is < 1 or > 1800 || seconds != Math.Truncate(seconds))
            throw new ArgumentException("Combination trials require a timeout from 1 to 1800 seconds.");
        device(PluginPermissions.DeviceWrite);
        var client = device(PluginPermissions.DeviceRead);
        var capabilities = await client.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        if (capabilities.Count > 0 && !capabilities.Contains((ushort)Command.DeviceState))
            throw new NotSupportedException("Automatic combination trials require firmware with RF field detection (DeviceState).");
        await using var fields = new PluginFieldMonitor(client, host.PreserveDeviceStateSubscription);
        await fields.StartAsync(ct).ConfigureAwait(false);
        await using var progress = await Dialogs().OpenProgressAsync(new(pluginName,
            OptionalText(options, "title", 200), OptionalText(options, "message", 4096), CombinationTrial: true), Cancel, ct).ConfigureAwait(false);
        var clock = Stopwatch.StartNew();
        var applied = -1;
        int? selected = null;
        for (var index = 0; index < plan.Count && selected is null; index++)
        {
            // Never rewrite an image while the reader is still powering the card.
            await fields.PollAsync(ct).ConfigureAwait(false);
            while (fields.FieldActive)
            {
                await Report(applied, applied >= 0, true);
                selected = Selection();
                if (selected is not null) break;
                await Pause();
                await fields.PollAsync(ct).ConfigureAwait(false);
            }
            selected ??= Selection();
            if (selected is not null) break;
            // Acknowledge disabled buttons on the UI thread before rewriting the previous image.
            await Report(index, false, false);
            selected = Selection();
            if (selected is not null) break;
            await mifare.ApplyTrialAsync(plan[index], ct).ConfigureAwait(false);
            applied = index;
            fields.ResetTap();
            while (true)
            {
                selected = Selection();
                if (selected is not null) break;
                await fields.PollAsync(ct).ConfigureAwait(false);
                await Report(index, true, fields.FieldActive);
                // Keep the final (including the only) candidate available for explicit confirmation.
                if (fields.TapCompleted && index + 1 < plan.Count) break;
                await Pause();
            }
        }
        selected ??= Selection();
        if (selected is not { } winner) return context.Return(new LuaTable { ["succeeded"] = false, ["total"] = plan.Count });
        if (winner != applied)
        {
            // A click refers to the combination displayed when it was pressed, even if auto-advance just began.
            await fields.PollAsync(ct).ConfigureAwait(false);
            while (fields.FieldActive)
            {
                await Pause();
                await fields.PollAsync(ct).ConfigureAwait(false);
            }
            await mifare.ApplyTrialAsync(plan[winner], ct).ConfigureAwait(false);
        }
        return context.Return(new LuaTable { ["succeeded"] = true, ["index"] = winner + 1, ["total"] = plan.Count });

        int? Selection()
        {
            if (!progress.FinishRequested) return null;
            var index = progress.FinishedTrialIndex ?? applied + 1;
            if (index < 1 || index > plan.Count) throw new InvalidOperationException("Unknown confirmed combination.");
            return index - 1;
        }

        Task Report(int index, bool ready, bool field) => progress.ReportAsync(new(
            index >= 0 ? PluginTrialPlan.Summary(plan[index]) : "")
        {
            TrialIndex = index + 1, TrialCount = plan.Count, FieldActive = field, CanFinish = ready,
            Fraction = index >= 0 ? (double)(index + 1) / plan.Count : 0,
        });

        async Task Pause()
        {
            ct.ThrowIfCancellationRequested();
            if (clock.Elapsed.TotalSeconds >= seconds) throw new TimeoutException("Combination trials timed out without a confirmed success.");
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }
}
