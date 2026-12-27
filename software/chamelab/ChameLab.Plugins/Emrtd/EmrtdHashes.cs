using System.Security.Cryptography;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Asn1.Icao;
using Org.BouncyCastle.Security;

namespace ChameLab.Plugins;

internal static class EmrtdHashes
{
    // Compare the complete encoded data groups, including their BER headers, with EF.SOD.
    // This check does not authenticate the signer of the security object.
    public static string Check(IReadOnlyDictionary<string, byte[]> files)
    {
        if (!files.TryGetValue("EF_SOD", out var sod)) return "Unavailable";
        try
        {
            var encoded = EmrtdTlv.Parse(sod, 0x77).Value.ToArray();
            var cms = ContentInfo.GetInstance(Asn1Object.FromByteArray(encoded));
            if (!cms.ContentType.Equals(CmsObjectIdentifiers.SignedData)) return "Unavailable";
            var content = SignedData.GetInstance(cms.Content).EncapContentInfo;
            if (content.ContentType.Id != "2.23.136.1.1.1") return "Unavailable";
            var payload = Asn1OctetString.GetInstance(content.Content).GetOctets();
            var security = LdsSecurityObject.GetInstance(Asn1Object.FromByteArray(payload));
            var algorithm = security.DigestAlgorithmIdentifier.Algorithm.Id;
            if (algorithm is not ("1.3.14.3.2.26" or "2.16.840.1.101.3.4.2.1" or "2.16.840.1.101.3.4.2.2"
                or "2.16.840.1.101.3.4.2.3" or "2.16.840.1.101.3.4.2.4")) return "Unavailable";
            var checkedGroups = new HashSet<string>();
            foreach (var entry in security.GetDatagroupHash())
            {
                var name = "EF_DG" + entry.DataGroupNumber;
                if (!files.TryGetValue(name, out var data)) continue;
                if (!checkedGroups.Add(name)) return "Unavailable";
                var digest = DigestUtilities.CalculateDigest(algorithm, data);
                if (!CryptographicOperations.FixedTimeEquals(digest, entry.DataGroupHashValue.GetOctets()))
                    return "Mismatch";
            }
            return files.Keys.Where(name => name.StartsWith("EF_DG", StringComparison.Ordinal)).All(checkedGroups.Contains)
                ? "Match" : "Incomplete";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or InvalidCastException)
        {
            return "Unavailable";
        }
    }
}
