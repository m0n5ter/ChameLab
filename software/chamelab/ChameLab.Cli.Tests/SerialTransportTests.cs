using System.Threading.Channels;
using ChameLab.Protocol;
using ChameLab.Transport;
using ChameLab.Transport.Serial;
using Xunit;

namespace ChameLab.Cli.Tests;

public class SerialTransportTests
{
    [Fact]
    public async Task ConcurrentDashboardReadsWaitForPreviousUsbResponse()
    {
        var transport = new SingleFrameDevice();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        Command[] commands = [Command.GetGitVersion, Command.GetDeviceModel, Command.GetDeviceChipId, Command.GetDeviceMode];
        var pending = commands.Select(command => connection.SendExpectAsync(command, Status.Success)).ToArray();
        try
        {
            // Hold the first reply: every other request must still be waiting to be sent.
            Assert.Equal(1, transport.Writes);
            transport.ReleaseReplies();
            var replies = await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(commands, replies.Select(reply => reply.Command));
            Assert.Equal(commands.Length, transport.Writes);
        }
        finally { transport.ReleaseReplies(); }
    }

    private sealed class SingleFrameDevice : ITransport
    {
        private readonly ITransport _serialPolicy = new SerialTransport("not-opened");
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource _allowReplies = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _awaitingRead;
        public int Writes { get; private set; }
        public TransportKind Kind => TransportKind.Serial;
        public string DisplayName => "Single-frame USB device";
        public bool IsConnected { get; private set; }
        public bool OneRequestAtATime => _serialPolicy.OneRequestAtATime;
        public Task ConnectAsync(CancellationToken ct = default) { IsConnected = true; return Task.CompletedTask; }
        public void ReleaseReplies() => _allowReplies.TrySetResult();

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            Writes++;
            if (Interlocked.Exchange(ref _awaitingRead, 1) != 0)
                throw new IOException("The firmware cannot retain another command before its previous reply is read.");
            var frame = Assert.Single(new FrameParser().Push(data));
            _incoming.Writer.TryWrite(FrameCodec.Encode(frame.Command, [], (ushort)Status.Success));
            return Task.CompletedTask;
        }

        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var reply = await _incoming.Reader.ReadAsync(ct);
            await _allowReplies.Task.WaitAsync(ct);
            reply.CopyTo(buffer);
            Interlocked.Exchange(ref _awaitingRead, 0);
            return reply.Length;
        }

        public async ValueTask DisposeAsync()
        {
            IsConnected = false;
            _incoming.Writer.TryComplete();
            await _serialPolicy.DisposeAsync();
        }
    }
}
