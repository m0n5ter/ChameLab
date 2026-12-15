using ChameLab.Protocol;
using Lua;

namespace ChameLab.Plugins;

internal sealed partial class PluginMifareApi
{
    private async ValueTask<int> ReadBlockAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        var block = Integer(context.GetArgument<double>(0), 0, 63, "Block");
        var keyType = context.GetArgument<string>(1) switch
        {
            "A" => MfKeyType.A,
            "B" => MfKeyType.B,
            _ => throw new ArgumentException("Key type must be A or B."),
        };
        var hex = context.GetArgument<string>(2);
        if (hex.Length != 12) throw new ArgumentException("A MIFARE key must contain 12 hexadecimal digits.");
        var key = Convert.FromHexString(hex);
        var client = device(PluginPermissions.DeviceRead);
        var mode = await client.GetDeviceModeAsync(ct).ConfigureAwait(false);
        var switchMode = mode != DeviceMode.Reader;
        if (switchMode) demand(PluginPermissions.DeviceWrite);
        if (_session is not null) throw new InvalidOperationException("Read a physical card in a separate invocation from nonce capture.");
        var completed = false;
        try
        {
            if (switchMode) await client.SetDeviceModeAsync(DeviceMode.Reader, ct).ConfigureAwait(false);
            var tags = await client.Hf14aScanAsync(ct).ConfigureAwait(false);
            if (tags.Count != 1 || tags[0].Sak is not (0x08 or 0x88 or 0x28))
                throw new InvalidOperationException("Present one MIFARE Classic 1K card and keep it on the antenna.");
            var data = await client.Mf1ReadBlockAsync(block, keyType, key, ct).ConfigureAwait(false);
            if (data.Length != 16) throw new IOException("The device returned an incomplete MIFARE block.");
            completed = true;
            return context.Return(new LuaTable
            {
                ["uid"] = tags[0].UidHex, ["block"] = block, ["sector"] = block / 4,
                ["key_type"] = keyType.ToString(), ["hex"] = Convert.ToHexString(data),
            });
        }
        finally
        {
            if (switchMode)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await client.SetDeviceModeAsync(mode, cleanup.Token).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    if (completed) throw new IOException("Could not restore the previous device mode.", ex);
                    log("Could not restore the previous device mode: " + ex.Message);
                }
            }
        }
    }

    private async ValueTask<int> Read1KAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        var supplied = ReadKeys(context.GetArgument<LuaTable>(0));
        if (supplied.Count != 16 || supplied.Select(k => k.Sector).Distinct().Count() != 16)
            throw new ArgumentException("Supply exactly one known key for each MIFARE Classic 1K sector (0-15).");
        var keys = supplied.OrderBy(k => k.Sector).ToArray();
        var client = device(PluginPermissions.DeviceRead);
        var mode = await client.GetDeviceModeAsync(ct).ConfigureAwait(false);
        var switchMode = mode != DeviceMode.Reader;
        if (switchMode) demand(PluginPermissions.DeviceWrite);
        if (_session is not null) throw new InvalidOperationException("Read a physical card in a separate invocation from nonce capture.");
        var completed = false;
        try
        {
            if (switchMode) await client.SetDeviceModeAsync(DeviceMode.Reader, ct).ConfigureAwait(false);
            byte[]? uid = null;
            string atqa = "";
            string sak = "";
            var blocks = new LuaTable();
            using var dump = new MemoryStream(1024);
            var readCount = 0;
            for (var sector = 0; sector < 16; sector++)
            {
                var tags = await client.Hf14aScanAsync(ct).ConfigureAwait(false);
                if (tags.Count != 1 || tags[0].Sak is not (0x08 or 0x88 or 0x28))
                    throw new InvalidOperationException("Present one MIFARE Classic 1K card and keep it on the antenna.");
                var tag = tags[0];
                uid ??= tag.Uid;
                if (!uid.AsSpan().SequenceEqual(tag.Uid)) throw new IOException("The card changed during reading. Run again with one card.");
                atqa = tag.AtqaHex;
                sak = tag.SakHex;
                var key = keys[sector];
                for (var block = sector * 4; block < sector * 4 + 4; block++)
                {
                    var row = new LuaTable { ["block"] = block, ["sector"] = sector };
                    try
                    {
                        var data = await client.Mf1ReadBlockAsync(block, key.KeyType, key.Key, ct).ConfigureAwait(false);
                        if (data.Length != 16) throw new IOException("The device returned an incomplete MIFARE block.");
                        row["read"] = true;
                        row["hex"] = Convert.ToHexString(data);
                        dump.Write(data);
                        readCount++;
                    }
                    catch (ChameleonException ex) when (ex.Status == Status.MfErrAuth)
                    {
                        row["read"] = false;
                        row["error"] = "Authentication or read access denied for the supplied key.";
                    }
                    blocks[block + 1] = row;
                    UploadProgress?.Invoke(new(block + 1, 64, readCount));
                }
            }
            var result = new LuaTable
            {
                ["uid"] = Convert.ToHexString(uid!), ["atqa"] = atqa, ["sak"] = sak,
                ["blocks"] = blocks, ["blocks_read"] = readCount, ["complete"] = readCount == 64,
                ["note"] = "Sector trailer key fields contain the bytes returned by the card, including masked key fields.",
            };
            if (readCount == 64) result["dump_hex"] = Convert.ToHexString(dump.ToArray());
            completed = true;
            return context.Return(result);
        }
        finally
        {
            if (switchMode)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await client.SetDeviceModeAsync(mode, cleanup.Token).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    if (completed) throw new IOException("Could not restore the previous device mode.", ex);
                    log("Could not restore the previous device mode: " + ex.Message);
                }
            }
        }
    }
}
