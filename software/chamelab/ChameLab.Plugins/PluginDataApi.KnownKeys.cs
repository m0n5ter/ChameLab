using ChameLab.Protocol;
using ChameLab.Services;
using Lua;

namespace ChameLab.Plugins;

internal sealed partial class PluginDataApi
{
    public LuaTable KnownKeys() => new()
    {
        ["list"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryRead);
            var offset = Offset(context, 0);
            var limit = Limit(context, 1);
            KnownCardFamily? family = context.HasArgument(2) ? Family(context.GetArgument<string>(2)) : null;
            var library = (await OpenLibraryAsync(ct).ConfigureAwait(false)).KnownKeys;
            var page = await library.QueryPageAsync(new(family), offset, limit, ct).ConfigureAwait(false);
            var table = new LuaTable();
            var index = 1;
            foreach (var card in page.Items)
                table[index++] = new LuaTable
                {
                    ["family"] = FamilyName(card.Family), ["uid"] = card.UidHex,
                    ["tag"] = card.Tag is { } tag ? tag.ToString() : LuaValue.Nil,
                    ["key_count"] = card.KeyCount, ["has_password"] = card.HasPassword,
                };
            return context.Return(table);
        }),
        ["get"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryRead);
            var id = CardId(context.GetArgument<string>(0), context.GetArgument<string>(1));
            var library = (await OpenLibraryAsync(ct).ConfigureAwait(false)).KnownKeys;
            var card = await library.GetCardAsync(id, ct).ConfigureAwait(false);
            if (card is null) return context.Return(LuaValue.Nil);
            var result = new LuaTable
            {
                ["family"] = FamilyName(card.Family), ["uid"] = card.Uid,
                ["tag"] = card.Tag is { } tag ? tag.ToString() : LuaValue.Nil,
                ["keys"] = HexKeys(card.Keys),
                ["password"] = card.Password is { } pwd ? Convert.ToHexString(pwd) : LuaValue.Nil,
            };
            if (id.Family == KnownCardFamily.MifareClassic)
            {
                var positions = await library.PositionsForUidAsync(Convert.FromHexString(id.Uid), ct).ConfigureAwait(false);
                result["positions"] = PositionTable(positions);
            }
            return context.Return(result);
        }),
        ["get_keys"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryRead);
            var uid = KnownUid(context.GetArgument<string>(0));
            var offset = Offset(context, 1);
            var limit = Limit(context, 2);
            var library = (await OpenLibraryAsync(ct).ConfigureAwait(false)).KnownKeys;
            return context.Return(HexKeys(await library.GetKeysPageAsync(uid, offset, limit, ct).ConfigureAwait(false)));
        }),
        ["get_positions"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryRead);
            var uid = KnownUid(context.GetArgument<string>(0));
            var library = (await OpenLibraryAsync(ct).ConfigureAwait(false)).KnownKeys;
            return context.Return(PositionTable(await library.PositionsForUidAsync(uid, ct).ConfigureAwait(false)));
        }),
        ["remember_mifare"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.KnownKeysWrite);
            var remember = host.RememberMifareKeys ?? throw new NotSupportedException("Known-key storage is unavailable in this host.");
            var uid = PluginMifareApi.Uid(context.GetArgument<string>(0));
            var rows = context.GetArgument<LuaTable>(1);
            var unique = PluginMifareApi.ReadKeys(rows).DistinctBy(k => (k.Sector, k.KeyType, Convert.ToHexString(k.Key))).ToArray();
            await remember(uid, unique, ct).ConfigureAwait(false);
            return context.Return(unique.Length);
        }),
        ["remember_keys"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.KnownKeysWrite);
            var uid = KnownUid(context.GetArgument<string>(0));
            var keys = ReadHexKeys(context.GetArgument<LuaTable>(1), 6, 6);
            var tag = KnownTag(context.HasArgument(2) ? context.GetArgument(2) : LuaValue.Nil, KnownCardFamily.MifareClassic);
            var library = (await OpenLibraryAsync(ct).ConfigureAwait(false)).KnownKeys;
            await library.RememberAsync(uid, keys, tag, ct).ConfigureAwait(false);
            return context.Return(keys.Count);
        }),
        ["remember_positions"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.KnownKeysWrite);
            var uid = KnownUid(context.GetArgument<string>(0));
            var keys = PluginMifareApi.ReadKeys(context.GetArgument<LuaTable>(1), maxSector: 39, maxCount: 80);
            var tag = KnownTag(context.HasArgument(2) ? context.GetArgument(2) : LuaValue.Nil, KnownCardFamily.MifareClassic);
            var library = (await OpenLibraryAsync(ct).ConfigureAwait(false)).KnownKeys;
            await library.RememberPositionsAsync(uid, keys, tag, ct).ConfigureAwait(false);
            return context.Return(keys.Count);
        }),
        ["remove_keys"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.KnownKeysWrite);
            var uid = KnownUid(context.GetArgument<string>(0));
            var keys = ReadHexKeys(context.GetArgument<LuaTable>(1), 6, 6);
            var library = (await OpenLibraryAsync(ct).ConfigureAwait(false)).KnownKeys;
            return context.Return(await library.RemoveKeysAsync(uid, keys, ct).ConfigureAwait(false));
        }),
        ["remember_password"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.KnownKeysWrite);
            var id = CardId(context.GetArgument<string>(0), context.GetArgument<string>(1));
            if (id.Family == KnownCardFamily.MifareClassic)
                throw new ArgumentException("Only Ultralight and T55xx cards hold passwords.");
            var passwordHex = context.GetArgument<string>(2);
            if (passwordHex.Length != 8) throw new ArgumentException("Passwords must contain 4 bytes.");
            var password = Convert.FromHexString(passwordHex);
            var tag = KnownTag(context.HasArgument(3) ? context.GetArgument(3) : LuaValue.Nil, id.Family);
            var library = (await OpenLibraryAsync(ct).ConfigureAwait(false)).KnownKeys;
            if (id.Family == KnownCardFamily.Ultralight)
                await library.RememberPasswordAsync(Convert.FromHexString(id.Uid), password, tag, ct).ConfigureAwait(false);
            else
                await library.RememberT55xxPasswordAsync(Convert.FromHexString(id.Uid), password, tag, ct).ConfigureAwait(false);
            return context.Return();
        }),
        ["delete"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.KnownKeysWrite);
            var id = CardId(context.GetArgument<string>(0), context.GetArgument<string>(1));
            var library = (await OpenLibraryAsync(ct).ConfigureAwait(false)).KnownKeys;
            await library.ApplyEditsAsync([], [id], ct).ConfigureAwait(false);
            return context.Return();
        }),
    };

    private static LuaTable PositionTable(IReadOnlyList<KnownMifareKey> positions)
    {
        var table = new LuaTable();
        var index = 1;
        foreach (var position in positions)
            table[index++] = new LuaTable
            {
                ["sector"] = position.Sector, ["key_type"] = position.KeyType.ToString(),
                ["key"] = Convert.ToHexString(position.Key),
            };
        return table;
    }

    private static KnownCardFamily Family(string family) => family switch
    {
        "mifareClassic" => KnownCardFamily.MifareClassic,
        "ultralight" => KnownCardFamily.Ultralight,
        "t55xx" => KnownCardFamily.T55xx,
        _ => throw new ArgumentException("Unknown known-card family."),
    };

    private static string FamilyName(KnownCardFamily family) => family switch
    {
        KnownCardFamily.MifareClassic => "mifareClassic",
        KnownCardFamily.Ultralight => "ultralight",
        KnownCardFamily.T55xx => "t55xx",
        _ => throw new ArgumentOutOfRangeException(nameof(family)),
    };

    private static KnownCardId CardId(string family, string uid) =>
        new(Family(family), Convert.ToHexString(KnownUid(uid)));

    private static byte[] KnownUid(string uid)
    {
        if (uid.Length == 0 || uid.Length % 2 != 0)
            throw new ArgumentException("Expected a non-empty hexadecimal card UID.");
        return Convert.FromHexString(uid);
    }

    private static TagSpecificType? KnownTag(LuaValue input, KnownCardFamily family)
    {
        if (input.Type == LuaValueType.Nil) return null;
        var name = input.Read<string>();
        if (!Enum.TryParse<TagSpecificType>(name, out var tag) || tag.ToString() != name || KnownCardFamilies.Of(tag) != family)
            throw new ArgumentException("Tag must be an exact tag name for the specified card family.");
        return tag;
    }
}
