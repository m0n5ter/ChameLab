using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;

namespace ChameLab.Protocol;

public sealed partial class ChameleonClient
{
    /// <summary>
    /// Probes the addressable Classic geometry using first-authentication nonces, without a key.
    /// Block 80 avoids the special blocks of 1K EV1 cards; block 255 avoids RF08S's hidden sector.
    /// No response at any tested address is inconclusive, rather than evidence of a Mini.
    /// </summary>
    public async Task<MifareClassicType?> DetectMifareClassicTypeAsync(CancellationToken ct = default)
    {
        try
        {
            foreach (var (block, type) in new[]
            {
                (255, MifareClassicType.Classic4K), (80, MifareClassicType.Classic2K),
                (63, MifareClassicType.Classic1K), (19, MifareClassicType.Mini),
            })
                if (await ReadMifareNonceAsync(0x60, (byte)block, ct) is not null) return type;
        }
        catch (ChameleonException ex) when (InspectionUnavailable(ex.Status)) { }
        return null;
    }

    /// <summary>
    /// Inspects a single selected card without writing memory or starting key recovery.
    /// Backdoor detection confirms a known 0x64/0x65 key using a one-sector SEN capture.
    /// </summary>
    public async Task<MifareCardInfo> InspectMifareClassicAsync(Hf14aTag tag, CancellationToken ct = default)
    {
        var result = new MifareCardInfo(null, null, null, null);
        await conn.RunExclusiveAsync(async () =>
        {
            await VerifyTagAsync();
            var type = await DetectMifareClassicTypeAsync(ct);
            MifareClassicPrngType? prng = null;
            uint? nonce = null;
            bool? backdoor = null;
            try
            {
                var detected = await DetectNtLevelAsync(ct);
                if (Enum.IsDefined(detected)) prng = detected;
                if (prng == MifareClassicPrngType.Static)
                {
                    // The firmware's PRNG classification also uses AUTH A at block 3.
                    var first = await ReadMifareNonceAsync(0x60, 3, ct);
                    var second = await ReadMifareNonceAsync(0x60, 3, ct);
                    if (first is not null && first == second) nonce = first;
                }
            }
            catch (ChameleonException ex) when (InspectionUnavailable(ex.Status)) { }
            try { backdoor = await DetectMifareBackdoorAsync(tag, ct); }
            catch (ChameleonException ex) when (InspectionUnavailable(ex.Status)) { }
            await VerifyTagAsync();
            result = new(type, prng, nonce, backdoor);

            async Task VerifyTagAsync()
            {
                var tags = await Hf14aScanAsync(ct);
                if (tags.Count != 1 || !tags[0].Uid.AsSpan().SequenceEqual(tag.Uid))
                    throw new InvalidOperationException(Strings.Recovery_CardChanged);
            }
        }, ct);
        return result;
    }

    private async Task<uint?> ReadMifareNonceAsync(byte command, byte block, CancellationToken ct)
    {
        try
        {
            // Each request reselects the card and drops the RF field afterwards, so this is
            // always a first authentication, including after a rejected address or backdoor.
            var reply = await Send14aRawAsync([command, block], timeoutMs: 200, checkResponseCrc: false, ct: ct);
            return reply.Length == 4 ? BinaryPrimitives.ReadUInt32BigEndian(reply) : null;
        }
        catch (ChameleonException ex) when (ex.Status is Status.HfTagNo or Status.HfErrStat or Status.MfErrAuth)
        {
            return null;
        }
    }

    private async Task<bool?> DetectMifareBackdoorAsync(Hf14aTag tag, CancellationToken ct)
    {
        if (await ReadMifareNonceAsync(0x64, 0, ct) is null) return false;
        if (!(await GetCapabilitiesAsync(ct)).Contains((ushort)Command.Mf1EncNestedAcquire)) return null;
        foreach (var hex in new[] { "A396EFA4E24F", "A31667A8CEC1", "518B3354E760", "73B9836CF168" })
        {
            try
            {
                var capture = await GetStaticEncryptedNestedNoncesAsync(Convert.FromHexString(hex), 1, ct);
                // Firmware authenticates using the last four UID bytes after cascade selection.
                if (tag.Uid.Length >= 4 && capture.Uid == BinaryPrimitives.ReadUInt32BigEndian(tag.Uid.AsSpan(tag.Uid.Length - 4)))
                    return capture.Sectors.Count == 1;
                throw new InvalidOperationException(Strings.Recovery_CardChanged);
            }
            catch (ChameleonException ex) when (ex.Status == Status.MfErrAuth) { }
            catch (ChameleonException ex) when (ex.Status == Status.HfTagOk) { return null; } // malformed capture
        }
        return false;
    }

    private static bool InspectionUnavailable(Status status) => status is
        Status.HfTagNo or Status.HfErrStat or Status.HfErrCrc or Status.HfErrParity or Status.MfErrAuth
        or Status.InvalidCmd or Status.NotImplemented;
}
