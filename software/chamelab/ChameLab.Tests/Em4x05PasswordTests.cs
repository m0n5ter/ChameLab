using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.Transport;
using Xunit;

namespace ChameLab.Tests;

public class Em4x05PasswordTests
{
    private static readonly byte[] Electra = Convert.FromHexString("123456789AFEDCBA9876543210");

    [Fact]
    public async Task RejectsLegacyFirmwareBeforeWriting()
    {
        var transport = new TagTransport { Extension = false };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ChameleonClient(connection).WriteEm4x05Async(Electra));
        Assert.DoesNotContain(transport.Requests, r => r.Command is Command.Em410xWriteToEm4x05 or Command.Em4x05WriteWord);
    }

    [Fact]
    public async Task DictionaryFindsZeroWithoutProbeWritesAndPreservesProtection()
    {
        var transport = new TagTransport { Password = 0, Config = 0x0015805F };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var wrong = Convert.FromHexString("CAFEBABE");
        var result = await Em4x05PasswordRecovery.WriteAsync(new(connection), Electra,
            [wrong, wrong, new byte[4]], Em4x05PasswordMode.Keep);
        Assert.Equal(new byte[4], result.Key);
        Assert.Equal(new byte[4], result.NewKey);
        var checks = transport.Requests.Where(r => r.Command == Command.Em4x05Scan && r.Data.Length == 5).ToArray();
        Assert.Equal(2, checks.Length);
        Assert.Equal(new byte[] { 1, 0, 0, 0, 0 }, checks[1].Data);
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Em4x05WriteWord);
        var write = Assert.Single(transport.Requests, r => r.Command == Command.Em410xWriteToEm4x05);
        Assert.Equal(23, write.Data.Length);
        Assert.Equal(Electra, write.Data[1..14]);
        Assert.Equal(0x10, write.Data[14]);
        Assert.Equal(DeviceMode.Tag, transport.Mode);
    }

    [Fact]
    public async Task WrongDictionaryNeverModifiesTheTag()
    {
        var transport = new TagTransport { Password = 0x12345678, Config = 0x0015805F };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Em4x05PasswordRecovery.WriteAsync(new(connection), Electra,
            [new byte[4]], Em4x05PasswordMode.Clear));
        Assert.DoesNotContain(transport.Requests, r => r.Command is Command.Em4x05WriteWord or Command.Em410xWriteToEm4x05);
        Assert.Equal(DeviceMode.Tag, transport.Mode);
    }

    [Theory]
    [InlineData(Em4x05PasswordMode.Clear, 0x11)]
    [InlineData(Em4x05PasswordMode.Set, 0x12)]
    public async Task SendsExplicitProtectionChoiceAndZeroNewPassword(Em4x05PasswordMode mode, int flags)
    {
        var transport = new TagTransport { Password = 0xCAFEBABE, Config = 0x0015805F };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await Em4x05PasswordRecovery.WriteAsync(new(connection), Electra,
            [Convert.FromHexString("CAFEBABE")], mode, new byte[4]);
        var write = Assert.Single(transport.Requests, r => r.Command == Command.Em410xWriteToEm4x05);
        Assert.Equal(flags, write.Data[14]);
        Assert.Equal(Convert.FromHexString("CAFEBABE00000000"), write.Data[15..]);
        if (mode == Em4x05PasswordMode.Clear) Assert.Null(result.NewKey);
        else Assert.Equal(new byte[4], result.NewKey);
    }

    [Fact]
    public async Task OpenTagCanBeClonedWithoutKnowingStoredPassword()
    {
        var transport = new TagTransport { Password = 0xDEADBEEF };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await Em4x05PasswordRecovery.WriteAsync(new(connection), Electra, [], Em4x05PasswordMode.Keep);
        Assert.Null(result.Key);
        Assert.Null(result.NewKey);
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Em4x05Scan && r.Data.Length == 5);
        Assert.Equal(0, Assert.Single(transport.Requests, r => r.Command == Command.Em410xWriteToEm4x05).Data[14]);
    }

    [Fact]
    public async Task SettingPasswordOnOpenTagStillRequiresTheActualCurrentPassword()
    {
        var transport = new TagTransport { Password = 0xDEADBEEF };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Em4x05PasswordRecovery.WriteAsync(new(connection), Electra,
            [new byte[4]], Em4x05PasswordMode.Set, new byte[4]));
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Em410xWriteToEm4x05);
    }

    [Fact]
    public async Task CapturesOriginalBroadcastIdAndTriesItsKnownPasswordFirst()
    {
        var originalId = Convert.FromHexString("AABBCCDDEE");
        var oldPwd = Convert.FromHexString("11223344");
        var newPwd = Convert.FromHexString("55667788");
        var transport = new TagTransport
        {
            Password = 0x11223344,
            Config = 0x0015805F,
            OriginalEm410xId = originalId,
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();

        LfScanResult? observedOriginal = null;
        var result = await Em4x05PasswordRecovery.WriteAsync(new(connection), Electra,
            [Convert.FromHexString("CAFEBABE")], Em4x05PasswordMode.Set, newPwd,
            originalRead: orig => observedOriginal = orig,
            knownPasswordAsync: orig => Task.FromResult<byte[]?>(orig.Id.SequenceEqual(originalId) ? oldPwd : null));

        Assert.NotNull(observedOriginal);
        Assert.Equal(originalId, observedOriginal!.Id);
        Assert.NotNull(result.Original);
        Assert.Equal(originalId, result.Original!.Id);
        Assert.Equal(oldPwd, result.Key);
        Assert.Equal(newPwd, result.NewKey);
        // The known password was prepended, so only one LOGIN check was needed.
        Assert.Single(transport.Requests, r => r.Command == Command.Em4x05Scan && r.Data.Length == 5);
    }

    [Fact]
    public async Task StandalonePasswordChangeVerifiesZeroAndKeepsCardData()
    {
        var transport = new TagTransport { Password = 0xCAFEBABE, Config = 0x0015805F };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        await client.SetEm4x05PasswordAsync(Convert.FromHexString("CAFEBABE"), new byte[4]);
        Assert.Equal(0u, transport.Password);
        Assert.NotEqual(0u, transport.Config & 0x00100000);
        await client.SetEm4x05PasswordAsync(new byte[4], null);
        Assert.Equal(0u, transport.Config & 0x00140000);
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Em410xWriteToEm4x05);
        Assert.All(transport.Requests.Where(r => r.Command == Command.Em4x05WriteWord), r => Assert.Contains(r.Data[0], new byte[] { 2, 4 }));
    }

    private sealed class TagTransport : ITransport
    {
        private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();
        private readonly FrameParser _parser = new();
        public bool Extension { get; init; } = true;
        public uint Password { get; set; }
        public uint Config { get; set; } = 0x0001805F;
        public byte[]? OriginalEm410xId { get; init; }
        public DeviceMode Mode { get; private set; } = DeviceMode.Tag;
        public List<ChameleonFrame> Requests { get; } = [];
        public TransportKind Kind => TransportKind.Tcp;
        public string DisplayName => "EM4305 protocol model";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            foreach (var r in _parser.Push(data))
            {
                Requests.Add(r);
                byte[] reply = [];
                var status = Status.Success;
                switch (r.Command)
                {
                    case Command.ChangeDeviceMode: Mode = (DeviceMode)r.Data[0]; break;
                    case Command.GetDeviceMode: reply = [(byte)Mode]; break;
                    case Command.Em410xScan:
                        if (OriginalEm410xId is { } origId)
                        {
                            status = Status.LfTagOk;
                            var type = (ushort)TagSpecificType.Em410x64;
                            reply = [(byte)(type >> 8), (byte)type, .. origId];
                        }
                        else
                        {
                            status = Status.LfTagNoFound;
                        }
                        break;
                    case Command.Em4x05Scan:
                        status = Status.LfTagOk;
                        reply = !Extension ? new byte[14] : r.Data.Length == 1 ? [1] :
                            [(byte)(BinaryPrimitives.ReadUInt32BigEndian(r.Data.AsSpan(1)) == Password ? 1 : 0)];
                        break;
                    case Command.Em4x05ReadWord:
                        status = Status.LfTagOk;
                        reply = new byte[4];
                        BinaryPrimitives.WriteUInt32BigEndian(reply, r.Data[0] == 1 ? 0x12345678 : Config);
                        break;
                    case Command.Em4x05WriteWord:
                        status = Status.LfTagOk;
                        if (r.Data[0] == 2) Password = BinaryPrimitives.ReadUInt32BigEndian(r.Data.AsSpan(1));
                        else Config = BinaryPrimitives.ReadUInt32BigEndian(r.Data.AsSpan(1));
                        break;
                    case Command.Em410xWriteToEm4x05: status = Status.LfTagOk; break;
                }
                _replies.Writer.TryWrite(FrameCodec.Encode(r.Command, reply, (ushort)status));
            }
            return Task.CompletedTask;
        }
        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var data = await _replies.Reader.ReadAsync(ct);
            data.CopyTo(buffer);
            return data.Length;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
