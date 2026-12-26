using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Services;

public sealed record Em4x05PasswordResult(uint Uid, byte[]? Key, byte[]? NewKey, LfScanResult? Original = null);

/// <summary>Dictionary checks use LOGIN responses, without writing probe IDs or passwords.</summary>
public static class Em4x05PasswordRecovery
{
    public static async Task<Em4x05PasswordResult> WriteAsync(ChameleonClient client, byte[] id,
        IEnumerable<byte[]> passwords, Em4x05PasswordMode mode, byte[]? newKey = null,
        Action<int, int>? progress = null, Action<byte[]?>? keyFound = null, CancellationToken ct = default,
        Action<LfScanResult>? originalRead = null, Func<LfScanResult, Task<byte[]?>>? knownPasswordAsync = null)
    {
        Em4x05PasswordResult result = null!;
        await client.Connection.RunExclusiveAsync(async () =>
            result = await RunAsync(client, id, passwords, mode, newKey, progress, keyFound, ct, originalRead, knownPasswordAsync), ct);
        return result;
    }

    private static async Task<Em4x05PasswordResult> RunAsync(ChameleonClient client, byte[] id,
        IEnumerable<byte[]> passwords, Em4x05PasswordMode mode, byte[]? newKey = null,
        Action<int, int>? progress = null, Action<byte[]?>? keyFound = null, CancellationToken ct = default,
        Action<LfScanResult>? originalRead = null, Func<LfScanResult, Task<byte[]?>>? knownPasswordAsync = null)
    {
        var keys = passwords.Select(k => (byte[])k.Clone()).DistinctBy(Convert.ToHexString).ToArray();
        if (keys.Any(k => k.Length != 4) || newKey is { Length: not 4 })
            throw new ArgumentException(Strings.Common_Password4Bytes);
        if (mode == Em4x05PasswordMode.Set && newKey is null) throw new ArgumentNullException(nameof(newKey));
        var deviceMode = await client.GetDeviceModeAsync(ct);
        try
        {
            await client.SetDeviceModeAsync(DeviceMode.Reader, ct);
            await client.RequireEm4x05ExtensionAsync(ct);
            LfScanResult? original = null;
            try
            {
                var scanned = await client.Em410xScanAsync(ct);
                original = new(scanned.Type, scanned.Id);
            }
            catch (ChameleonException ex) when (ex.Status is Status.LfTagNoFound or Status.InvalidCmd or Status.NotImplemented) { }
            if (original is not null)
            {
                originalRead?.Invoke(original);
                if (knownPasswordAsync is not null && await knownPasswordAsync(original).ConfigureAwait(false) is { Length: 4 } known)
                    keys = keys.Prepend((byte[])known.Clone()).DistinctBy(Convert.ToHexString).ToArray();
            }
            var uid = await client.ReadEm4x05WordAsync(1, ct: ct);
            uint? config = null;
            try { config = await client.ReadEm4x05WordAsync(4, ct: ct); }
            catch (ChameleonException ex) when (ex.Status is Status.LfTagNoFound or Status.LfTagLoginRequired) { }
            byte[]? matched = null;
            progress?.Invoke(0, keys.Length);
            if (mode == Em4x05PasswordMode.Set || config is null || (config.Value & 0x00140000) != 0)
            {
                for (var i = 0; i < keys.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    // A lost/replaced tag must not turn into thousands of failed dictionary checks.
                    if (await client.ReadEm4x05WordAsync(1, ct: ct) != uid)
                        throw new InvalidOperationException(Strings.Device_Em4305TagChanged);
                    var ok = await client.CheckEm4x05PasswordAsync(keys[i], ct);
                    progress?.Invoke(i + 1, keys.Length);
                    if (!ok) continue;
                    matched = keys[i];
                    break;
                }
                if (matched is null) throw new InvalidOperationException(Strings.Tools_T55xxNoMatch);
                config = await client.ReadEm4x05WordAsync(4, matched, ct);
            }
            keyFound?.Invoke(matched);
            ct.ThrowIfCancellationRequested();
            if (await client.ReadEm4x05WordAsync(1, ct: ct) != uid)
                throw new InvalidOperationException(Strings.Device_Em4305TagChanged);
            await client.WriteEm4x05Async(id, matched, mode, newKey, ct);
            return new(uid, matched, mode == Em4x05PasswordMode.Set ? newKey :
                mode == Em4x05PasswordMode.Clear || (config!.Value & 0x00140000) == 0 ? null : matched, original);
        }
        finally
        {
            if (deviceMode != DeviceMode.Reader) await client.SetDeviceModeAsync(deviceMode);
        }
    }
}
