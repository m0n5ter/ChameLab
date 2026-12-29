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
                    {
                        var metaSuffix = FormatMetaSuffix(profiles.Cards[i].Meta);
                        Print($"{i}{(i == profiles.SelectedIndex ? " *" : "")}: {profiles.Cards[i].Card.Type.DisplayName()} {Convert.ToHexString(profiles.Cards[i].Card.Uid)}; {profiles.Cards[i].FlashBytes} B{metaSuffix}");
                    }
                }
                else
                {
                    var profiles = await LfProfiles(slot, ct);
                    if (args.Flag("json")) { Json(profiles); return; }
                    Print(FormatSwitchSettings(profiles.EffectiveSwitch, false));
                    for (var i = 0; i < profiles.Cards.Length; i++)
                    {
                        var m = profiles.Metadata is { } ms && i < ms.Length ? ms[i] : null;
                        var metaSuffix = FormatMetaSuffix(m);
                        Print($"{i}{(i == profiles.SelectedIndex ? " *" : "")}: {profiles.Cards[i].Type.DisplayName()} {Convert.ToHexString(profiles.Cards[i].Id)}; {profiles.Cards[i].EffectiveFrequencyHz} Hz{metaSuffix}");
                    }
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
                    HfCompactCard card;
                    ProfileMetadata meta;
                    if (args.Flag("compact"))
                    {
                        card = HfCompactCodec.Decode(bytes);
                        meta = ProfileMetadata.EnsureGuid(null, $"{card.Type.DisplayName()} {Convert.ToHexString(card.Uid)}");
                    }
                    else
                    {
                        var save = CardSave.FromJson(System.Text.Encoding.UTF8.GetString(bytes));
                        card = HfCompactCodec.FromCardSave(save);
                        meta = ProfileMetadata.FromCard(save);
                    }
                    var current = await HfProfiles(slot, ct);
                    await Client.SetHfProfilesAsync(slot, current with { Cards = [.. current.Cards, new StoredHfCard(0, card, meta)] }, ct);
                }
                else
                {
                    var card = CardSave.FromJson(System.Text.Encoding.UTF8.GetString(bytes));
                    var entry = new LfCycleCard(ChameleonClient.SlotTypeFor(card.Tag), card.Uid,
                        args.Has("freq") ? ParseLfFreqHz(args.Text("freq")) : LfFrequencies.DefaultHz);
                    if (!entry.IsValid) throw new ArgumentException("Invalid LF profile.");
                    var current = await LfProfiles(slot, ct);
                    var existingMeta = current.Metadata is { Length: > 0 } ms
                        ? Enumerable.Range(0, current.Cards.Length).Select(i => i < ms.Length ? ms[i] : ProfileMetadata.Empty).ToList()
                        : Enumerable.Repeat(ProfileMetadata.Empty, current.Cards.Length).ToList();
                    existingMeta.Add(ProfileMetadata.FromCard(card));
                    await Client.SetLfProfilesAsync(slot, current with { Cards = [.. current.Cards, entry], Metadata = existingMeta.ToArray() }, ct);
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
                        var paired = current.Cards.Select((c, idx) => (Card: c, Meta: current.Metadata is { } ms && idx < ms.Length ? ms[idx] : ProfileMetadata.Empty)).ToList();
                        var selected = EditProfiles(paired, current.SelectedIndex, action, args);
                        var stored = await Client.GetLfProfilesAsync(slot, ct);
                        if (action == "select" && stored is not null) await Client.SelectLfProfileAsync(slot, current.Revision, selected, ct);
                        else
                        {
                            var newMeta = paired.Any(p => !p.Meta.IsEmpty) ? paired.Select(p => p.Meta).ToArray() : null;
                            await Client.SetLfProfilesAsync(slot, current with { Cards = paired.Select(p => p.Card).ToArray(), SelectedIndex = selected, Metadata = newMeta }, ct);
                        }
                    }
                });
            }
            Add(band + " profiles export", async (args, ct) =>
            {
                var slot = await Slot(args, ct);
                var cards = new JsonArray();
                JsonArray? metaJson = null;
                SlotEmulatorSettings? emulator = null;
                int selected;
                CardSwitchSettings sw;
                if (hf)
                {
                    var list = await HfProfiles(slot, ct);
                    selected = list.SelectedIndex;
                    sw = list.EffectiveSwitch;
                    emulator = list.Emulator;
                    foreach (var card in list.Cards) cards.Add((JsonNode?)JsonValue.Create(Convert.ToBase64String(HfCompactCodec.Encode(card.Card))));
                    if (list.Cards.Any(c => c.Meta is { IsEmpty: false }))
                    {
                        metaJson = new JsonArray();
                        foreach (var c in list.Cards)
                        {
                            var mo = new JsonObject { ["id"] = c.Meta?.CardId?.ToString(), ["name"] = c.Meta?.Name };
                            if (ProfileMetadata.NormalizeColor(c.Meta?.Color) is { } color) mo["color"] = color;
                            metaJson.Add((JsonNode)mo);
                        }
                    }
                }
                else
                {
                    var list = await LfProfiles(slot, ct);
                    selected = list.SelectedIndex;
                    sw = list.EffectiveSwitch;
                    foreach (var card in list.Cards) cards.Add((JsonNode)new JsonObject
                        { ["type"] = (int)card.Type, ["id"] = Convert.ToHexString(card.Id), ["frequencyHz"] = card.EffectiveFrequencyHz });
                    if (list.Metadata is { Length: > 0 } lms && lms.Any(m => !m.IsEmpty))
                    {
                        metaJson = new JsonArray();
                        foreach (var m in lms)
                        {
                            var mo = new JsonObject { ["id"] = m.CardId?.ToString(), ["name"] = m.Name };
                            if (ProfileMetadata.NormalizeColor(m.Color) is { } color) mo["color"] = color;
                            metaJson.Add((JsonNode)mo);
                        }
                    }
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
                if (metaJson is not null) root["metadata"] = metaJson;
                if (emulator is not null) root["emulator"] = DeviceBackup.EmulatorToJson(emulator);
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
                ProfileMetadata[]? importedMeta = null;
                if (root["metadata"] is JsonArray ma)
                {
                    importedMeta = Enumerable.Range(0, cards.Count).Select(i =>
                    {
                        if (i < ma.Count && ma[i] is JsonObject mo)
                        {
                            var id = Guid.TryParse((string?)mo["id"], out var g) && g != Guid.Empty ? g : Guid.NewGuid();
                            var color = ProfileMetadata.NormalizeColor((string?)mo["color"]);
                            return new ProfileMetadata(id, ProfileMetadata.ClampName((string?)mo["name"]), color);
                        }
                        return ProfileMetadata.EnsureGuid(null);
                    }).ToArray();
                }
                CardSwitchSettings? sw = root["mode"] is not null
                    ? new CardSwitchSettings(
                        (CardSwitchMode)Math.Clamp((int)root["mode"]!, 0, 2),
                        (int?)root["timingPrimary"] ?? (hf ? CardSwitchSettings.HfDwellDefault : CardSwitchSettings.LfBurstsDefault),
                        (int?)root["silenceSteps"] ?? (hf ? CardSwitchSettings.HfSilenceDefault : CardSwitchSettings.LfSilenceDefault)).Normalize(hf)
                    : null;
                if (hf)
                {
                    var profiles = cards.Select((node, idx) => new StoredHfCard(0,
                        HfCompactCodec.Decode(Convert.FromBase64String((string?)node ?? "")), importedMeta?[idx])).ToArray();
                    var current = await HfProfiles(slot, ct);
                    var list = new HfCardList(profiles, selected, Switch: sw)
                        { Emulator = root["emulator"] is JsonObject settings ? DeviceBackup.EmulatorFromJson(settings) : null };
                    await Client.SetHfProfilesAsync(slot, StoredCardLists.ReuseHfRecords(list, current), ct);
                }
                else
                {
                    var profiles = cards.Select(node => new LfCycleCard((TagSpecificType)((int?)node?["type"] ?? 0),
                        Convert.FromHexString((string?)node?["id"] ?? ""), (int?)node?["frequencyHz"] ?? LfFrequencies.DefaultHz)).ToArray();
                    var current = await LfProfiles(slot, ct);
                    await Client.SetLfProfilesAsync(slot, new LfCardList(profiles, selected, current.Revision, sw, importedMeta), ct);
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

    private static string FormatMetaSuffix(ProfileMetadata? meta)
    {
        if (meta is null || meta.IsEmpty) return string.Empty;
        var parts = new List<string>(2);
        if (!string.IsNullOrEmpty(meta.Name)) parts.Add(meta.Name);
        if (meta.CardId is { } id && id != Guid.Empty) parts.Add(id.ToString());
        return parts.Count == 0 ? string.Empty : " [" + string.Join(", ", parts) + "]";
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
