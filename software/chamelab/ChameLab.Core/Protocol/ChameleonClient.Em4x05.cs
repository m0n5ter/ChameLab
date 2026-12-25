using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;

namespace ChameLab.Protocol;

public enum Em4x05PasswordMode : byte { Keep, Clear, Set }

public sealed partial class ChameleonClient
{
    private bool _em4x05Extension;

    public async Task RequireEm4x05ExtensionAsync(CancellationToken ct = default)
    {
        if (_em4x05Extension) return;
        var frame = await conn.SendAsync(Command.Em4x05Scan, [1], timeoutMs: 5000, ct: ct);
        if (frame.Status != Status.LfTagOk || frame.Data.Length != 1 || frame.Data[0] != 1)
            throw new InvalidOperationException(Strings.Device_Em4305UpdateFirmware);
        _em4x05Extension = true;
    }

    /// <summary>Checks the tag's LOGIN acknowledgement without changing EEPROM.</summary>
    public async Task<bool> CheckEm4x05PasswordAsync(byte[] password, CancellationToken ct = default)
    {
        if (password.Length != 4) throw new ArgumentException(Strings.Common_Password4Bytes);
        await RequireEm4x05ExtensionAsync(ct);
        var frame = await conn.SendAsync(Command.Em4x05Scan, [1, .. password], timeoutMs: 5000, ct: ct);
        if (frame.Status != Status.LfTagOk || frame.Data.Length != 1)
            throw new ChameleonException(frame.Status.Describe(), frame.Status);
        return frame.Data[0] == 1;
    }

    public async Task<uint> ReadEm4x05WordAsync(byte block, byte[]? password = null, CancellationToken ct = default)
    {
        if (block > 15 || block == 2) throw new ArgumentOutOfRangeException(nameof(block));
        if (password is { Length: not 4 }) throw new ArgumentException(Strings.Common_Password4Bytes);
        var frame = await conn.SendAsync(Command.Em4x05ReadWord,
            password is null ? [block] : [block, .. password], timeoutMs: 5000, ct: ct);
        if (frame.Status != Status.LfTagOk) throw new ChameleonException(frame.Status.Describe(), frame.Status);
        if (frame.Data.Length != 4) throw new InvalidOperationException(Strings.Device_Em4305NotVerified);
        return BinaryPrimitives.ReadUInt32BigEndian(frame.Data);
    }

    public async Task WriteEm4x05WordAsync(byte block, uint word, byte[]? password = null, CancellationToken ct = default)
    {
        if (block is < 2 or > 13) throw new ArgumentOutOfRangeException(nameof(block));
        if (password is { Length: not 4 }) throw new ArgumentException(Strings.Common_Password4Bytes);
        await RequireEm4x05ExtensionAsync(ct);
        var data = new byte[password is null ? 5 : 9];
        data[0] = block;
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(1), word);
        password?.CopyTo(data, 5);
        var frame = await conn.SendAsync(Command.Em4x05WriteWord, data, timeoutMs: 5000, ct: ct);
        if (frame.Status != Status.LfTagOk) throw new ChameleonException(frame.Status.Describe(), frame.Status);
    }

    public Task SetEm4x05PasswordAsync(byte[] password, byte[]? newPassword, CancellationToken ct = default) =>
        conn.RunExclusiveAsync(() => SetEm4x05PasswordCoreAsync(password, newPassword, ct), ct);

    private async Task SetEm4x05PasswordCoreAsync(byte[] password, byte[]? newPassword, CancellationToken ct)
    {
        if (password.Length != 4 || newPassword is { Length: not 4 }) throw new ArgumentException(Strings.Common_Password4Bytes);
        await SetDeviceModeAsync(DeviceMode.Reader, ct);
        await RequireEm4x05ExtensionAsync(ct);
        if (!await CheckEm4x05PasswordAsync(password, ct)) throw new InvalidOperationException(Strings.Tools_T55xxNoMatch);
        var config = await ReadEm4x05WordAsync(4, password, ct);
        ct.ThrowIfCancellationRequested();
        // Finish password/configuration changes even when cancellation arrives after EEPROM is modified.
        if (newPassword is not null)
        {
            await WriteEm4x05WordAsync(2, BinaryPrimitives.ReadUInt32BigEndian(newPassword), password);
            if (!await CheckEm4x05PasswordAsync(newPassword)) throw new InvalidOperationException(Strings.Device_Em4305NotVerified);
            password = newPassword;
            config |= 1u << 20;
        }
        else config &= ~0x00140000u;
        await WriteEm4x05WordAsync(4, config, password);
        if (await ReadEm4x05WordAsync(4, password) != config) throw new InvalidOperationException(Strings.Device_Em4305NotVerified);
    }

    /// <summary>The firmware verifies all data, the public frame, and the final password/configuration.</summary>
    public async Task WriteEm4x05Async(byte[] id, byte[]? password = null,
        Em4x05PasswordMode mode = Em4x05PasswordMode.Keep, byte[]? newPassword = null, CancellationToken ct = default)
    {
        if (id.Length is not (5 or 13)) throw new ArgumentException(Strings.Device_Em4305IdLength);
        if (password is { Length: not 4 } || newPassword is { Length: not 4 })
            throw new ArgumentException(Strings.Common_Password4Bytes);
        if (mode is < Em4x05PasswordMode.Keep or > Em4x05PasswordMode.Set ||
            mode == Em4x05PasswordMode.Set && (password is null || newPassword is null))
            throw new ArgumentException(Strings.Common_Password4Bytes);
        await SetDeviceModeAsync(DeviceMode.Reader, ct);
        await RequireEm4x05ExtensionAsync(ct);
        var flags = (byte)((byte)mode | (password is null ? 0 : 0x10));
        byte[] data = [(byte)id.Length, .. id, flags, .. password ?? new byte[4], .. newPassword ?? new byte[4]];
        // Drain a started write even if the caller cancels: EEPROM/password changes finish as one operation.
        ct.ThrowIfCancellationRequested();
        var frame = await SendChameLabAsync(Command.Em410xWriteToEm4x05, data, timeoutMs: 10000, ct: CancellationToken.None);
        if (frame.Status != Status.LfTagOk)
            throw new ChameleonException(string.Format(Strings.Device_Em4305WriteFailed,
                mode == Em4x05PasswordMode.Set
                    ? string.Format(Strings.Device_Em4305CheckPasswords, Convert.ToHexString(password!), Convert.ToHexString(newPassword!))
                    : frame.Status.Describe()), frame.Status);
    }
}
