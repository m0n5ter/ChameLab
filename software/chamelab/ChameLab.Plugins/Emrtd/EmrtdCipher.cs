using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace ChameLab.Plugins;

// ICAO 9303 part 11. Suite 1 uses two-key 3DES, suites 2-4 use AES-128/192/256.
internal sealed class EmrtdCipher(int suite, byte[] seed)
{
    private readonly KeyParameter _encryption = Derive(suite, seed, 1);
    private readonly KeyParameter _authentication = Derive(suite, seed, 2);
    private readonly byte[] _counter = new byte[suite == 1 ? 8 : 16];

    public static KeyParameter Derive(int suite, byte[] seed, byte purpose)
    {
        var hash = DigestUtilities.CalculateDigest(suite <= 2 ? "SHA-1" : "SHA-256", [.. seed, 0, 0, 0, purpose]);
        var key = hash[..(suite <= 2 ? 16 : suite == 3 ? 24 : 32)];
        if (suite == 1) DesParameters.SetOddParity(key);
        return new KeyParameter(key);
    }

    public static byte[] Crypt(int suite, KeyParameter key, byte[] input, bool encrypt, byte[]? iv = null)
    {
        var cipher = new CbcBlockCipher(suite == 1 ? new DesEdeEngine() : new AesEngine());
        var block = cipher.GetBlockSize();
        if (input.Length == 0 || input.Length % block != 0) throw EmrtdTlv.Invalid();
        cipher.Init(encrypt, new ParametersWithIV(key, iv ?? new byte[block]));
        var output = new byte[input.Length];
        for (var i = 0; i < input.Length; i += block) cipher.ProcessBlock(input, i, output, i);
        return output;
    }

    private byte[] Pad(byte[] input)
    {
        var block = _counter.Length;
        var result = new byte[(input.Length / block + 1) * block];
        input.CopyTo(result, 0);
        result[input.Length] = 0x80;
        return result;
    }

    public byte[] Mac(byte[] input)
    {
        IMac mac = suite == 1 ? new ISO9797Alg3Mac(new DesEngine()) : new CMac(new AesEngine());
        mac.Init(_authentication);
        var data = suite == 1 ? Pad(input) : input;
        mac.BlockUpdate(data, 0, data.Length);
        var result = new byte[mac.GetMacSize()];
        mac.DoFinal(result, 0);
        return result[..8];
    }

    public void Verify(byte[] input, ReadOnlySpan<byte> expected)
    {
        if (!CryptographicOperations.FixedTimeEquals(Mac(input), expected))
            throw new InvalidDataException("eMRTD authentication or message integrity check failed.");
    }

    public byte[] ExchangeChallenge(byte[] challenge) => Crypt(suite, _encryption, challenge, true);
    public byte[] DecryptChallenge(byte[] response) => Crypt(suite, _encryption, response, false);

    public void StartBac(byte[] chipNonce, byte[] readerNonce)
    {
        chipNonce.AsSpan(4).CopyTo(_counter);
        readerNonce.AsSpan(4).CopyTo(_counter.AsSpan(4));
    }

    private void Increment()
    {
        for (var i = _counter.Length - 1; i >= 0; i--)
            if (++_counter[i] != 0) break;
    }

    private byte[] Transform(byte[] data, bool encrypt)
    {
        var iv = suite == 1 ? null : Crypt(suite, _encryption, _counter, true);
        return Crypt(suite, _encryption, data, encrypt, iv);
    }

    public byte[] Protect(byte[] header, byte[] data, byte expected)
    {
        Increment();
        header[0] |= 0x0c;
        byte[] objects = [];
        if (data.Length > 0)
        {
            var encrypted = Transform(Pad(data), true);
            objects = (header[1] & 1) == 0
                ? EmrtdTlv.Encode(0x87, [1, .. encrypted])
                : EmrtdTlv.Encode(0x85, encrypted);
        }
        if (expected != 0) objects = [.. objects, 0x97, 1, expected];
        var mac = MessageMac([.. _counter, .. Pad(header), .. objects]);
        return [.. header, checked((byte)(objects.Length + 10)), .. objects, 0x8e, 8, .. mac, 0];
    }

    public (byte[] Data, int Status) Unprotect(byte[] response)
    {
        Increment();
        ReadOnlyMemory<byte> rest = response;
        var item = EmrtdTlv.Take(ref rest);
        ReadOnlyMemory<byte> encrypted = default;
        if (item.Tag is 0x87 or 0x85)
        {
            encrypted = item.Value;
            if (item.Tag == 0x87)
            {
                if (encrypted.IsEmpty || encrypted.Span[0] != 1) throw EmrtdTlv.Invalid();
                encrypted = encrypted[1..];
            }
            if (encrypted.IsEmpty) throw EmrtdTlv.Invalid();
            item = EmrtdTlv.Take(ref rest);
        }
        if (item.Tag != 0x99 || item.Value.Length != 2) throw EmrtdTlv.Invalid();
        var authenticated = response[..(response.Length - rest.Length)];
        var expected = EmrtdTlv.Parse(rest, 0x8e).Value.Span;
        if (!CryptographicOperations.FixedTimeEquals(MessageMac([.. _counter, .. authenticated]), expected))
            throw new InvalidDataException("eMRTD message integrity check failed.");
        var status = (item.Value.Span[0] << 8) | item.Value.Span[1];
        if (encrypted.IsEmpty) return ([], status);
        var plain = Transform(encrypted.ToArray(), false);
        var end = plain.Length - 1;
        while (end >= 0 && plain[end] == 0) end--;
        if (end < 0 || plain[end] != 0x80 || plain.Length - end > _counter.Length) throw EmrtdTlv.Invalid();
        return (plain[..end], status);
    }

    // Secure messaging always pads the input, including for AES-CMAC. PACE tokens use plain CMAC.
    private byte[] MessageMac(byte[] input) => Mac(suite == 1 ? input : Pad(input));
}
