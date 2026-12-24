using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Transport;
using ChameLab.Localization;

namespace ChameLab.Protocol;

/// <summary>An nrfutil application DFU package (<c>ultra-dfu-app.zip</c>): init packet + firmware image.</summary>
public sealed record DfuPackage(byte[] InitPacket, byte[] Firmware)
{
    public static DfuPackage Parse(byte[] zip)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            byte[] Read(string name)
            {
                var entry = archive.GetEntry(name) ?? throw new InvalidDataException(string.Format(Strings.Dfu_Missing, name));
                using var s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }

            using var manifest = JsonDocument.Parse(Read("manifest.json"));
            var images = manifest.RootElement.GetProperty("manifest");
            if (!images.TryGetProperty("application", out var app) || images.TryGetProperty("bootloader", out _)
                || images.TryGetProperty("softdevice", out _) || images.TryGetProperty("softdevice_bootloader", out _))
                throw new InvalidDataException(Strings.Dfu_AppOnly);
            var init = Read(app.GetProperty("dat_file").GetString()!);
            var fw = Read(app.GetProperty("bin_file").GetString()!);
            if (init.Length == 0 || fw.Length == 0) throw new InvalidDataException(Strings.Dfu_Empty);
            return new DfuPackage(init, fw);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException(string.Format(Strings.Dfu_NotPackage, ex.Message), ex);
        }
    }
}

/// <summary>Raised when the bootloader drops the link; expected right after the last object is executed.</summary>
public sealed class DfuLinkClosedException() : IOException(Strings.Dfu_LinkLost);

/// <summary>The bootloader reported a different offset or CRC after receiving an object.</summary>
public sealed class DfuChecksumException(string message) : IOException(message);

/// <summary>The bootloader explicitly rejected an operation. Transport retries cannot fix the package.</summary>
public sealed class DfuRejectedException(string message, bool canRetry) : IOException(message)
{
    public bool CanRetry => canRetry;
}

/// <summary>
/// How Secure DFU requests and image data reach the bootloader: SLIP frames over
/// USB serial, or the control point / packet characteristics over BLE.
/// </summary>
public interface IDfuChannel : IAsyncDisposable
{
    /// <summary>Largest piece of image data per <see cref="WriteDataAsync"/>.</summary>
    int MaxDataSize { get; }

    /// <summary>
    /// Data packets after which the bootloader confirms what it got, 0 for none. BLE needs it:
    /// data goes out without responses and would otherwise overrun the bootloader's buffers.
    /// </summary>
    int PacketReceiptInterval { get; }

    /// <summary>Sends a request and returns the bootloader's response (starting with 0x60).</summary>
    Task<byte[]> RequestAsync(byte[] request, CancellationToken ct);

    /// <summary>Waits for a response without sending anything (a packet receipt).</summary>
    Task<byte[]> ReceiveAsync(CancellationToken ct);

    Task WriteDataAsync(byte[] data, CancellationToken ct);

    /// <summary>Whether to recreate an unverified object after a transfer failure. May adjust <see cref="MaxDataSize"/>.</summary>
    bool TryPrepareObjectRetry(int failedAttempts, Exception error) => false;
}

/// <summary>Nordic Secure DFU (nRF5 SDK bootloader), independent of the transport.</summary>
public sealed class SecureDfu(IDfuChannel channel)
{
    public const byte OpCreate = 0x01, OpSetPrn = 0x02, OpCrc = 0x03, OpExecute = 0x04,
        OpSelect = 0x06, OpMtu = 0x07, OpWrite = 0x08, OpPing = 0x09, OpResponse = 0x60;
    private const byte ObjCommand = 0x01, ObjData = 0x02;

    /// <summary>Uploads the package; <paramref name="progress"/> gets the fraction of the image written.</summary>
    /// <returns>False if the final Execute timed out without an acknowledgement or a disconnect.</returns>
    public async Task<bool> FlashAsync(DfuPackage package, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var prn = (ushort)channel.PacketReceiptInterval;
        await RequestAsync(ct, OpSetPrn, (byte)prn, (byte)(prn >> 8));

        var maxCommand = await SelectAsync(ObjCommand, ct);
        if (package.InitPacket.Length > maxCommand) throw new InvalidDataException(Strings.Dfu_InvalidInit);
        await SendObjectAsync(ObjCommand, package.InitPacket, 0, package.InitPacket.Length, ct);
        await RequestAsync(ct, OpExecute);

        var fw = package.Firmware;
        var maxObject = await SelectAsync(ObjData, ct);
        for (var offset = 0; offset < fw.Length;)
        {
            var length = Math.Min(maxObject, fw.Length - offset);
            await SendObjectAsync(ObjData, fw, offset, length, ct);
            var last = offset + length >= fw.Length;
            try
            {
                await RequestAsync(ct, OpExecute);
            }
            // Executing the last object activates the image; the bootloader may reset before it answers.
            catch (DfuLinkClosedException) when (last) { }
            catch (TimeoutException) when (last) { return false; }
            offset += length;
            progress?.Report((double)offset / fw.Length);
        }
        return true;
    }

    private async Task<int> SelectAsync(byte type, CancellationToken ct)
    {
        var response = await RequestAsync(ct, OpSelect, type);
        if (response.Length < 12 || BitConverter.ToUInt32(response, 0) is 0 or > int.MaxValue)
            throw Unexpected(response);
        return BitConverter.ToInt32(response, 0);
    }

    private async Task SendObjectAsync(byte type, byte[] data, int offset, int length, CancellationToken ct)
    {
        byte[] create = [OpCreate, type, .. BitConverter.GetBytes((uint)length)];
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await RequestAsync(ct, create);
            try
            {
                await StreamAsync(data, offset, length, ct);
                return;
            }
            catch (Exception ex) when (ex is not DfuRejectedException && ex is (IOException or TimeoutException))
            {
                ct.ThrowIfCancellationRequested();
                if (!channel.TryPrepareObjectRetry(attempt, ex)) throw;
                // Let outstanding writes settle before recreating the object.
                await Task.Delay(300, ct);
            }
        }
    }

    /// <summary>Writes one object and checks the device's running CRC of everything sent so far.</summary>
    private async Task StreamAsync(byte[] data, int offset, int length, CancellationToken ct)
    {
        var prn = channel.PacketReceiptInterval;
        var chunk = channel.MaxDataSize;
        if (chunk <= 0) throw Unexpected([]);
        var sinceReceipt = 0;
        for (var i = 0; i < length; i += chunk)
        {
            var n = Math.Min(chunk, length - i);
            await channel.WriteDataAsync(data.AsSpan(offset + i, n).ToArray(), ct);
            if (prn > 0 && ++sinceReceipt == prn)
            {
                sinceReceipt = 0;
                Check(await channel.ReceiveAsync(ct), OpCrc);
            }
        }

        var crc = await RequestAsync(ct, OpCrc);
        if (crc.Length < 8) throw Unexpected(crc);
        uint deviceOffset = BitConverter.ToUInt32(crc, 0), deviceCrc = BitConverter.ToUInt32(crc, 4);
        var expected = Crc32(data, offset + length);
        if (deviceOffset != offset + length || deviceCrc != expected)
            throw new DfuChecksumException(string.Format(Strings.Dfu_Corrupted, deviceOffset, deviceCrc, offset + length, expected));
    }

    private async Task<byte[]> RequestAsync(CancellationToken ct, params byte[] request) =>
        Check(await channel.RequestAsync(request, ct), request[0]);

    /// <summary>Validates a response to <paramref name="op"/> and returns its payload.</summary>
    public static byte[] Check(byte[] r, byte op)
    {
        if (r.Length < 3 || r[0] != OpResponse || r[1] != op)
            throw Unexpected(r);
        if (r[2] != 0x01)
        {
            var extended = r.Length > 3 ? $"/0x{r[3]:X2}" : "";
            var message = string.Format(Strings.Dfu_Rejected, op, r[2], extended);
            var reason = r[2] == 0x0B && r.Length > 3 ? r[3] switch
            {
                0x02 or 0x03 or 0x04 => Strings.Dfu_InvalidInit,
                0x05 => Strings.Dfu_Version,
                0x06 => Strings.Dfu_Model,
                0x07 => Strings.Dfu_SoftDevice,
                0x08 or 0x0B or 0x0C => Strings.Dfu_Signature,
                0x09 or 0x0A => Strings.Dfu_Hash,
                0x0D => Strings.Dfu_Space,
                _ => null,
            } : r[2] switch
            {
                0x02 or 0x07 => Strings.Dfu_Unsupported,
                0x04 => Strings.Dfu_Resources,
                0x05 when op == OpExecute => Strings.Dfu_InvalidObject,
                0x06 => Strings.Dfu_Signature,
                _ => null,
            };
            var canRetry = r[2] is 0x08 or 0x0A || (r[2] == 0x0B && r.Length > 3 && r[3] == 0x0A);
            throw new DfuRejectedException(reason is null ? message : $"{message}\n{reason}", canRetry);
        }
        return r[3..];
    }

    internal static IOException Unexpected(byte[] response) =>
        new(string.Format(Strings.Dfu_Unexpected, Convert.ToHexString(response)));

    private static uint Crc32(byte[] data, int length)
    {
        var crc = 0xFFFFFFFF;
        for (var i = 0; i < length; i++)
        {
            crc ^= data[i];
            for (var k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }
}

/// <summary>Secure DFU over the bootloader's USB serial port: SLIP frames, as nrfutil sends them.</summary>
public sealed class SerialDfuChannel : IDfuChannel
{
    private const byte SlipEnd = 0xC0, SlipEsc = 0xDB, SlipEscEnd = 0xDC, SlipEscEsc = 0xDD;
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(10);

    private readonly ITransport _transport;
    private readonly byte[] _readBuffer = new byte[256];
    private int _readPos, _readLen;

    private SerialDfuChannel(ITransport transport) => _transport = transport;

    public int MaxDataSize { get; private set; }

    // Every request waits for its answer, which keeps serial in step without receipts.
    public int PacketReceiptInterval => 0;

    /// <summary>Opens <paramref name="transport"/> and asks the bootloader for its frame size.</summary>
    public static async Task<SerialDfuChannel> OpenAsync(ITransport transport, CancellationToken ct)
    {
        await transport.ConnectAsync(ct);
        var channel = new SerialDfuChannel(transport);
        try
        {
            await Task.Delay(200, ct);
            SecureDfu.Check(await channel.RequestAsync([SecureDfu.OpPing, 0x01], ct), SecureDfu.OpPing);
            var response = SecureDfu.Check(await channel.RequestAsync([SecureDfu.OpMtu], ct), SecureDfu.OpMtu);
            if (response.Length < 2) throw SecureDfu.Unexpected(response);
            var mtu = BitConverter.ToUInt16(response, 0);
            // Every byte may need SLIP escaping, and the opcode rides along.
            channel.MaxDataSize = (mtu - 1) / 2 - 1;
            if (channel.MaxDataSize <= 0) throw SecureDfu.Unexpected(response);
            return channel;
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    public async Task<byte[]> RequestAsync(byte[] request, CancellationToken ct)
    {
        await SendAsync(request, ct);
        return await ReceiveAsync(ct);
    }

    public Task WriteDataAsync(byte[] data, CancellationToken ct) => SendAsync([SecureDfu.OpWrite, .. data], ct);

    private Task SendAsync(byte[] payload, CancellationToken ct)
    {
        var o = new List<byte>(payload.Length * 2 + 1);
        foreach (var b in payload)
        {
            if (b == SlipEnd) { o.Add(SlipEsc); o.Add(SlipEscEnd); }
            else if (b == SlipEsc) { o.Add(SlipEsc); o.Add(SlipEscEsc); }
            else o.Add(b);
        }
        o.Add(SlipEnd);
        return _transport.WriteAsync(o.ToArray(), ct);
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + ResponseTimeout;
        var frame = new List<byte>();
        var escaped = false;
        while (true)
        {
            if (_readPos == _readLen)
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException(Strings.Dfu_Stopped);
                try
                {
                    _readLen = await _transport.ReadAsync(_readBuffer, ct);
                }
                catch (IOException ex) when (ex is not DfuLinkClosedException)
                {
                    // The transport noticed the device went away (the bootloader reset).
                    throw new DfuLinkClosedException();
                }
                _readPos = 0;
                continue;
            }
            var b = _readBuffer[_readPos++];
            if (b == SlipEnd)
            {
                if (frame.Count > 0) return frame.ToArray();
            }
            else if (escaped)
            {
                frame.Add(b == SlipEscEnd ? SlipEnd : SlipEsc);
                escaped = false;
            }
            else if (b == SlipEsc) escaped = true;
            else frame.Add(b);
        }
    }

    public ValueTask DisposeAsync() => _transport.DisposeAsync();
}
