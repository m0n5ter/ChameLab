using System;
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

public sealed class LfProfileSetProtocolTests
{
    [Fact]
    public void ProfileCommandsUseDedicatedExtensionIds()
    {
        Assert.Equal((ushort)5920, (ushort)Command.LfSetProfileSet);
        Assert.Equal((ushort)5921, (ushort)Command.LfGetProfileSet);
        Assert.Equal((ushort)5922, (ushort)Command.LfGetAllProfileSets);
    }

    [Fact]
    public async Task WritesReadsAndEnumeratesIndependentSlotProfileSets()
    {
        var transport = new ProfileTransport(supportsProfiles: true);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var set = new LfProfileSet([
            Card(TagSpecificType.Em410x, "0001020304", LfEmulationProfile.KHz134_83),
            Card(TagSpecificType.Em410xElectra, "0102030405060708090A0B0C0D", LfEmulationProfile.KHz130),
        ]);

        Assert.True(await client.SetLfProfileSetAsync(3, set));
        await client.SetActiveSlotAsync(3);
        Assert.True(set.SameAs((await client.GetLfProfileSetAsync())!));
        var all = await client.GetAllLfProfileSetsAsync();
        Assert.NotNull(all);
        Assert.True(set.SameAs(all![2]));
        Assert.Empty(all[0].Cards);

        var commands = transport.Requests.Where(r => r.Command != Command.GetDeviceCapabilities)
            .Select(r => r.Command).ToArray();
        Assert.Equal(new[] { Command.LfSetProfileSet, Command.SetActiveSlot, Command.LfGetProfileSet,
            Command.LfGetAllProfileSets }, commands);
        var setRequest = transport.Requests.Single(r => r.Command == Command.LfSetProfileSet);
        Assert.Equal(2, setRequest.Data[0]); // wire slot index is zero based
        Assert.True(set.SameAs(LfProfileSet.Decode(setRequest.Data.AsSpan(1))));
    }

    [Fact]
    public async Task OlderFirmwareNeverReceivesUnsupportedProfileCommands()
    {
        var transport = new ProfileTransport(supportsProfiles: false);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var set = new LfProfileSet([Card(TagSpecificType.Em410x, "0001020304", LfEmulationProfile.KHz125)]);

        Assert.Null(await client.GetLfProfileSetAsync());
        Assert.Null(await client.GetAllLfProfileSetsAsync());
        Assert.False(await client.SetLfProfileSetAsync(1, set));
        Assert.DoesNotContain(transport.Requests, r =>
            r.Command is Command.LfSetProfileSet or Command.LfGetProfileSet or Command.LfGetAllProfileSets);
    }

    [Fact]
    public async Task InvalidSetIsRejectedBeforeAnyProtocolWrite()
    {
        var transport = new ProfileTransport(supportsProfiles: true);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var invalid = new LfProfileSet([
            new LfProfileCard(TagSpecificType.Em410x, [1, 2], LfEmulationProfile.Standard)]);
        await Assert.ThrowsAsync<ArgumentException>(() => client.SetLfProfileSetAsync(1, invalid));
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task SlotCopyWritesProfilesAfterTheCycleList()
    {
        var transport = new ProfileTransport(supportsProfiles: true);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var main = new CardSave
        {
            Tag = TagSpecificType.Em410x,
            Uid = Convert.FromHexString("0001020304"),
            LfEmulationProfile = LfEmulationProfile.KHz134_83,
        };
        var extra = new LfCycleCard(TagSpecificType.Em410xElectra,
            Convert.FromHexString("0102030405060708090A0B0C0D")) { Profile = LfEmulationProfile.KHz125 };
        var cycle = new LfCardCycle([extra]);
        var profiles = LfProfileSet.FromMainAndCycle(main, cycle);

        await client.WriteSlotContentAsync(3, new SlotContent(3, null,
            new SlotSide(main, "Electra", null, true), SlotEmulatorSettings.None, cycle, profiles));

        var requests = transport.Requests.Select((request, index) => (request, index)).ToArray();
        var cycleIndex = Array.FindIndex(requests, pair => pair.request.Command == Command.LfSetCycle);
        var profileSets = requests.Where(pair => pair.request.Command == Command.LfSetProfileSet).ToArray();
        Assert.Equal(2, profileSets.Length); // one-card upload, then the complete copied set
        Assert.True(cycleIndex < profileSets[^1].index);
        Assert.True(profiles.SameAs(LfProfileSet.Decode(profileSets[^1].request.Data.AsSpan(1))));
        Assert.Equal(Command.SlotDataConfigSave, requests[^1].request.Command);
    }

    private static LfProfileCard Card(TagSpecificType type, string id, LfEmulationProfile profile) =>
        new(type, Convert.FromHexString(id), profile);

    private sealed class ProfileTransport : ITransport
    {
        private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();
        private readonly FrameParser _parser = new();
        private readonly byte[][] _records = Enumerable.Range(0, 8)
            .Select(_ => LfProfileSet.Empty.Encode()).ToArray();
        private readonly bool _supportsProfiles;
        private byte _active;
        private byte[] _cycle = [0];

        public ProfileTransport(bool supportsProfiles) => _supportsProfiles = supportsProfiles;
        public List<ChameleonFrame> Requests { get; } = [];
        public TransportKind Kind => TransportKind.Tcp;
        public string DisplayName => "LF profile test device";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            foreach (var request in _parser.Push(data))
            {
                Requests.Add(request);
                if (request.Command == Command.SetActiveSlot) _active = request.Data[0];
                if (request.Command == Command.LfSetProfileSet)
                    _records[request.Data[0]] = request.Data.AsSpan(1).ToArray();
                if (request.Command == Command.LfSetCycle) _cycle = request.Data.ToArray();
                var response = request.Command switch
                {
                    Command.GetDeviceCapabilities => Capabilities(),
                    Command.LfGetProfileSet => _records[_active],
                    Command.LfGetAllProfileSets => _records.SelectMany(record => record).ToArray(),
                    Command.LfGetCycle => _cycle,
                    _ => [],
                };
                _replies.Writer.TryWrite(FrameCodec.Encode(request.Command, response, (ushort)Status.Success));
            }
            return Task.CompletedTask;
        }

        private byte[] Capabilities()
        {
            var commands = _supportsProfiles
                ? new ushort[] { (ushort)Command.LfSetProfileSet, (ushort)Command.LfGetProfileSet,
                    (ushort)Command.LfGetAllProfileSets, (ushort)Command.LfSetCycle, (ushort)Command.LfGetCycle }
                : [];
            return commands.SelectMany(command => new[] { (byte)(command >> 8), (byte)command }).ToArray();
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
