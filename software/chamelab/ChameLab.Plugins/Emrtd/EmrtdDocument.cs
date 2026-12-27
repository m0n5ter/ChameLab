using System.Buffers.Binary;
using System.Text;
using static ChameLab.Plugins.EmrtdTlv;

namespace ChameLab.Plugins;

internal sealed record EmrtdDocument(string Authentication, string Number, string Surname, string GivenNames,
    string Issuer, string Nationality, string Birth, string Expiry, string Sex, byte[]? Portrait,
    IReadOnlyDictionary<string, byte[]> Files, string Hashes)
{
    public static EmrtdDocument Parse(string authentication, IReadOnlyDictionary<string, byte[]> files)
    {
        var raw = EmrtdTlv.Parse(files["EF_DG1"], 0x61).Child(0x5f1f).Value;
        var mrz = Encoding.ASCII.GetString(raw.Span);
        if (!mrz.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '<')) throw Invalid();
        // TD3 emrtds, TD2 and TD1 travel documents.
        var (names, number, nationality, birth, expiry, sex) = mrz.Length switch
        {
            88 => (mrz[5..44], mrz[44..53], mrz[54..57], mrz[57..63], mrz[65..71], mrz[64..65]),
            72 => (mrz[5..36], mrz[36..45], mrz[46..49], mrz[49..55], mrz[57..63], mrz[56..57]),
            90 => (mrz[60..], mrz[5..14], mrz[45..48], mrz[30..36], mrz[38..44], mrz[37..38]),
            _ => throw Invalid(),
        };
        var parts = names.TrimEnd('<').Split("<<", 2);
        var portrait = files.TryGetValue("EF_DG2", out var dg2) ? ReadPortrait(dg2) : null;
        return new(authentication, number.TrimEnd('<'), parts[0].Replace('<', ' '),
            parts.Length == 2 ? parts[1].Replace('<', ' ') : "", mrz[2..5], nationality, birth, expiry, sex, portrait,
            files, EmrtdHashes.Check(files));
    }

    private static byte[]? ReadPortrait(byte[] dg2)
    {
        var template = EmrtdTlv.Parse(dg2, 0x75).Child(0x7f61).Child(0x7f60);
        var fields = template.Value;
        while (!fields.IsEmpty)
        {
            var record = Take(ref fields);
            if (record.Tag == 0x7f2e)
            {
                // ISO 39794-5, first face representation.
                var group = record.Child(0xa1).Child(0x65).Child(0xa1).Value;
                var representation = Take(ref group);
                return representation.Child(0xa1).Child(0xa0).Child(0xa0).Child(0x80).Value.ToArray();
            }
            if (record.Tag != 0x5f2e) continue;
            // ISO 19794-5, first image following the optional feature points.
            var face = record.Value.Span;
            if (face.Length < 46 || !face[..8].SequenceEqual("FAC\u0000010\0"u8)
                || BinaryPrimitives.ReadUInt16BigEndian(face[12..]) == 0) throw Invalid();
            var end = 14L + BinaryPrimitives.ReadUInt32BigEndian(face[14..]);
            var start = 46 + 8 * BinaryPrimitives.ReadUInt16BigEndian(face[18..]);
            if (end > face.Length || start >= end) throw Invalid();
            return face[start..(int)end].ToArray();
        }
        return null;
    }
}
