using System.Text.Json.Nodes;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Cli;

public sealed partial class CliSession
{
    private void RegisterProfiles()
    {
        foreach (var hf in new[] { true, false })
        {
            var band = hf ? "hf" : "lf";
            Add(band + " profiles get", async (args, ct) =>
            {
                var slot = await Slot(args, ct);
                if (hf)
                {
                    var profiles = await HfProfiles(slot, ct);
                    if (args.Flag("json")) { Json(profiles); return; }
                    Print(FormatSwitchSettings(profiles.EffectiveSwitch, true));
                    for (var i = 0; i < profiles.Cards.Length; i++)
                        Print($"{i}{(i == profiles.SelectedIndex ? " *" : "")}: {profiles.Cards[i].Card.Type.DisplayName()} {Convert.ToHexString(profiles.Cards[i].Card.Uid)}; {profiles.Cards[i].FlashBytes} B");
                }
                else
                {
                    var profiles = await LfProfiles(slot, ct);
                    if (args.Flag("json")) { Json(profiles); return; }
                    Print(FormatSwitchSettings(profiles.EffectiveSwitch, false));
                    for (var i = 0; i < profiles.Cards.Length; i++)
                        Print($"{i}{(i == profiles.SelectedIndex ? " *" : "")}: {profiles.Cards[i].Type.DisplayName()} {Convert.ToHexString(profiles.Cards[i].Id)}; {profiles.Cards[i].EffectiveFrequencyHz} Hz");
                }
            });
            Add(band + " profiles mode", async (args, ct) =>
            {
                var slot = await Slot(args, ct);
                var current = hf ? await Client.GetHfProfileModeAsync(slot, ct) : await Client.GetLfProfileModeAsync(slot, ct);
                if (current is null) throw new NotSupportedException("Firmware does not support profile switching modes.");
                var (settings, revision) = current.Value;
                var hasMode = args.Has("mode");
                var hasPrimary = hf ? args.Has("dwell") : args.Has("bursts");
                var hasSilence = args.Has("silence");
                if (!hasMode && !hasPrimary && !hasSilence)
                {
                    Print(FormatSwitchSettings(settings, hf));
                    return;
                }
                var mode = hasMode ? ParseSwitchMode(args.Text("mode")) : settings.Mode;
                var primary = settings.TimingPrimary;
                if (hasPrimary)
                {
                    if (hf)
                    {
                        var sec = double.Parse(args.Text("dwell"), System.Globalization.CultureInfo.InvariantCulture);
                        primary = (int)Math.Round(sec * 10d, MidpointRounding.AwayFromZero);
                        if (primary is < CardSwitchSettings.HfDwellMin or > CardSwitchSettings.HfDwellMax)
                            throw new ArgumentOutOfRangeException("dwell", "Dwell time must be 0.1-10.0 seconds.");
                    }
                    else
                    {
                        primary = Range(args.Int("bursts"), CardSwitchSettings.LfBurstsMin, CardSwitchSettings.LfBurstsMax, "bursts");
                    }
                }
                var silence = settings.SilenceSteps;
                if (hasSilence)
                {
                    var sec = double.Parse(args.Text("silence"), System.Globalization.CultureInfo.InvariantCulture);
                    silence = (int)Math.Round(sec * 10d, MidpointRounding.AwayFromZero);
                    if (silence is < 0 or > CardSwitchSettings.MaxSilenceSteps)
                        throw new ArgumentOutOfRangeException("silence", "Silence must be 0.0-3.0 seconds.");
                }
                var updated = new CardSwitchSettings(mode, primary, silence);
                if (hf) await Client.SetHfProfileModeAsync(slot, revision, updated, ct);
                else await Client.SetLfProfileModeAsync(slot, revision, updated, ct);
                Print(FormatSwitchSettings(updated, hf));
            });
            Add(band + " profiles add", async (args, ct) =>
            {
                var slot = await Slot(args, ct);
                var bytes = await File.ReadAllBytesAsync(FilePath(args.Text("file")), ct);
                if (hf)
                {
                    var card = args.Flag("compact") ? HfCompactCodec.Decode(bytes)
                        : HfCompactCodec.FromCardSave(CardSave.FromJson(System.Text.Encoding.UTF8.GetString(bytes)));
                    var current = await HfProfiles(slot, ct);
                    await Client.SetHfProfilesAsync(slot, current with { Cards = [.. current.Cards, new StoredHfCard(0, card)] }, ct);
                }
                else
                {
                    var card = CardSave.FromJson(System.Text.Encoding.UTF8.GetString(bytes));
                    var entry = new LfCycleCard(ChameleonClient.SlotTypeFor(card.Tag), card.Uid,
                        args.Has("freq") ? ParseLfFreqHz(args.Text("freq")) : LfFrequencies.DefaultHz);
                    if (!entry.IsValid) throw new ArgumentException("Invalid LF profile.");
                    var current = await LfProfiles(slot, ct);
                    await Client.SetLfProfilesAsync(slot, current with { Cards = [.. current.Cards, entry] }, ct);
                }
                await Client.SetSlotEnableAsync(slot, hf ? TagSenseType.Hf : TagSenseType.Lf, true, ct);
                await Client.SaveSlotConfigAsync(ct);
            });
            foreach (var action in new[] { "remove", "clear", "move", "select" })
            {
                Add(band + " profiles " + action, async (args, ct) =>
                {
                    var slot = await Slot(args, ct);
                    if (hf)
                    {
                        var current = await HfProfiles(slot, ct);
                        var cards = current.Cards.ToList();
                        var selected = EditProfiles(cards, current.SelectedIndex, action, args);
                        if (action == "select" && current.IsStored) await Client.SelectHfProfileAsync(slot, current.Revision, selected, ct);
                        else await Client.SetHfProfilesAsync(slot, current with { Cards = cards.ToArray(), SelectedIndex = selected }, ct);
                    }
                    else
                    {
                        var current = await LfProfiles(slot, ct);
                        var cards = current.Cards.ToList();
                        var selected = EditProfiles(cards, current.SelectedIndex, action, args);
                        var stored = await Client.GetLfProfilesAsync(slot, ct);
                        if (action == "select" && stored is not null) await Client.SelectLfProfileAsync(slot, current.Revision, selected, ct);
                        else await Client.SetLfProfilesAsync(slot, current with { Cards = cards.ToArray(), SelectedIndex = selected }, ct);
                    }
                });
            }
            Add(band + " profiles export", async (args, ct) =>
            {
                var slot = await Slot(args, ct);
                var cards = new JsonArray();
                int selected;
                CardSwitchSettings sw;
                if (hf)
                {
                    var list = await HfProfiles(slot, ct);
                    selected = list.SelectedIndex;
                    sw = list.EffectiveSwitch;
                    foreach (var card in list.Cards) cards.Add((JsonNode?)JsonValue.Create(Convert.ToBase64String(HfCompactCodec.Encode(card.Card))));
                }
                else
                {
                    var list = await LfProfiles(slot, ct);
                    selected = list.SelectedIndex;
                    sw = list.EffectiveSwitch;
                    foreach (var card in list.Cards) cards.Add((JsonNode)new JsonObject
                        { ["type"] = (int)card.Type, ["id"] = Convert.ToHexString(card.Id), ["frequencyHz"] = card.EffectiveFrequencyHz });
                }
                var root = new JsonObject
                {
                    ["format"] = "chamelab-card-profiles",
                    ["version"] = 1,
                    ["band"] = band,
                    ["selected"] = selected,
                    ["mode"] = (int)sw.Mode,
                    ["timingPrimary"] = sw.TimingPrimary,
                    ["silenceSteps"] = sw.SilenceSteps,
                    ["cards"] = cards,
                };
                await File.WriteAllTextAsync(FilePath(args.Text("file")), root.ToJsonString(), ct);
            });
            Add(band + " profiles import", async (args, ct) =>
            {
                var slot = await Slot(args, ct);
                var root = JsonNode.Parse(await File.ReadAllTextAsync(FilePath(args.Text("file")), ct)) as JsonObject
                    ?? throw new FormatException("Invalid profile file.");
                if ((string?)root["format"] != "chamelab-card-profiles" || (int?)root["version"] != 1 || (string?)root["band"] != band)
                    throw new FormatException("Invalid profile file format or band.");
                var cards = root["cards"] as JsonArray ?? throw new FormatException("Missing profile cards.");
                var selected = (int?)root["selected"] ?? 0;
                StoredCardLists.ValidateSelection(cards.Count, selected);
                CardSwitchSettings? sw = root["mode"] is not null
                    ? new CardSwitchSettings(
                        (CardSwitchMode)Math.Clamp((int)root["mode"]!, 0, 2),
                        (int?)root["timingPrimary"] ?? (hf ? CardSwitchSettings.HfDwellDefault : CardSwitchSettings.LfBurstsDefault),
                        (int?)root["silenceSteps"] ?? (hf ? CardSwitchSettings.HfSilenceDefault : CardSwitchSettings.LfSilenceDefault)).Normalize(hf)
                    : null;
                if (hf)
                {
                    var profiles = cards.Select(node => new StoredHfCard(0,
                        HfCompactCodec.Decode(Convert.FromBase64String((string?)node ?? "")))).ToArray();
                    var current = await HfProfiles(slot, ct);
                    await Client.SetHfProfilesAsync(slot, StoredCardLists.ReuseHfRecords(new HfCardList(profiles, selected, Switch: sw), current), ct);
                }
                else
                {
                    var profiles = cards.Select(node => new LfCycleCard((TagSpecificType)((int?)node?["type"] ?? 0),
                        Convert.FromHexString((string?)node?["id"] ?? ""), (int?)node?["frequencyHz"] ?? LfFrequencies.DefaultHz)).ToArray();
                    var current = await LfProfiles(slot, ct);
                    await Client.SetLfProfilesAsync(slot, new LfCardList(profiles, selected, current.Revision, sw), ct);
                }
                await Client.SetSlotEnableAsync(slot, hf ? TagSenseType.Hf : TagSenseType.Lf, cards.Count > 0, ct);
                await Client.SaveSlotConfigAsync(ct);
            });
        }
        Add("lf profiles frequency", async (args, ct) =>
        {
            var slot = await Slot(args, ct);
            var list = await LfProfiles(slot, ct);
            var index = Range(args.Int("index"), 0, list.Cards.Length - 1, "index");
            list.Cards[index] = list.Cards[index] with { FrequencyHz = ParseLfFreqHz(args.Text("freq")) };
            await Client.SetLfProfilesAsync(slot, list, ct);
        });
    }

    private async Task<HfCardList> HfProfiles(int slot, CancellationToken ct) =>
        await Client.GetHfProfilesAsync(slot, ct) ?? throw new NotSupportedException("Firmware does not support stored HF profiles.");

    private async Task<LfCardList> LfProfiles(int slot, CancellationToken ct)
    {
        if (!await Client.SupportsManualLfProfilesAsync(ct)) throw new NotSupportedException("Firmware does not support stored LF profiles.");
        if (await Client.GetLfProfilesAsync(slot, ct) is { } profiles) return profiles;
        var slots = await Client.GetAllSlotsAsync(ct);
        await Client.ReadLfCyclesAsync(slots, ct);
        var info = slots.Single(info => info.Index == slot);
        if (info.LfType == TagSpecificType.Undefined) return new LfCardList([]);
        var id = await Client.GetLfEmulatorIdAsync(slot, info.LfType, ct);
        var primary = new LfCycleCard(info.LfType, id, info.LfCycle?.EffectivePrimaryFrequencyHz ?? info.LfFrequencyHz);
        return new LfCardList([primary, .. info.LfCycle?.Extras ?? []]);
    }

    private static CardSwitchMode ParseSwitchMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "tap" or "per-field" or "0" => CardSwitchMode.PerField,
        "field" or "while-present" or "1" => CardSwitchMode.WhilePresent,
        "manual" or "2" => CardSwitchMode.Manual,
        _ => throw new ArgumentException($"Unknown switch mode '{value}'. Use tap, field, or manual."),
    };

    private static string FormatSwitchSettings(CardSwitchSettings sw, bool hf)
    {
        var name = sw.Mode switch
        {
            CardSwitchMode.PerField => "tap",
            CardSwitchMode.WhilePresent => "field",
            _ => "manual",
        };
        if (sw.Mode != CardSwitchMode.WhilePresent) return $"Mode: {name}";
        var silence = (sw.SilenceSteps / 10.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        if (hf)
        {
            var dwell = (sw.TimingPrimary / 10.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            return $"Mode: {name} (dwell: {dwell}s, silence: {silence}s)";
        }
        return $"Mode: {name} (bursts: {sw.TimingPrimary}, silence: {silence}s)";
    }

    private static int EditProfiles<T>(List<T> cards, int selected, string action, CliArguments args)
    {
        if (action == "clear") { cards.Clear(); return 0; }
        var index = Range(args.Int("index"), 0, cards.Count - 1, "index");
        if (action == "select") return index;
        if (action == "remove")
        {
            cards.RemoveAt(index);
            return cards.Count == 0 ? 0 : Math.Min(selected > index ? selected - 1 : selected, cards.Count - 1);
        }
        var target = Range(args.Int("to"), 0, cards.Count - 1, "to");
        var active = cards[selected];
        var card = cards[index];
        cards.RemoveAt(index);
        cards.Insert(target, card);
        return cards.IndexOf(active);
    }
}
