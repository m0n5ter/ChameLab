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

public class LegacyCommandFallbackTests
{
    [Fact]
    public void SupportsChameLabCommandAllowsLegacyIdsOnlyOnChameLabFirmware()
    {
        ushort[] newChameLab = [(ushort)Command.SetSlotColor, (ushort)Command.LfAutoScan, (ushort)Command.Pcf7931Read];
        ushort[] oldChameLab = [(ushort)Command.SetSlotColor, 2023, 3022, 3032, 3034, 3037, 3038, 3039];
        ushort[] nonChameLab = [1000, 2023, 3022, 3032, 3034, 3037, 3038, 3039];

        Assert.True(ChameleonClient.SupportsChameLabCommand(newChameLab, Command.LfAutoScan));
        Assert.True(ChameleonClient.SupportsChameLabCommand(newChameLab, Command.Pcf7931Read));

        Assert.True(ChameleonClient.SupportsChameLabCommand(oldChameLab, Command.Mf1EncNestedWithKey));
        Assert.True(ChameleonClient.SupportsChameLabCommand(oldChameLab, Command.IdteckScan));
        Assert.True(ChameleonClient.SupportsChameLabCommand(oldChameLab, Command.LfSniffChunk));
        Assert.True(ChameleonClient.SupportsChameLabCommand(oldChameLab, Command.Em410xWriteToEm4x05));
        Assert.True(ChameleonClient.SupportsChameLabCommand(oldChameLab, Command.LfAutoScan));
        Assert.True(ChameleonClient.SupportsChameLabCommand(oldChameLab, Command.Pcf7931Read));
        Assert.True(ChameleonClient.SupportsChameLabCommand(oldChameLab, Command.Pcf7931Write));

        Assert.False(ChameleonClient.SupportsChameLabCommand(nonChameLab, Command.Mf1EncNestedWithKey));
        Assert.False(ChameleonClient.SupportsChameLabCommand(nonChameLab, Command.IdteckScan));
        Assert.False(ChameleonClient.SupportsChameLabCommand(nonChameLab, Command.LfSniffChunk));
        Assert.False(ChameleonClient.SupportsChameLabCommand(nonChameLab, Command.Em410xWriteToEm4x05));
        Assert.False(ChameleonClient.SupportsChameLabCommand(nonChameLab, Command.LfAutoScan));
        Assert.False(ChameleonClient.SupportsChameLabCommand(nonChameLab, Command.Pcf7931Read));
        Assert.False(ChameleonClient.SupportsChameLabCommand(nonChameLab, Command.Pcf7931Write));
    }

    [Fact]
    public async Task UncachedSendFallsBackToLegacyIdOnOlderChameLabFirmware()
    {
        var id = Convert.FromHexString("4944544B351FBE4B");
        var caps = EncodeCapabilities([(ushort)Command.SetSlotColor, 3022]);
        var transport = new ScriptedLegacyTransport(r => r.RawCommand switch
        {
            (ushort)Command.GetDeviceCapabilities => (caps, Status.Success),
            (ushort)Command.IdteckScan => ([], Status.InvalidCmd),
            3022 => (id, Status.LfTagOk),
            _ => ([], Status.InvalidCmd),
        });

        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var result = await client.LfScanAsync(TagSpecificType.Idteck);

        Assert.Equal(id, result.Id);
        Assert.Equal([(ushort)Command.IdteckScan, (ushort)Command.GetDeviceCapabilities, 3022],
            transport.Requests.Select(r => r.RawCommand));
    }

    [Fact]
    public async Task UncachedSendDoesNotFallBackToConflictingLegacyIdOnNonChameLabFirmware()
    {
        var caps = EncodeCapabilities([1000, 3022]);
        var transport = new ScriptedLegacyTransport(r => r.RawCommand switch
        {
            (ushort)Command.GetDeviceCapabilities => (caps, Status.Success),
            (ushort)Command.IdteckScan => ([], Status.InvalidCmd),
            3022 => (Convert.FromHexString("AABBCCDDEEFF0011"), Status.LfTagOk),
            _ => ([], Status.InvalidCmd),
        });

        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var ex = await Assert.ThrowsAsync<ChameleonException>(() => client.LfScanAsync(TagSpecificType.Idteck));
        Assert.Equal(Status.InvalidCmd, ex.Status);
        Assert.DoesNotContain(transport.Requests, r => r.RawCommand == 3022);
    }

    private static byte[] EncodeCapabilities(ushort[] ids)
    {
        var bytes = new byte[ids.Length * 2];
        for (var i = 0; i < ids.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2), ids[i]);
        return bytes;
    }

    private sealed class ScriptedLegacyTransport(Func<ChameleonFrame, (byte[] Data, Status Status)> responder) : ITransport
    {
        private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();
        private readonly FrameParser _parser = new();
        public List<ChameleonFrame> Requests { get; } = [];
        public TransportKind Kind => TransportKind.Tcp;
        public string DisplayName => "Legacy command test device";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            foreach (var request in _parser.Push(data))
            {
                Requests.Add(request);
                var (payload, status) = responder(request);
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
