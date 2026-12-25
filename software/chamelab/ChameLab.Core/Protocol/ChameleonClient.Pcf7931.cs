using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;

namespace ChameLab.Protocol;

public sealed record Pcf7931Dump(
    byte BlockValidMask,
    byte[] Memory,
    byte Period,
    bool NumberedFromBlock1,
    byte[] Copies)
{
    public const int BlockCount = 8;
    public const int BlockSize = 16;
    public const int MemorySize = BlockCount * BlockSize;
    public const int PasswordLength = 7;

    public bool IsBlockValid(int block) =>
        block is >= 0 and < BlockCount && ((BlockValidMask >> block) & 1) != 0;

    public byte[] GetBlock(int block)
    {
        if (block is < 0 or >= BlockCount) throw new ArgumentOutOfRangeException(nameof(block));
        var offset = block * BlockSize;
        return Memory[offset..(offset + BlockSize)];
    }

    public bool HasBlock0 => IsBlockValid(0);
    public bool HasBlock1 => IsBlockValid(1);

    /// <summary>True when Block 1 confirmed block numbering, so Block 0 metadata (PAC/BWP) is authoritative.</summary>
    public bool HasConfirmedBlock0 => NumberedFromBlock1 && HasBlock0;

    /// <summary>True when some blocks are missing from the cyclic broadcast or numbering is only assumed.</summary>
    public bool HasHiddenBlocks => !NumberedFromBlock1 || BlockValidMask != 0xFF;

    /// <summary>Standard unlock sequence: clears RB1/RFB (0x1E=00) and sets RLB=7 (0x1F=07) in Block 1.</summary>
    public static IReadOnlyList<Pcf7931ByteWrite> UnlockAllWrites { get; } =
    [
        new(1, 14, 0x00),
        new(1, 15, 0x07),
    ];

    /// <summary>
    /// Common lock/close config: sets RLB=2 (0x1F=02) then RFB=2, RB1=0 (0x1E=02) in Block 1
    /// so only Block 2 stays in the cyclic broadcast while keeping Block 1 visible after write 1.
    /// </summary>
    public static IReadOnlyList<Pcf7931ByteWrite> LockConfigWrites { get; } =
    [
        new(1, 15, 0x02),
        new(1, 14, 0x02),
    ];

    /// <summary>Appends <see cref="LockConfigWrites"/> after normal writes, replacing any earlier 0x1E/0x1F writes in the batch.</summary>
    public static IReadOnlyList<Pcf7931ByteWrite> WithLockConfig(IReadOnlyList<Pcf7931ByteWrite> writes)
    {
        var result = new List<Pcf7931ByteWrite>(writes.Count + LockConfigWrites.Count);
        foreach (var w in writes)
        {
            if (w.Block == 1 && w.ByteAddress is 14 or 15) continue;
            result.Add(w);
        }
        result.AddRange(LockConfigWrites);
        return result;
    }

    /// <summary>PAC bit (block 0, byte 7, bit 0): when set, password is required and reads as zero.</summary>
    public bool PasswordRequired => HasBlock0 && (Memory[7] & 1) != 0;

    /// <summary>BWP byte (block 0, byte 8): bit n protects block n against writes.</summary>
    public byte WriteProtectionMask => HasBlock0 ? Memory[8] : (byte)0;

    public bool IsBlockWriteProtected(int block) =>
        HasBlock0 && block is >= 0 and < BlockCount && ((WriteProtectionMask >> block) & 1) != 0;

    public byte[] Password => HasBlock0 ? Memory[0..PasswordLength] : [];

    public byte[] SyncPattern => HasBlock1 ? Memory[16..24] : [];
    public int Rfb => HasBlock1 ? (Memory[16 + 14] & 7) : 0;
    public int Rlb => HasBlock1 ? (Memory[16 + 15] & 7) : 0;
    public bool Rb1 => HasBlock1 && (Memory[16 + 14] & 0x80) != 0;
}

public sealed record Pcf7931WriteResult(
    bool Verified,
    byte[]? ReadBackBlock,
    ushort FirstRiseA,
    ushort FirstRiseB,
    ushort RbOffset,
    ushort PulseAt,
    ushort TxEnd,
    ushort RawStart);

public sealed record Pcf7931ByteWrite(byte Block, byte ByteAddress, byte Value);

public sealed record Pcf7931ByteWriteOutcome(
    byte Block,
    byte ByteAddress,
    byte Value,
    bool Skipped,
    bool Verified,
    bool ConfirmedByReadBack,
    Pcf7931WriteResult? Result,
    byte[]? BlockData);

public sealed partial class ChameleonClient
{
    public async Task<Pcf7931Dump> ReadPcf7931Async(CancellationToken ct = default)
    {
        var f = await SendChameLabAsync(Command.Pcf7931Read, timeoutMs: 5000, ct: ct);
        if (f.Status != Status.LfTagOk)
            throw new ChameleonException(string.Format(Strings.Device_NoTagOfType, "PCF7931", f.Status.Describe()), f.Status);
        if (f.Data.Length != 1 + Pcf7931Dump.MemorySize + 2 + Pcf7931Dump.BlockCount)
            throw new InvalidDataException("Invalid PCF7931 read response.");

        var blockValid = f.Data[0];
        var mem = f.Data[1..(1 + Pcf7931Dump.MemorySize)];
        var period = f.Data[1 + Pcf7931Dump.MemorySize];
        var flags = f.Data[2 + Pcf7931Dump.MemorySize];
        var copies = f.Data[(3 + Pcf7931Dump.MemorySize)..(3 + Pcf7931Dump.MemorySize + Pcf7931Dump.BlockCount)];
        return new Pcf7931Dump(blockValid, mem, period, (flags & 0x01) != 0, copies);
    }

    public async Task<byte[]> CapturePcf7931RawAsync(bool lastWrite = false, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var offset = checked((ushort)ms.Length);
            var payload = new byte[] { 0x01, (byte)(offset >> 8), (byte)offset, (byte)(lastWrite ? 1 : 0) };
            var f = await SendChameLabAsync(Command.Pcf7931Read, payload, timeoutMs: 5000, ct: ct);
            if (f.Status != Status.LfTagOk || f.Data.Length == 0)
                break;
            ms.Write(f.Data, 0, f.Data.Length);
            if (ms.Length >= ushort.MaxValue)
                break;
        }
        return ms.ToArray();
    }

    public async Task<Pcf7931WriteResult> WritePcf7931ByteAsync(
        byte block,
        byte byteAddress,
        byte value,
        byte[]? password = null,
        bool force = false,
        bool debug = false,
        CancellationToken ct = default)
    {
        if (block >= Pcf7931Dump.BlockCount) throw new ArgumentOutOfRangeException(nameof(block));
        if (byteAddress >= Pcf7931Dump.BlockSize) throw new ArgumentOutOfRangeException(nameof(byteAddress));
        if (password is { Length: not Pcf7931Dump.PasswordLength })
            throw new ArgumentException("PCF7931 password must be 7 bytes.", nameof(password));
        if (block == 0 && !force)
            throw new InvalidOperationException("Refusing to write control block 0 without force.");

        var flags = (byte)((password is not null ? 0x01 : 0) | (force ? 0x02 : 0) | (debug ? 0x04 : 0));
        var payload = new byte[4 + Pcf7931Dump.PasswordLength];
        payload[0] = block;
        payload[1] = byteAddress;
        payload[2] = value;
        payload[3] = flags;
        password?.CopyTo(payload, 4);

        ct.ThrowIfCancellationRequested();
        var f = await SendChameLabAsync(Command.Pcf7931Write, payload, timeoutMs: 6000, ct: CancellationToken.None);
        if (f.Status != Status.LfTagOk)
            throw new ChameleonException(string.Format(Strings.Device_NoTagOfType, "PCF7931", f.Status.Describe()), f.Status);
        if (f.Data.Length != 2 + Pcf7931Dump.BlockSize + 12)
            throw new InvalidDataException("Invalid PCF7931 write response.");

        var verified = f.Data[0] != 0;
        var rbValid = f.Data[1] != 0;
        var rbBlock = rbValid ? f.Data[2..(2 + Pcf7931Dump.BlockSize)] : null;
        var off = 2 + Pcf7931Dump.BlockSize;
        return new Pcf7931WriteResult(
            verified,
            rbBlock,
            BinaryPrimitives.ReadUInt16BigEndian(f.Data.AsSpan(off, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(f.Data.AsSpan(off + 2, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(f.Data.AsSpan(off + 4, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(f.Data.AsSpan(off + 6, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(f.Data.AsSpan(off + 8, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(f.Data.AsSpan(off + 10, 2)));
    }

    public async Task<Pcf7931Dump?> TryReadPcf7931Async(int tries = 1, CancellationToken ct = default)
    {
        for (var i = 0; i < tries; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await ReadPcf7931Async(ct);
            }
            catch (ChameleonException)
            {
            }
        }
        return null;
    }

    public async Task<IReadOnlyList<Pcf7931ByteWriteOutcome>> WritePcf7931BytesAsync(
        IReadOnlyList<Pcf7931ByteWrite> writes,
        byte[]? password = null,
        bool force = false,
        bool noSkip = false,
        bool debug = false,
        Pcf7931Dump? currentDump = null,
        Func<Pcf7931ByteWriteOutcome, Task>? onOutcome = null,
        CancellationToken ct = default)
    {
        if (writes.Count == 0) return [];
        if (password is { Length: not Pcf7931Dump.PasswordLength })
            throw new ArgumentException("PCF7931 password must be 7 bytes.", nameof(password));

        foreach (var w in writes)
        {
            if (w.Block >= Pcf7931Dump.BlockCount) throw new ArgumentOutOfRangeException(nameof(writes));
            if (w.ByteAddress >= Pcf7931Dump.BlockSize) throw new ArgumentOutOfRangeException(nameof(writes));
            if (w.Block == 0 && !force)
                throw new InvalidOperationException("Refusing to write control block 0 without force.");
        }

        currentDump ??= await TryReadPcf7931Async(tries: 2, ct);
        if (currentDump is null)
            throw new ChameleonException(string.Format(Strings.Device_NoTagOfType, "PCF7931", Status.LfTagNoFound.Describe()), Status.LfTagNoFound);

        if (currentDump.HasConfirmedBlock0)
        {
            foreach (var w in writes)
            {
                if (currentDump.IsBlockWriteProtected(w.Block))
                    throw new InvalidOperationException($"Block {w.Block} is write-protected (BWP=0x{currentDump.WriteProtectionMask:X2}).");
            }
            if (currentDump.PasswordRequired && password is null)
                throw new InvalidOperationException("The tag requires a password (PAC=1).");
        }

        // Only treat initial block contents as confirmed when Block 1 verified numbering;
        // otherwise RFB>0 shifts blocks down and comparing against assumed slots could wrongly skip writes.
        var currentBlocks = new byte[]?[Pcf7931Dump.BlockCount];
        if (currentDump.NumberedFromBlock1)
        {
            for (var b = 0; b < Pcf7931Dump.BlockCount; b++)
            {
                if (currentDump.IsBlockValid(b))
                    currentBlocks[b] = currentDump.GetBlock(b);
            }
        }

        var outcomes = new List<Pcf7931ByteWriteOutcome>(writes.Count);
        foreach (var w in writes)
        {
            ct.ThrowIfCancellationRequested();
            var cur = currentBlocks[w.Block];
            if (cur is not null && cur[w.ByteAddress] == w.Value && !noSkip)
            {
                var skipped = new Pcf7931ByteWriteOutcome(w.Block, w.ByteAddress, w.Value, true, true, false, null, cur);
                outcomes.Add(skipped);
                if (onOutcome is not null) await onOutcome(skipped);
                continue;
            }

            var res = await WritePcf7931ByteAsync(w.Block, w.ByteAddress, w.Value, password, force, debug, ct);
            if (res.Verified)
            {
                currentBlocks[w.Block] = res.ReadBackBlock;
                var ok = new Pcf7931ByteWriteOutcome(w.Block, w.ByteAddress, w.Value, false, true, false, res, res.ReadBackBlock);
                outcomes.Add(ok);
                if (onOutcome is not null) await onOutcome(ok);
                continue;
            }

            var already = cur is not null && cur[w.ByteAddress] == w.Value;
            if (res.ReadBackBlock is null && !already)
            {
                var rr = await TryReadPcf7931Async(tries: 1, ct);
                if (rr is not null && rr.IsBlockValid(w.Block))
                {
                    var blkNow = rr.GetBlock(w.Block);
                    if (blkNow[w.ByteAddress] == w.Value)
                    {
                        currentBlocks[w.Block] = blkNow;
                        var confirmed = new Pcf7931ByteWriteOutcome(w.Block, w.ByteAddress, w.Value, false, true, true, res, blkNow);
                        outcomes.Add(confirmed);
                        if (onOutcome is not null) await onOutcome(confirmed);
                        continue;
                    }
                }
            }

            var failed = new Pcf7931ByteWriteOutcome(w.Block, w.ByteAddress, w.Value, false, false, false, res, res.ReadBackBlock);
            outcomes.Add(failed);
            if (onOutcome is not null) await onOutcome(failed);
            break;
        }

        return outcomes;
    }
}
