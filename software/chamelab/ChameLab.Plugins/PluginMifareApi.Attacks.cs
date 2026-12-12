using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using Lua;

namespace ChameLab.Plugins;

internal sealed partial class PluginMifareApi
{
    private async ValueTask<int> AttackAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        demand(PluginPermissions.DeviceRecovery);
        demand(PluginPermissions.DeviceWrite);
        var client = device(PluginPermissions.DeviceRead);
        if (_session is not null) throw new InvalidOperationException("Run reader attacks in a separate invocation from nonce capture.");
        var options = context.GetArgument<LuaTable>(0);
        var method = options["method"].Read<string>();
        var methods = new Dictionary<string, MifareRecoveryMethod>
        {
            ["darkside"] = MifareRecoveryMethod.Darkside, ["nested"] = MifareRecoveryMethod.Nested,
            ["static-nested"] = MifareRecoveryMethod.StaticNested, ["hardnested"] = MifareRecoveryMethod.Hardnested,
            ["static-encrypted"] = MifareRecoveryMethod.StaticEncryptedNested,
        };
        if (method != "auto" && !methods.ContainsKey(method)) throw new ArgumentException("Unknown recovery method.");
        var seed = options["seed"].Type == LuaValueType.Nil ? [] : ReadKeys(options["seed"].Read<LuaTable>());
        var mode = await client.GetDeviceModeAsync(ct).ConfigureAwait(false);
        var completed = false;
        try
        {
            await client.SetDeviceModeAsync(DeviceMode.Reader, ct).ConfigureAwait(false);
            var tags = await client.Hf14aScanAsync(ct).ConfigureAwait(false);
            if (tags.Count != 1 || tags[0].Sak is not (0x08 or 0x88 or 0x28))
                throw new InvalidOperationException("Present one MIFARE Classic 1K card.");
            var tag = tags[0];
            var dump = new MifareDump(MifareClassicType.Classic1K, tag.Uid, tag.Atqa, tag.Sak);
            foreach (var key in seed)
            {
                if (!await client.Mf1AuthAsync(MifareClassic.SectorTrailerBlock(key.Sector), key.KeyType, key.Key, ct).ConfigureAwait(false))
                    throw new InvalidOperationException("The supplied seed key did not authenticate.");
                (key.KeyType == MfKeyType.A ? dump.KeyA : dump.KeyB)[key.Sector] = key.Key;
            }
            var recovery = new MifareKeyRecovery(client, AppServices.Hardnested, keyRecovery: host.KeyRecovery);
            var updates = new AttackProgress(p =>
            {
                RecoveryProgress?.Invoke(p);
                if (p.Mark == KeyMark.Found) log(p.Status);
            });
            if (method == "auto")
                await recovery.RecoverAutomaticallyAsync(dump, MifareClassic.DefaultKeys, updates, ct, useKnownUidKeys: false).ConfigureAwait(false);
            else
                await recovery.RecoverAsync(dump, methods[method], updates, ct).ConfigureAwait(false);
            var keys = new LuaTable();
            var index = 1;
            for (var sector = 0; sector < dump.SectorCount; sector++)
            {
                Add(dump.KeyA[sector], "A");
                Add(dump.KeyB[sector], "B");
                void Add(byte[]? key, string type)
                {
                    if (key is null) return;
                    keys[index++] = new LuaTable { ["sector"] = sector, ["key_type"] = type, ["key"] = Convert.ToHexString(key) };
                }
            }
            completed = true;
            return context.Return(new LuaTable { ["uid"] = Convert.ToHexString(tag.Uid), ["keys"] = keys,
                ["key_count"] = index - 1, ["complete"] = index == 33 });
        }
        finally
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

    private sealed class AttackProgress(Action<KeyRecoveryProgress> report) : IProgress<KeyRecoveryProgress>
    {
        public void Report(KeyRecoveryProgress value) => report(value);
    }
}
