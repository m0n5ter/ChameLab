using System;
using System.Globalization;
using System.Text.Json.Nodes;
using ChameLab.Protocol;

namespace ChameLab.Models;

/// <summary>Inspection of a physical card. Null fields mean the probe was inconclusive.</summary>
public sealed record MifareCardInfo(
    MifareClassicType? Type, MifareClassicPrngType? Prng, uint? StaticNonce, bool? HasBackdoor)
{
    public JsonObject ToJson() => new()
    {
        ["capacity"] = Type is { } type ? MifareClassic.BlockCount(type) * 16 : (int?)null,
        ["prng"] = Prng?.ToString(),
        ["staticNonce"] = StaticNonce?.ToString("X8", CultureInfo.InvariantCulture),
        ["hasBackdoor"] = HasBackdoor,
    };

    public static MifareCardInfo? FromJson(JsonNode? node)
    {
        if (node is not JsonObject json) return null;
        MifareClassicType? type = json["capacity"] is JsonValue capacity && capacity.TryGetValue<int>(out var bytes)
            ? bytes switch
            {
                320 => MifareClassicType.Mini,
                1024 => MifareClassicType.Classic1K,
                2048 => MifareClassicType.Classic2K,
                4096 => MifareClassicType.Classic4K,
                _ => null,
            } : null;
        MifareClassicPrngType? prng = json["prng"] is JsonValue p && p.TryGetValue<string>(out var name)
            && Enum.TryParse<MifareClassicPrngType>(name, true, out var parsed) && Enum.IsDefined(parsed) ? parsed : null;
        uint? nonce = prng == MifareClassicPrngType.Static && json["staticNonce"] is JsonValue n
            && n.TryGetValue<string>(out var hex) && hex.Length == 8
            && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? value : null;
        bool? backdoor = json["hasBackdoor"] is JsonValue b && b.TryGetValue<bool>(out var detected) ? detected : null;
        return new(type, prng, nonce, backdoor);
    }
}
