using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Xunit;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Transport;

namespace ChameLab.Tests;

public class DeviceStorageStatsTests
{
    [Fact]
    public void DecodesPhysicalUsageAndReclaimableSpace()
    {
        var stats = DeviceStorageStats.Decode(Snapshot());

        Assert.Equal(171864u, stats.TotalBytes);
        Assert.Equal(8184u, stats.PageUsableBytes);
        Assert.Equal(9400u, stats.LiveBytes);
        Assert.Equal(159864u, stats.FreeNowBytes);
        Assert.Equal(161864u, stats.FreeAfterGcBytes);
        Assert.Equal(10000u, stats.UsedAfterGcBytes);
        Assert.Equal(94, stats.FreeAfterGcPercent);
        Assert.Equal(6, stats.UsedAfterGcPercent);
        Assert.Equal(600u, stats.ReservedBytes);
        Assert.Equal(1316u, stats.SlotHfBytes[0]);
        Assert.Equal(196u, stats.SlotLfBytes[7]);
    }

    [Fact]
    public void EmptyStorageHasAllPagePayloadSpaceAvailable()
    {
        var data = new byte[DeviceStorageStats.WireSize];
        Set(data, 0, 171864);
        Set(data, 1, 8184);
        Set(data, 4, 171864);
        Set(data, 5, 8184);

        var stats = DeviceStorageStats.Decode(data);
        Assert.Equal(0u, stats.UsedBytes);
        Assert.Equal(0u, stats.UsedAfterGcBytes);
        Assert.Equal(0, stats.UsedAfterGcPercent);
        Assert.Equal(stats.TotalBytes, stats.FreeNowBytes);
        Assert.Equal(stats.TotalBytes, stats.FreeAfterGcBytes);
        Assert.Equal(100, stats.FreeAfterGcPercent);
    }

    [Theory]
    [InlineData(1, 0u)]
    [InlineData(2, 171868u)]
    [InlineData(3, 12004u)]
    [InlineData(4, 159864u)]
    [InlineData(5, 8192u)]
    [InlineData(6, uint.MaxValue)]
    [InlineData(22, 10004u)]
    public void RejectsImpossibleStatistics(int index, uint value)
    {
        var data = Snapshot();
        Set(data, index, value);
        Assert.Throws<InvalidDataException>(() => DeviceStorageStats.Decode(data));
    }

    [Fact]
    public void RejectsTruncatedResponse() =>
        Assert.Throws<InvalidDataException>(() => DeviceStorageStats.Decode(new byte[DeviceStorageStats.WireSize - 1]));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueriesOnlySupportedFirmware(bool supported)
    {
        var transport = new StorageTransport(supported);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var stats = await new ChameleonClient(connection).GetStorageStatsAsync();

        if (supported)
        {
            Assert.Equal(171864u, stats!.TotalBytes);
            Assert.Equal([Command.GetDeviceCapabilities, Command.GetStorageStats], transport.Commands);
        }
        else
        {
            Assert.Null(stats);
            Assert.Equal([Command.GetDeviceCapabilities], transport.Commands);
        }
    }

    [Fact]
    public async Task SavePropagatesFlashFullStatus()
    {
        await using var connection = new ChameleonConnection(new StorageTransport(true));
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var exception = await Assert.ThrowsAsync<ChameleonException>(() => client.SaveSlotConfigAsync());
        Assert.Equal(Status.FlashFull, exception.Status);
        Assert.False(exception.Status.IsOk());
    }

    private static byte[] Snapshot()
    {
        var data = new byte[DeviceStorageStats.WireSize];
        Set(data, 0, 171864);
        Set(data, 1, 8184);
        Set(data, 2, 12000);
        Set(data, 3, 2000);
        Set(data, 4, 161864);
        Set(data, 5, 8184);
        Set(data, 6, 1316);
        Set(data, 21, 196);
        Set(data, 22, 600);
        return data;
    }

    private static void Set(byte[] data, int index, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(index * sizeof(uint)), value);

    private sealed class StorageTransport(bool supported) : ITransport
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        public List<Command> Commands { get; } = [];
        public TransportKind Kind => TransportKind.Serial;
        public string DisplayName => "Storage statistics test device";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            var command = new FrameParser().Push(data).Single().Command;
            Commands.Add(command);
            byte[] payload = command switch
            {
                Command.GetDeviceCapabilities when supported => [0x07, 0x70],
                Command.GetDeviceCapabilities => [],
                Command.GetStorageStats => Snapshot(),
                _ => [],
            };
            var status = command == Command.SlotDataConfigSave ? Status.FlashFull : Status.Success;
            _incoming.Writer.TryWrite(FrameCodec.Encode(command, payload, (ushort)status));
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
