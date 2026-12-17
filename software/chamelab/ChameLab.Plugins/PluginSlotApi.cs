using ChameLab.Models;
using ChameLab.Protocol;
using Lua;

namespace ChameLab.Plugins;

/// <summary>Library-backed or in-memory emulator uploads. These operations never write to a physical card.</summary>
internal sealed class PluginSlotApi(PluginHost host, Func<string, ChameleonClient> device,
    Action<string> demand, Action<MifareProgress> report, Action<string> log)
{
    public void AddTo(LuaTable table)
    {
        table["read_slot"] = new LuaFunction(ReadAsync);
        table["load_card"] = new LuaFunction(async (context, ct) =>
        {
            var client = device(PluginPermissions.DeviceWrite);
            var slot = Slot(context);
            var options = Options(context, 2);
            var activate = Activate(options);
            var card = await CardAsync(context.GetArgument(1), ct).ConfigureAwait(false);
            await UploadAsync(client, card, slot, activate, null, ct).ConfigureAwait(false);
            return context.Return();
        });
        table["clear_slot"] = new LuaFunction(async (context, ct) =>
        {
            var client = device(PluginPermissions.DeviceWrite);
            var slot = Slot(context);
            var sense = context.GetArgument<string>(1) switch
            {
                "hf" => TagSenseType.Hf,
                "lf" => TagSenseType.Lf,
                _ => throw new ArgumentException("Slot sense must be hf or lf."),
            };
            await client.DeleteSlotSenseTypeAsync(slot, sense, ct).ConfigureAwait(false);
            await client.SaveSlotConfigAsync(ct).ConfigureAwait(false);
            return context.Return();
        });
        table["load_lf_cards"] = new LuaFunction(async (context, ct) =>
        {
            var client = device(PluginPermissions.DeviceWrite);
            var slot = Slot(context);
            var ids = context.GetArgument<LuaTable>(1);
            var entries = ids.Take(LfCardCycle.MaxCards + 1).ToArray();
            if (entries.Length is < 1 or > LfCardCycle.MaxCards || entries.Any(p =>
                !p.Key.TryRead<double>(out var key) || key < 1 || key > entries.Length || key != Math.Truncate(key)))
                throw new ArgumentException("LF cards must be a contiguous array of 1-8 library IDs or in-memory cards.");
            var options = Options(context, 2);
            var activate = Activate(options);
            var mode = options["mode"].Type == LuaValueType.Nil ? "each-tap" : options["mode"].Read<string>();
            var cycleMode = mode switch
            {
                "each-tap" => LfCycleMode.PerField,
                "in-field" => LfCycleMode.WhilePresent,
                _ => throw new ArgumentException("LF mode must be each-tap or in-field."),
            };
            var bursts = Integer(options, "bursts", 1, 1, LfCardCycle.MaxBursts);
            var gap = Integer(options, "gap_ms", 0, 0, LfCardCycle.MaxGapSteps * 100);
            if (gap % 100 != 0) throw new ArgumentException("gap_ms must be a multiple of 100.");
            var cards = new List<CardSave>();
            for (var i = 1; i <= entries.Length; i++)
            {
                var card = await CardAsync(ids[i], ct).ConfigureAwait(false);
                var lf = new LfCycleCard(ChameleonClient.SlotTypeFor(card.Tag), card.Uid);
                if (card.Sense != TagSenseType.Lf || !lf.IsValid)
                    throw new ArgumentException("Every LF list entry must be an emulated LF card with a valid ID.");
                cards.Add(card);
            }
            var cycle = new LfCardCycle(cards.Skip(1).Select(c =>
                new LfCycleCard(ChameleonClient.SlotTypeFor(c.Tag), c.Uid)).ToArray())
            {
                Mode = cycleMode, Bursts = bursts, GapSteps = gap / 100,
            };
            // Check support before replacing the slot's primary card. Do not silently discard the chosen mode.
            var caps = await client.GetCapabilitiesAsync(ct).ConfigureAwait(false);
            var addressed = caps.Contains((ushort)Command.LfSetSlotCycle);
            if (!addressed && !caps.Contains((ushort)Command.LfSetCycle))
                throw new NotSupportedException("LF lists require firmware with LF cycle support.");
            var modeCommand = addressed ? Command.LfSetSlotCycleMode : Command.LfSetCycleMode;
            if (cycle.Mode != LfCycleMode.PerField && cycle.Extras.Length > 0 && !caps.Contains((ushort)modeCommand))
                throw new NotSupportedException("This firmware does not support the in-field LF switching mode.");
            await UploadAsync(client, cards[0], slot, activate, cycle, ct).ConfigureAwait(false);
            return context.Return();
        });
    }

    private async ValueTask<int> ReadAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        var client = device(PluginPermissions.DeviceRead);
        var index = Slot(context);
        var sense = context.HasArgument(1) && context.GetArgument(1).Type != LuaValueType.Nil
            ? context.GetArgument<string>(1) : "both";
        if (sense is not ("hf" or "lf" or "both")) throw new ArgumentException("Slot sense must be hf, lf, or both.");

        var slot = (await client.GetAllSlotsAsync(ct).ConfigureAwait(false))[index - 1];
        var result = new LuaTable { ["slot"] = index };
        if (sense != "lf" && slot.HfType != TagSpecificType.Undefined)
            await ReadSideAsync(TagSenseType.Hf, slot.HfType, "hf", slot.HfEnabled).ConfigureAwait(false);
        if (sense != "hf" && slot.LfType != TagSpecificType.Undefined)
            await ReadSideAsync(TagSenseType.Lf, slot.LfType, "lf", slot.LfEnabled).ConfigureAwait(false);
        return context.Return(result);

        async Task ReadSideAsync(TagSenseType side, TagSpecificType tag, string key, bool enabled)
        {
            if (!await client.SupportsSlotReadAsync(side, tag, ct).ConfigureAwait(false)
                && await client.GetActiveSlotAsync(ct).ConfigureAwait(false) != index)
                demand(PluginPermissions.DeviceWrite);
            var card = await client.ReadCardFromSlotAsync(slot, side, new UploadProgress(report), ct).ConfigureAwait(false);
            var dump = PluginCardDump.ToTable(card);
            dump["enabled"] = enabled;
            result[key] = dump;
        }
    }

    private async Task<CardSave> CardAsync(LuaValue input, CancellationToken ct)
    {
        if (input.TryRead<LuaTable>(out var record)) return PluginCardInput.Read(record);
        demand(PluginPermissions.LibraryRead);
        var id = input.Read<string>();
        if (string.IsNullOrWhiteSpace(id) || id.Length > 200) throw new ArgumentException("Invalid library card ID.");
        var get = host.GetCard ?? throw new NotSupportedException("Card loading is unavailable in this host.");
        var card = await get(id, ct).ConfigureAwait(false) ?? throw new ArgumentException("Library card was not found: " + id);
        if (card.Sense == TagSenseType.Undefined) throw new ArgumentException("The library card has no emulated tag type.");
        return card.Clone();
    }

    private async Task UploadAsync(ChameleonClient client, CardSave card, int slot, bool activate,
        LfCardCycle? cycle, CancellationToken ct)
    {
        var previousSlot = await client.GetActiveSlotAsync(ct).ConfigureAwait(false);
        var previousMode = await client.GetDeviceModeAsync(ct).ConfigureAwait(false);
        var completed = false;
        try
        {
            await client.LoadCardToSlotAsync(card, slot, new UploadProgress(report), ct, activate).ConfigureAwait(false);
            if (cycle is not null) await client.SetLfCycleAsync(slot, cycle, ct).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            if (!activate || !completed)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    if (await client.GetActiveSlotAsync(cleanup.Token).ConfigureAwait(false) != previousSlot)
                        await client.SetActiveSlotAsync(previousSlot, cleanup.Token).ConfigureAwait(false);
                    if (await client.GetDeviceModeAsync(cleanup.Token).ConfigureAwait(false) != previousMode)
                        await client.SetDeviceModeAsync(previousMode, cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (completed) throw new IOException("Could not restore the previous slot or mode: " + ex.Message, ex);
                    log("Could not restore the previous slot or mode: " + ex.Message);
                }
            }
        }
        await client.SaveSlotConfigAsync(ct).ConfigureAwait(false);
    }

    private static int Slot(LuaFunctionExecutionContext context)
    {
        var value = context.GetArgument<double>(0);
        if (value is not (>= 1 and <= 8) || value != Math.Truncate(value))
            throw new ArgumentException("Slot must be an integer from 1 to 8.");
        return (int)value;
    }

    private static LuaTable Options(LuaFunctionExecutionContext context, int index) =>
        context.HasArgument(index) && context.GetArgument(index).Type != LuaValueType.Nil
            ? context.GetArgument<LuaTable>(index) : new LuaTable();

    private static bool Activate(LuaTable options) =>
        options["activate"].Type != LuaValueType.Nil && options["activate"].Read<bool>();

    private static int Integer(LuaTable options, string key, int fallback, int min, int max)
    {
        if (options[key].Type == LuaValueType.Nil) return fallback;
        var value = options[key].Read<double>();
        if (value < min || value > max || !double.IsFinite(value) || value != Math.Truncate(value))
            throw new ArgumentException($"{key} must be an integer from {min} to {max}.");
        return (int)value;
    }

    private sealed class UploadProgress(Action<MifareProgress> reportProgress) : IProgress<MifareProgress>
    {
        public void Report(MifareProgress value) => reportProgress(value);
    }
}
