using System.Buffers.Binary;
using System.Text.Json.Nodes;
using ChameLab.Protocol;
using Xunit;

namespace ChameLab.Cli.Tests;

public class ProfileCommandTests
{
    [Fact]
    public async Task LargeLfListExportsImportsReordersAndSelectsWithoutChangingActiveSlot()
    {
        var fixture = new LfProfiles();
        var transport = new ScriptedTransport(fixture.Respond);
        using var output = new StringWriter();
        using var error = new StringWriter();
        await using var cli = new CliSession(output, error);
        await cli.AttachAsync(transport);
        var path = Path.GetTempFileName();
        try
        {
            Assert.Equal(0, await cli.ExecuteAsync("lf profiles get --slot 1 --json"));
            Assert.Contains("299", output.ToString());
            Assert.Equal(0, await cli.ExecuteAsync($"lf profiles export --slot 1 --file \"{path}\""));
            var exported = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            Assert.Equal(300, exported["cards"]!.AsArray().Count);
            Assert.Equal(299, (int)exported["selected"]!);
            Assert.Equal(0, await cli.ExecuteAsync("lf profiles frequency --slot 1 --index 299 --freq 134.2"));
            Assert.Equal(134200u, BinaryPrimitives.ReadUInt32BigEndian(fixture.Cards[299].AsSpan(18)));
            Assert.Equal(0, await cli.ExecuteAsync("lf profiles move --slot 1 --index 299 --to 0"));
            Assert.Equal(0, fixture.Selected);
            Assert.Equal(0, await cli.ExecuteAsync("lf profiles select --slot 1 --index 256"));
            Assert.Equal(256, fixture.Selected);
            Assert.Equal(0, await cli.ExecuteAsync("lf profiles mode --slot 1 --mode field --bursts 3 --silence 0.5"));
            Assert.Equal(1, fixture.Mode);
            Assert.Equal(3, fixture.TimingPrimary);
            Assert.Equal(5, fixture.TimingSilence);
            Assert.Equal(0, await cli.ExecuteAsync("lf profiles clear --slot 1"));
            Assert.Empty(fixture.Cards);
            Assert.Equal(0, await cli.ExecuteAsync($"lf profiles import --slot 1 --file \"{path}\""));
            Assert.Equal(300, fixture.Cards.Length);
            Assert.Equal(299, fixture.Selected);
            Assert.Equal("", error.ToString());
            Assert.DoesNotContain(transport.Requests, request => request.Command is Command.SetActiveSlot or Command.LfSetCycle or Command.LfSetCycleMode);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task FlashFailureIsReportedAndLeavesCommittedListAvailable()
    {
        var fixture = new LfProfiles { FailWrites = true };
        var transport = new ScriptedTransport(fixture.Respond);
        using var error = new StringWriter();
        await using var cli = new CliSession(TextWriter.Null, error);
        await cli.AttachAsync(transport);
        Assert.NotEqual(0, await cli.ExecuteAsync("lf profiles remove --slot 1 --index 299"));
        Assert.NotEmpty(error.ToString());
        Assert.Equal(300, fixture.Cards.Length);
        Assert.Equal(299, fixture.Selected);
        Assert.Equal(2, transport.Requests.Count(request => request.Command == Command.DiscardProfileStaging));
    }

    private sealed class LfProfiles
    {
        public byte[][] Cards = Enumerable.Range(0, 300).Select(i =>
        {
            var entry = new byte[22];
            BinaryPrimitives.WriteUInt16BigEndian(entry, 100);
            entry[2] = 1; entry[3] = (byte)(i >> 8); entry[4] = (byte)i;
            BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(18), 125000);
            return entry;
        }).ToArray();
        public int Selected = 299;
        public byte Mode = 2, TimingPrimary = 1, TimingSilence = 0;
        public bool FailWrites;
        private uint _revision = 7;
        private readonly List<byte[]> _pending = [];

        public ChameleonFrame? Respond(ChameleonFrame request)
        {
            var data = request.Data;
            if (request.Command == Command.GetDeviceCapabilities)
            {
                var caps = new byte[8];
                BinaryPrimitives.WriteUInt16BigEndian(caps, (ushort)Command.LfSelectProfile);
                BinaryPrimitives.WriteUInt16BigEndian(caps.AsSpan(2), (ushort)Command.DiscardProfileStaging);
                BinaryPrimitives.WriteUInt16BigEndian(caps.AsSpan(4), (ushort)Command.LfSetProfileMode);
                BinaryPrimitives.WriteUInt16BigEndian(caps.AsSpan(6), (ushort)Command.LfGetProfileMode);
                return ScriptedTransport.Reply(request, caps);
            }
            if (request.Command == Command.LfGetProfileMode)
            {
                var resp = new byte[7];
                resp[0] = Mode; resp[1] = TimingPrimary; resp[2] = TimingSilence;
                BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(3), _revision);
                return ScriptedTransport.Reply(request, resp);
            }
            if (request.Command == Command.LfSetProfileMode)
            {
                if (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(1)) != _revision)
                    return ScriptedTransport.Reply(request, status: Status.StateConflict);
                if (FailWrites) return ScriptedTransport.Reply(request, status: Status.FlashFull);
                Mode = data[5]; TimingPrimary = data[6]; TimingSilence = data[7];
                _revision++;
                return ScriptedTransport.Reply(request);
            }
            if (request.Command == Command.LfGetSlotProfiles)
            {
                var start = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(1));
                var count = Math.Min(32, Cards.Length - start);
                var page = new byte[12 + count * 22];
                BinaryPrimitives.WriteUInt32BigEndian(page, _revision);
                BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(4), (ushort)Cards.Length);
                BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(6), (ushort)Selected);
                BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(8), start);
                page[10] = 2; page[11] = (byte)count;
                for (var i = 0; i < count; i++) Cards[start + i].CopyTo(page, 12 + i * 22);
                return ScriptedTransport.Reply(request, page);
            }
            if (request.Command is Command.LfSetSlotProfiles or Command.LfSelectProfile)
            {
                if (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(1)) != _revision)
                    return ScriptedTransport.Reply(request, status: Status.StateConflict);
                if (FailWrites) return ScriptedTransport.Reply(request, status: Status.FlashFull);
                if (request.Command == Command.LfSelectProfile)
                {
                    Selected = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(5));
                    _revision++;
                }
                else
                {
                    var total = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(5));
                    var start = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(9));
                    if (start == 0) _pending.Clear();
                    for (var i = 0; i < data[11]; i++) _pending.Add(data.AsSpan(12 + i * 22, 22).ToArray());
                    if (_pending.Count == total)
                    {
                        Cards = _pending.ToArray();
                        Selected = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(7));
                        _revision++;
                    }
                }
                return ScriptedTransport.Reply(request);
            }
            if (request.Command == Command.DiscardProfileStaging) _pending.Clear();
            else Assert.True(request.Command is Command.SetSlotEnable or Command.SlotDataConfigSave, $"Unexpected command {request.Command}");
            return ScriptedTransport.Reply(request);
        }
    }
}
