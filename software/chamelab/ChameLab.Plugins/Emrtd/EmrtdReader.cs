using System.Security.Cryptography;
using ChameLab.Protocol;
using static ChameLab.Plugins.EmrtdTlv;

namespace ChameLab.Plugins;

internal enum EmrtdProtocol { Auto, Bac, Pace }

internal sealed partial class EmrtdReader(Iso14443Session session, CancellationToken ct)
{
    private static readonly byte[] Application = Convert.FromHexString("A0000002471001");
    private EmrtdCipher? _cipher;

    public async Task<EmrtdDocument> ReadAsync(EmrtdAccess? access, EmrtdProtocol protocol = EmrtdProtocol.Auto,
        bool portrait = true, bool dump = false)
    {
        var files = new Dictionary<string, byte[]>();
        var authentication = "Open";
        if (protocol != EmrtdProtocol.Bac)
        {
            var cardAccess = await ReadFileAsync(0x011c, optional: true).ConfigureAwait(false);
            if (cardAccess != null) files["EF_CardAccess"] = cardAccess;
            var pace = cardAccess == null ? null : SelectPace(cardAccess);
            if (pace is not null && access is not null)
            {
                _cipher = await AuthenticatePaceAsync(pace, access).ConfigureAwait(false);
                authentication = "PACE";
            }
            else if (protocol == EmrtdProtocol.Pace || access?.Reference == 2)
                throw new NotSupportedException("The document does not offer a supported PACE ECDH-GM protocol.");
        }

        await CommandAsync(0xa4, 4, 0x0c, Application).ConfigureAwait(false);
        if (_cipher is null && access != null)
        {
            _cipher = await AuthenticateBacAsync(access).ConfigureAwait(false);
            authentication = "BAC";
        }

        files["EF_DG1"] = await ReadFileAsync(0x0101).ConfigureAwait(false) ?? throw Invalid();
        if (portrait || dump)
        {
            var face = await ReadFileAsync(0x0102, optional: true).ConfigureAwait(false);
            if (face != null) files["EF_DG2"] = face;
        }
        var sod = await ReadFileAsync(0x011d, optional: true).ConfigureAwait(false);
        if (sod != null) files["EF_SOD"] = sod;
        if (dump) await ReadAdditionalFilesAsync(files).ConfigureAwait(false);
        return EmrtdDocument.Parse(authentication, files);
    }

    private async Task<EmrtdCipher> AuthenticateBacAsync(EmrtdAccess access)
    {
        var keys = new EmrtdCipher(1, access.Password[..16]);
        var chip = await CommandAsync(0x84, 0, 0, [], 8).ConfigureAwait(false);
        if (chip.Length != 8) throw Invalid();
        var reader = RandomNumberGenerator.GetBytes(8);
        var secret = RandomNumberGenerator.GetBytes(16);
        var encrypted = keys.ExchangeChallenge([.. reader, .. chip, .. secret]);
        var answer = await CommandAsync(0x82, 0, 0, [.. encrypted, .. keys.Mac(encrypted)], 40).ConfigureAwait(false);
        if (answer.Length != 40) throw Invalid();
        keys.Verify(answer[..32], answer.AsSpan(32));
        var plain = keys.DecryptChallenge(answer[..32]);
        if (!plain.AsSpan(0, 8).SequenceEqual(chip) || !plain.AsSpan(8, 8).SequenceEqual(reader))
            throw new InvalidDataException("The document returned an incorrect BAC challenge.");
        for (var i = 0; i < secret.Length; i++) secret[i] ^= plain[16 + i];
        var cipher = new EmrtdCipher(1, secret);
        cipher.StartBac(chip, reader);
        return cipher;
    }

    private async Task<byte[]> CommandAsync(byte ins, byte p1, byte p2, byte[] data, int length = 0, byte cla = 0)
    {
        var (result, status) = await ExchangeAsync([cla, ins, p1, p2], data, length).ConfigureAwait(false);
        if (status != 0x9000) throw StatusError(status);
        return result;
    }

    private async Task<(byte[] Data, int Status)> ExchangeAsync(byte[] header, byte[] data, int length)
    {
        byte[] command;
        if (_cipher != null) command = _cipher.Protect(header, data, checked((byte)length));
        else
        {
            command = data.Length == 0 ? header : [.. header, checked((byte)data.Length), .. data];
            if (length != 0) command = [.. command, (byte)length];
        }
        var response = await session.ExchangeApduAsync(command, ct: ct).ConfigureAwait(false);
        if (response.Length < 2) throw Invalid();
        var status = response[^2] << 8 | response[^1];
        if (_cipher == null || status != 0x9000) return (response[..^2], status);
        return _cipher.Unprotect(response[..^2]);
    }

    private static IOException StatusError(int status) => new(status is 0x6300 or 0x6982 || (status & 0xfff0) == 0x63c0
        ? $"eMRTD access denied ({status:X4}). Check the MRZ or CAN."
        : $"eMRTD command failed ({status:X4}).");

    private async Task<byte[]?> ReadFileAsync(int id, bool optional = false)
    {
        var (_, status) = await ExchangeAsync([0, 0xa4, 2, 0x0c], [(byte)(id >> 8), (byte)id], 0).ConfigureAwait(false);
        if (optional && status is 0x6a82 or 0x6a86 or 0x6982 or 0x6985 or 0x6986) return null;
        if (status != 0x9000) throw StatusError(status);

        var size = 5;
        var maxChunk = 0xdf;
        using var file = new MemoryStream();
        while (file.Length < size)
        {
            var offset = (int)file.Length;
            var count = Math.Min(size - offset, maxChunk);
            var extended = offset >= 0x8000;
            if (!extended) count = Math.Min(count, 0x8000 - offset);
            byte[] header = extended ? [0, 0xb1, 0, 0] : [0, 0xb0, (byte)(offset >> 8), (byte)offset];
            byte[] data = [];
            if (extended)
            {
                byte[] position = [(byte)(offset >> 16), (byte)(offset >> 8), (byte)offset];
                data = Encode(0x54, offset > 0xffff ? position : position[1..]);
            }
            var expected = extended ? count + (count < 128 ? 2 : 3) : count;
            var (chunk, sw) = await ExchangeAsync(header, data, expected).ConfigureAwait(false);
            var corrected = sw & 255;
            if ((sw >> 8) == 0x6c && corrected > 3 && corrected < expected)
            {
                maxChunk = extended ? corrected - 3 : corrected;
                continue;
            }
            if (optional && offset == 0 && sw is 0x6982 or 0x6985 or 0x6986) return null;
            if (sw != 0x9000 && sw != 0x6282) throw StatusError(sw);
            if (extended) chunk = Parse(chunk, 0x53).Value.ToArray();
            if (chunk.Length == 0 || chunk.Length > count) throw Invalid();
            file.Write(chunk);
            if (offset < 5)
            {
                if (file.Length < 5 && sw != 0x6282) continue;
                var headerBytes = Header(file.GetBuffer().AsSpan(0, (int)file.Length), out _, out var payload);
                size = headerBytes + payload;
                if (size > PluginImage.MaxBytes || size < file.Length) throw Invalid();
                file.Capacity = size;
            }
            if (sw == 0x6282 && file.Length < size) throw Invalid();
        }
        return file.ToArray();
    }

    private async Task ReadAdditionalFilesAsync(Dictionary<string, byte[]> files)
    {
        var com = await ReadFileAsync(0x011e, optional: true).ConfigureAwait(false);
        if (com != null) files["EF_COM"] = com;
        var tags = com == null ? default : Parse(com, 0x60).Child(0x5c).Value;
        for (var group = 5; group <= 16; group++)
        {
            if (com != null && !tags.Span.Contains((byte)(0x60 + group))) continue;
            var data = await ReadFileAsync(0x0100 + group, optional: true).ConfigureAwait(false);
            if (data != null) files["EF_DG" + group] = data;
        }
    }
}
