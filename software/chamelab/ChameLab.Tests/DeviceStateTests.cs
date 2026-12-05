using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Transport;
using Xunit;

namespace ChameLab.Tests;

public class DeviceStateTests
{
    [Fact]
    public void DecodesSnapshotAndUnsignedBigEndianRevisions()
    {
        var data = Snapshot();
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(9 + 7 * 4), uint.MaxValue);
        var state = DeviceState.Decode(data);
        Assert.Equal(3, state.ActiveSlot);
        Assert.Equal(DeviceMode.Tag, state.Mode);
        Assert.Equal(new BatteryInfo(3800, 65, BatteryCondition.Good), state.Battery);
        Assert.Equal(uint.MaxValue, state.SlotRevisions![7]);
        Assert.Null(DeviceState.Decode(data.AsSpan(0, 9)).SlotRevisions);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 8)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    [InlineData(7, 101)]
    [InlineData(8, 5)]
    public void RejectsMalformedState(int offset, byte value)
    {
        var data = Snapshot();
        data[offset] = value;
        Assert.Throws<FormatException>(() => DeviceState.Decode(data));
        Assert.Throws<FormatException>(() => DeviceState.Decode(new byte[10]));
    }

    [Fact]
    public async Task EventsInterleavedWithReplyArePublishedInWireOrderAndDoNotCompleteRpc()
    {
        var transport = new StateTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var seen = new List<int>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.DeviceStateChanged += frame =>
        {
            seen.Add(DeviceState.Decode(frame.Data).ActiveSlot);
            if (seen.Count == 3) finished.TrySetResult();
        };
        var state = await new ChameleonClient(connection).GetDeviceStateAsync(subscribe: true);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(new[] { 2, 3, 4 }, seen);
        Assert.Equal(3, state.ActiveSlot);
        Assert.Equal(new byte[] { 1 }, transport.LastRequest!.Value.Data);
    }

    [Fact]
    public async Task HousekeepingSkipsAnExclusiveOperationWithoutWaiting()
    {
        await using var connection = new ChameleonConnection(new StateTransport());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exclusive = connection.RunExclusiveAsync(async () =>
        {
            entered.SetResult();
            await release.Task;
        });
        await entered.Task;
        Assert.False(await connection.TryRunWhenIdleAsync(() => throw new InvalidOperationException()));
        release.SetResult();
        await exclusive;
        Assert.True(await connection.TryRunWhenIdleAsync(() => Task.CompletedTask));
    }

    private static byte[] Snapshot()
    {
        var data = new byte[41];
        new byte[] { 1, 2, 0, 0, 0, 0x0e, 0xd8, 65, 3 }.CopyTo(data, 0);
        return data;
    }

    private sealed class StateTransport : ITransport
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        public ChameleonFrame? LastRequest { get; private set; }
        public TransportKind Kind => TransportKind.Serial;
        public string DisplayName => "State event test device";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            LastRequest = new FrameParser().Push(data).Single();
            var snapshot = Snapshot();
            var before = snapshot[..9];
            before[1] = 1;
            var after = snapshot[..9];
            after[1] = 3;
            var bytes = FrameCodec.Encode(Command.DeviceStateChanged, before, (ushort)Status.Success)
                .Concat(FrameCodec.Encode(Command.DeviceState, snapshot, (ushort)Status.Success))
                .Concat(FrameCodec.Encode(Command.DeviceStateChanged, after, (ushort)Status.Success)).ToArray();
            // Exercise fragmented event headers and a response adjacent to an event in the same read.
            foreach (var part in bytes.Chunk(7)) _incoming.Writer.TryWrite(part);
            return Task.CompletedTask;
        }
        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var data = await _incoming.Reader.ReadAsync(ct);
            data.CopyTo(buffer);
            return data.Length;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
