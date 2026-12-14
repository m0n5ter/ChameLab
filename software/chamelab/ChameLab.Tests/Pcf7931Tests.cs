using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChameLab.Protocol;
using ChameLab.Transport;
using Xunit;

namespace ChameLab.Tests;

public class Pcf7931Tests
{
    [Fact]
    public async Task ReadDecodesBlocksMetadataAndFlags()
    {
        var mem = new byte[Pcf7931Dump.MemorySize];
        for (var i = 0; i < 7; i++) mem[i] = (byte)(0x10 + i);
        mem[7] = 0x00; // PAC = 0
        mem[8] = 0x05; // BWP: blocks 0 and 2 protected
        for (var i = 0; i < 8; i++) mem[16 + i] = (byte)(0xA0 + i);
        mem[16 + 14] = 0x82; // RB1=1, RFB=2
        mem[16 + 15] = 0x04; // RLB=4
        for (var i = 0; i < 16; i++) mem[32 + i] = (byte)(0x50 + i);

        var payload = new byte[1 + Pcf7931Dump.MemorySize + 2 + Pcf7931Dump.BlockCount];
        payload[0] = 0x1F; // blocks 0..4 valid
        mem.CopyTo(payload, 1);
        payload[1 + 128] = 4; // period
        payload[2 + 128] = 1; // numbered from block 1
        payload[3 + 128 + 0] = 3;
        payload[3 + 128 + 1] = 3;
        payload[3 + 128 + 2] = 2;

        var transport = new Pcf7931Transport(r =>
            r.Command == Command.Pcf7931Read
                ? (payload, Status.LfTagOk)
                : (Array.Empty<byte>(), Status.Success));

        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var dump = await client.ReadPcf7931Async();
        Assert.Equal(4, dump.Period);
        Assert.True(dump.NumberedFromBlock1);
        Assert.True(dump.HasBlock0);
        Assert.True(dump.HasBlock1);
        Assert.False(dump.PasswordRequired);
        Assert.True(dump.IsBlockWriteProtected(0));
        Assert.False(dump.IsBlockWriteProtected(1));
        Assert.True(dump.IsBlockWriteProtected(2));
        Assert.Equal(2, dump.Rfb);
        Assert.Equal(4, dump.Rlb);
        Assert.True(dump.Rb1);
        Assert.Equal(3, dump.Copies[0]);
        Assert.Equal((byte)0x55, dump.GetBlock(2)[5]);
    }

    [Fact]
    public async Task WriteBytesSkipsUnchangedEnforcesGuardsAndFallsBackToReadBack()
    {
        var mem = new byte[Pcf7931Dump.MemorySize];
        mem[7] = 0x01; // PAC = 1
        mem[8] = 0x02; // block 1 protected
        for (var i = 0; i < 16; i++) mem[32 + i] = 0xAA;

        var readPayload = new byte[1 + Pcf7931Dump.MemorySize + 2 + Pcf7931Dump.BlockCount];
        readPayload[0] = 0x07; // blocks 0, 1, 2
        mem.CopyTo(readPayload, 1);
        readPayload[1 + 128] = 3;
        readPayload[2 + 128] = 1;

        var writeCount = 0;
        var pwd = Convert.FromHexString("11223344556677");

        var transport = new Pcf7931Transport(r =>
        {
            if (r.Command == Command.Pcf7931Read)
                return ((byte[])readPayload.Clone(), Status.LfTagOk);

            if (r.Command == Command.Pcf7931Write)
            {
                writeCount++;
                var blk = r.Data[0];
                var addr = r.Data[1];
                var val = r.Data[2];
                var flags = r.Data[3];
                Assert.Equal(0x01, flags & 0x01); // password flag set
                Assert.Equal(pwd, r.Data[4..11]);

                // Apply write to simulated memory.
                mem[blk * 16 + addr] = val;
                mem.CopyTo(readPayload, 1);

                var reply = new byte[30];
                if (writeCount == 1)
                {
                    // First write: verified directly by read-after-write echo.
                    reply[0] = 1;
                    reply[1] = 1;
                    Array.Copy(mem, blk * 16, reply, 2, 16);
                }
                else
                {
                    // Second write: simulate missed echo (rb_valid = 0), so client falls back to Read.
                    reply[0] = 0;
                    reply[1] = 0;
                }
                return (reply, Status.LfTagOk);
            }
            return ([], Status.Success);
        });

        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        // Protected block 1 refused upfront.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.WritePcf7931BytesAsync([new Pcf7931ByteWrite(1, 0, 0x11)], pwd));

        // Block 0 refused without force.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.WritePcf7931BytesAsync([new Pcf7931ByteWrite(0, 9, 0x11)], pwd, force: false));

        // PAC=1 refused without password.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.WritePcf7931BytesAsync([new Pcf7931ByteWrite(2, 0, 0xBB)], password: null));

        // Byte 0 unchanged (0xAA -> skipped), byte 1 changed (0xBB -> echo verified),
        // byte 2 changed (0xCC -> missed echo, confirmed by read-back).
        var outcomes = await client.WritePcf7931BytesAsync(
        [
            new Pcf7931ByteWrite(2, 0, 0xAA),
            new Pcf7931ByteWrite(2, 1, 0xBB),
            new Pcf7931ByteWrite(2, 2, 0xCC),
        ], pwd);

        Assert.Equal(3, outcomes.Count);
        Assert.True(outcomes[0].Skipped);
        Assert.False(outcomes[1].Skipped);
        Assert.True(outcomes[1].Verified);
        Assert.False(outcomes[1].ConfirmedByReadBack);
        Assert.False(outcomes[2].Skipped);
        Assert.True(outcomes[2].Verified);
        Assert.True(outcomes[2].ConfirmedByReadBack);
        Assert.Equal(2, writeCount);
    }

    [Fact]
    public async Task CaptureRawReassemblesChunks()
    {
        var expected = Enumerable.Range(0, 1500).Select(i => (byte)(i & 0xFF)).ToArray();
        var transport = new Pcf7931Transport(r =>
        {
            Assert.Equal(4, r.Data.Length);
            Assert.Equal(0x01, r.Data[0]);
            var off = BinaryPrimitives.ReadUInt16BigEndian(r.Data.AsSpan(1, 2));
            if (off >= expected.Length) return ([], Status.LfTagOk);
            var take = Math.Min(600, expected.Length - off);
            return (expected[off..(off + take)], Status.LfTagOk);
        });

        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var actual = await client.CapturePcf7931RawAsync(lastWrite: true);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task AssumedNumberingIgnoresBlock0GuardsAndDoesNotSkipUnlockWrites()
    {
        // Slot 0 has Tag Block 2 when RFB != 0; bytes [7] and [8] must not act as PAC/BWP,
        // and slot 1 bytes [14..15] must not falsely skip UnlockAllWrites (0x1E=00, 0x1F=07).
        var assumedMem = new byte[Pcf7931Dump.MemorySize];
        assumedMem[7] = 0x01;
        assumedMem[8] = 0xFF;
        assumedMem[16 + 14] = 0x00;
        assumedMem[16 + 15] = 0x07;

        var realBlock1 = new byte[Pcf7931Dump.BlockSize];
        realBlock1[14] = 0x02;
        realBlock1[15] = 0x76;

        var readPayload = new byte[1 + Pcf7931Dump.MemorySize + 2 + Pcf7931Dump.BlockCount];
        readPayload[0] = 0x1F;
        assumedMem.CopyTo(readPayload, 1);
        readPayload[1 + 128] = 5;
        readPayload[2 + 128] = 0; // NumberedFromBlock1 = false

        var writes = 0;
        var transport = new Pcf7931Transport(r =>
        {
            if (r.Command == Command.Pcf7931Read)
                return ((byte[])readPayload.Clone(), Status.LfTagOk);
            if (r.Command == Command.Pcf7931Write)
            {
                writes++;
                Assert.Equal((byte)1, r.Data[0]);
                realBlock1[r.Data[1]] = r.Data[2];
                var reply = new byte[30];
                reply[0] = 1;
                reply[1] = 1;
                Array.Copy(realBlock1, 0, reply, 2, Pcf7931Dump.BlockSize);
                return (reply, Status.LfTagOk);
            }
            return ([], Status.Success);
        });

        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var dump = await client.ReadPcf7931Async();
        Assert.False(dump.HasConfirmedBlock0);
        Assert.True(dump.HasHiddenBlocks);

        var outcomes = await client.WritePcf7931BytesAsync(
            Pcf7931Dump.UnlockAllWrites, password: null, force: false, noSkip: false, currentDump: dump);

        Assert.Equal(2, writes);
        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, o =>
        {
            Assert.False(o.Skipped);
            Assert.True(o.Verified);
        });
    }

    [Fact]
    public void WithLockConfigAppends0x1F02Then0x1E02WithoutDuplicateBlock1ConfigWrites()
    {
        Assert.Equal(
            [new Pcf7931ByteWrite(1, 15, 0x02), new Pcf7931ByteWrite(1, 14, 0x02)],
            Pcf7931Dump.LockConfigWrites);

        var combined = Pcf7931Dump.WithLockConfig(
        [
            new Pcf7931ByteWrite(2, 0, 0xAA),
            new Pcf7931ByteWrite(1, 14, 0x00),
            new Pcf7931ByteWrite(1, 15, 0x07),
            new Pcf7931ByteWrite(3, 1, 0xBB),
        ]);

        Assert.Equal(
            [
                new Pcf7931ByteWrite(2, 0, 0xAA),
                new Pcf7931ByteWrite(3, 1, 0xBB),
                new Pcf7931ByteWrite(1, 15, 0x02),
                new Pcf7931ByteWrite(1, 14, 0x02),
            ],
            combined);
    }

    private sealed class Pcf7931Transport(Func<ChameleonFrame, (byte[] Data, Status Status)> handler) : ITransport
    {
        private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();
        private readonly FrameParser _parser = new();
        public TransportKind Kind => TransportKind.Tcp;
        public string DisplayName => "PCF7931 test device";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            foreach (var request in _parser.Push(data))
            {
                var (payload, status) = handler(request);
                _replies.Writer.TryWrite(FrameCodec.Encode(request.Command, payload, (ushort)status));
            }
            return Task.CompletedTask;
        }
        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var reply = await _replies.Reader.ReadAsync(ct);
            reply.CopyTo(buffer);
            return reply.Length;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
