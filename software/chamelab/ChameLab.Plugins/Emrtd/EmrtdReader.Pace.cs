using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC;
using Org.BouncyCastle.Security;
using static ChameLab.Plugins.EmrtdTlv;

namespace ChameLab.Plugins;

internal sealed partial class EmrtdReader
{
    private sealed record PaceInfo(byte[] Oid, byte Parameter, X9ECParameters Curve);

    private static PaceInfo? SelectPace(byte[] cardAccess)
    {
        var entries = Parse(cardAccess, 0x31).Value;
        PaceInfo? best = null;
        while (!entries.IsEmpty)
        {
            var entry = Take(ref entries);
            if (entry.Tag != 0x30) throw Invalid();
            var fields = entry.Value;
            var oid = Take(ref fields);
            if (oid.Tag != 6 || oid.Value.Length != 10 ||
                !oid.Value.Span[..9].SequenceEqual(Convert.FromHexString("04007F000702020402"))) continue;
            var suite = oid.Value.Span[9];
            if (suite is < 1 or > 4 || best != null && best.Oid[9] >= suite) continue;
            var version = Take(ref fields);
            if (version.Tag != 2 || !version.Value.Span.SequenceEqual(new byte[] { 2 }) || fields.IsEmpty) continue;
            var parameter = Take(ref fields);
            if (parameter.Tag != 2 || parameter.Value.Length != 1) continue;
            var id = parameter.Value.Span[0];
            var name = id switch
            {
                8 => "secp192r1",
                9 => "brainpoolP192r1",
                10 => "secp224r1",
                11 => "brainpoolP224r1",
                12 => "secp256r1",
                13 => "brainpoolP256r1",
                14 => "brainpoolP320r1",
                15 => "secp384r1",
                16 => "brainpoolP384r1",
                17 => "brainpoolP512r1",
                18 => "secp521r1",
                _ => null,
            };
            if (name != null && ECNamedCurveTable.GetByName(name) is { } curve)
                best = new(oid.Value.ToArray(), id, curve);
        }
        return best;
    }

    private async Task<EmrtdCipher> AuthenticatePaceAsync(PaceInfo pace, EmrtdAccess access)
    {
        var suite = pace.Oid[9];
        var curve = pace.Curve;
        var random = new SecureRandom();
        await CommandAsync(0x22, 0xc1, 0xa4,
            [.. Encode(0x80, pace.Oid), 0x83, 1, access.Reference, 0x84, 1, pace.Parameter]).ConfigureAwait(false);
        var encrypted = await GeneralAuthenticateAsync([], 0x80).ConfigureAwait(false);
        if (encrypted.Length is 0 or > 32) throw Invalid();
        var key = EmrtdCipher.Derive(suite, access.Password, 3);
        var nonce = EmrtdCipher.Crypt(suite, key, encrypted, false);

        // Generic mapping: G' = sG + x1Y1. The second exchange uses G' as its generator.
        var mappingKey = PrivateKey();
        var mappingPoint = curve.G.Multiply(mappingKey).GetEncoded(false);
        var peerMapping = Decode(await GeneralAuthenticateAsync(Encode(0x81, mappingPoint), 0x82).ConfigureAwait(false));
        var generator = curve.G.Multiply(new BigInteger(1, nonce)).Add(peerMapping.Multiply(mappingKey));
        if (generator.IsInfinity) throw Invalid();

        var secret = PrivateKey();
        var publicKey = generator.Multiply(secret).GetEncoded(false);
        var peerKey = await GeneralAuthenticateAsync(Encode(0x83, publicKey), 0x84).ConfigureAwait(false);
        if (publicKey.AsSpan().SequenceEqual(peerKey)) throw Invalid();
        var shared = Decode(peerKey).Multiply(secret).Normalize().AffineXCoord.GetEncoded();
        var cipher = new EmrtdCipher(suite, shared);
        var token = cipher.Mac(TokenInput(peerKey));
        var answer = await GeneralAuthenticateAsync(Encode(0x85, token), 0x86).ConfigureAwait(false);
        cipher.Verify(TokenInput(publicKey), answer);
        return cipher;

        byte[] TokenInput(byte[] point) => Encode(0x7f49, [.. Encode(6, pace.Oid), .. Encode(0x86, point)]);

        BigInteger PrivateKey()
        {
            BigInteger value;
            do { value = new BigInteger(curve.N.BitLength, random); }
            while (value.SignValue == 0 || value.CompareTo(curve.N) >= 0);
            return value;
        }

        ECPoint Decode(byte[] bytes)
        {
            if (bytes.Length != 1 + 2 * ((curve.Curve.FieldSize + 7) / 8) || bytes[0] != 4) throw Invalid();
            var point = curve.Curve.DecodePoint(bytes);
            if (point.IsInfinity || !point.IsValid()) throw Invalid();
            return point;
        }
    }

    private async Task<byte[]> GeneralAuthenticateAsync(byte[] input, int tag)
    {
        var response = await CommandAsync(0x86, 0, 0, Encode(0x7c, input), 256, tag == 0x86 ? (byte)0 : (byte)0x10)
            .ConfigureAwait(false);
        return Parse(response, 0x7c).Child(tag).Value.ToArray();
    }
}
