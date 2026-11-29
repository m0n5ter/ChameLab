using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Services;
using ChameLab.Sync;
using Xunit;

namespace ChameLab.Tests.Sync;

public partial class SyncServiceTests
{
    // Discovery is deterministic; all connections still use real TCP and Noise on loopback.
    private sealed class LocalNetwork
    {
        private readonly object _gate = new();
        private readonly Dictionary<Discovery, LanAnnouncement> _nodes = new();

        public ILanDiscovery Create() => new Discovery(this);

        private sealed class Discovery(LocalNetwork network) : ILanDiscovery
        {
            private int _port;
            public event Action<LanAnnouncement>? Found;
            public void Start(int port, IReadOnlyDictionary<string, string> text)
            {
                _port = port;
                Update(text);
            }
            public void Update(IReadOnlyDictionary<string, string> text)
            {
                KeyValuePair<Discovery, LanAnnouncement>[] peers;
                var announcement = new LanAnnouncement([new IPEndPoint(IPAddress.Loopback, _port)], text);
                lock (network._gate)
                {
                    network._nodes[this] = announcement;
                    peers = network._nodes.Where(pair => pair.Key != this).ToArray();
                }
                foreach (var peer in peers)
                {
                    peer.Key.Found?.Invoke(announcement);
                    Found?.Invoke(peer.Value);
                }
            }
            public void Browse()
            {
                LanAnnouncement[] peers;
                lock (network._gate) peers = network._nodes.Where(pair => pair.Key != this).Select(pair => pair.Value).ToArray();
                foreach (var peer in peers) Found?.Invoke(peer);
            }
            public void Dispose()
            {
                lock (network._gate) network._nodes.Remove(this);
            }
        }
    }

    public static IEnumerable<object[]> ThreeDeviceJoinCases()
    {
        foreach (var pairing in new[] { "code", "relay-qr", "lan-qr" })
        foreach (var first in new[] { "online", "paused", "restarted", "both-restarted", "third-offline" })
        foreach (var snapshot in new[] { false, true })
            yield return [pairing, first, snapshot];
    }

    private static async Task AddDevice(Node inviter, Node joining, string name, string pairing = "code")
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var invitation = await inviter.Sync.InviteAsync(timeout.Token);
        var qr = PairingCode.Parse(invitation.Qr)!;
        var code = pairing switch
        {
            "relay-qr" => (qr with { Lan = Array.Empty<IPEndPoint>() }).ToQr(),
            // Loopback makes LAN pairing deterministic without mDNS or a physical LAN.
            "lan-qr" => (qr with
            {
                Relay = null,
                Lan = [new IPEndPoint(IPAddress.Loopback, Assert.Single(qr.Lan.Select(e => e.Port).Distinct()))],
            }).ToQr(),
            _ => invitation.TypedCode!,
        };
        string? digits = null;
        var join = joining.Sync.JoinAsync(code, name, value => digits = value, timeout.Token);
        var request = await invitation.WaitAsync(timeout.Token);
        Assert.Equal(name, request.Name);
        Assert.Equal(pairing != "code", request.Digits is null);
        await invitation.AcceptAsync(timeout.Token);
        await join;
        Assert.Equal(request.Digits, digits);
        Assert.Equal(pairing == "lan-qr" ? "lan" : "relay",
            inviter.Sync.Members.Single(m => m.Id == joining.Sync.DeviceId).Link);
    }

    private static void AssertMembers(Node node, params Node[] members)
    {
        Assert.Equal(members.Select(m => m.Sync.DeviceId).OrderBy(id => id),
            node.Sync.Members.Select(m => m.Id).OrderBy(id => id));
        Assert.All(members, member => Assert.Equal(member.Sync.DeviceName,
            node.Sync.Members.Single(m => m.Id == member.Sync.DeviceId).Name));
        Assert.Single(node.Sync.Members, m => m.IsThis);
    }

    [Theory]
    [MemberData(nameof(ThreeDeviceJoinCases))]
    public async Task SecondDeviceAddsThirdAndFirstCatchesUp(string pairing, string first, bool snapshot)
    {
        await using var relay = await Setup();
        var aStore = new MemoryKeyValueStore();
        var bStore = new MemoryKeyValueStore();
        var a = new Node(aStore);
        var b = new Node(bStore);
        var c = new Node();
        try
        {
            await a.OnUi(() =>
            {
                a.Cards.Add(Card("a", "First card", "Shared"));
                a.Sync.CreateGroup("First");
            });
            await AddDevice(a, b, "Second", pairing);
            await Until(() => a.Sync.Status == SyncStatus.Online && b.Sync.Status == SyncStatus.Online,
                "first two devices online");
            if (first != "online")
            {
                await a.Sync.StopAsync();
                await Until(() => b.Sync.ConnectedCount == 0, "first device disconnected");
                await a.OnUi(() => a.Cards.Add(Card("offline-a", "First offline edit")));
            }
            await b.OnUi(() => b.Cards.Add(Card("b", "Second card", "Shared")));
            await c.OnUi(() =>
            {
                c.Cards.Add(Card("c", "Third card", "Shared"));
                c.Dictionaries.Add(new KeyDictionary { Id = "third-keys", Name = "Third keys", Keys = [[1, 2, 3, 4, 5, 6]] });
            });
            // Force initial transfer to C through the snapshot branch, rather than the op log.
            if (snapshot) b.Sync.Locked(doc => { doc.ClearLog(); return 0; });
            await AddDevice(b, c, "Third", pairing);
            AssertMembers(b, a, b, c);
            AssertMembers(c, a, b, c);
            if (first != "online")
            {
                Assert.Equal(2, a.Sync.Members.Count);
                Assert.DoesNotContain(a.Sync.Members, m => m.Id == c.Sync.DeviceId);
            }
            if (first == "third-offline")
            {
                await c.Sync.StopAsync();
                await Until(() => b.Sync.ConnectedCount == 0, "third device disconnected");
            }
            if (first is "restarted" or "both-restarted") a = new Node(aStore);
            if (first == "both-restarted")
            {
                // B must persist and forward C's admission after an application restart.
                await b.Sync.StopAsync();
                await Until(() => c.Sync.ConnectedCount == 0, "second device disconnected");
                b = new Node(bStore);
                b.Sync.Start();
            }
            // Force catch-up for A through a snapshot too, including C's membership and data.
            if (snapshot) b.Sync.Locked(doc => { doc.ClearLog(); return 0; });
            if (first != "online") a.Sync.Start();
            await Until(() => a.Sync.Members.Count == 3, "first device learned about third");
            foreach (var node in new[] { a, b, c }) AssertMembers(node, a, b, c);
            if (first == "third-offline")
            {
                Assert.False(a.Sync.Members.Single(m => m.Id == c.Sync.DeviceId).IsOnline);
                c.Sync.Start();
            }
            var expected = first == "online" ? new[] { "a", "b", "c" } : new[] { "a", "b", "c", "offline-a" };
            await Until(() => new[] { a, b, c }.All(n =>
                    n.Cards.Cards.Select(card => card.Id).OrderBy(id => id).SequenceEqual(expected)),
                "all three libraries converged");
            await Until(() => new[] { a, b, c }.All(n => n.Dictionaries.Dictionaries.Any(d => d.Id == "third-keys")),
                "third device dictionary on all devices");

            // Learning the member list must also yield a usable A-C channel, without B.
            await Until(() => a.Sync.Members.Any(m => m.Id == c.Sync.DeviceId && m.IsOnline)
                && c.Sync.Members.Any(m => m.Id == a.Sync.DeviceId && m.IsOnline), "direct first-third session");
            await b.Sync.StopAsync();
            await Until(() => a.Sync.ConnectedCount == 1 && c.Sync.ConnectedCount == 1, "second device offline");
            await a.OnUi(() => a.Cards.Add(Card("a-to-c", "Direct from first")));
            await c.OnUi(() => c.Cards.Add(Card("c-to-a", "Direct from third")));
            await Until(() => a.Cards.Cards.Any(card => card.Id == "c-to-a")
                && c.Cards.Cards.Any(card => card.Id == "a-to-c"), "bidirectional sync without inviter");

            await c.OnUi(() => c.Sync.Rename("Third renamed"));
            await Until(() => a.Sync.Members.Any(m => m.Id == c.Sync.DeviceId && m.Name == "Third renamed"),
                "third device rename on first");
            b.Sync.Start();
            await Until(() => b.Cards.Cards.Any(card => card.Id == "a-to-c")
                && b.Cards.Cards.Any(card => card.Id == "c-to-a")
                && b.Sync.Members.Any(m => m.Id == c.Sync.DeviceId && m.Name == "Third renamed"),
                "inviter caught up after returning");
            await b.Sync.StopAsync();
            await a.Sync.StopAsync();
            a = new Node(aStore);
            AssertMembers(a, a, b, c);
            a.Sync.Start();
            await Until(() => a.Sync.Members.Any(m => m.Id == c.Sync.DeviceId && m.IsOnline),
                "first remembered third after restart with inviter offline");
            await c.OnUi(() => c.Cards.Add(Card("after-restart", "Third after first restarted")));
            await Until(() => a.Cards.Cards.Any(card => card.Id == "after-restart"), "sync with persisted third member");
        }
        finally
        {
            await a.Sync.StopAsync();
            await b.Sync.StopAsync();
            await c.Sync.StopAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstWaitsForKnownInviterBeforeTrustingThird(bool inviterReturnsAfterTimeout)
    {
        await using var relay = await Setup();
        var a = new Node();
        var b = new Node();
        var c = new Node();
        try
        {
            await a.OnUi(() => a.Sync.CreateGroup("First"));
            await AddDevice(a, b, "Second");
            await a.Sync.StopAsync();
            await Until(() => b.Sync.ConnectedCount == 0, "first disconnected");
            await AddDevice(b, c, "Third");
            await b.Sync.StopAsync();
            await Until(() => c.Sync.ConnectedCount == 0, "inviter disconnected");
            await c.OnUi(() => c.Cards.Add(Card("third-offline", "Waiting for admission")));
            a.Sync.Start();
            await Until(() => a.Sync.Status == SyncStatus.Online && c.Sync.Status == SyncStatus.Online,
                "first and unknown third in the room");
            // An unknown key cannot supply its own authorization. A needs B's trusted session.
            await Task.Delay(TimeSpan.FromSeconds(inviterReturnsAfterTimeout ? 22 : 1));
            Assert.Equal(2, a.Sync.Members.Count);
            Assert.Equal(0, a.Sync.ConnectedCount);
            Assert.DoesNotContain(a.Cards.Cards, card => card.Id == "third-offline");
            b.Sync.Start();
            await Until(() => a.Sync.Members.Count == 3
                && a.Sync.Members.Any(m => m.Id == c.Sync.DeviceId && m.IsOnline)
                && a.Cards.Cards.Any(card => card.Id == "third-offline"), "admission after inviter returns");
            await b.Sync.StopAsync();
            await Until(() => a.Sync.ConnectedCount == 1 && c.Sync.ConnectedCount == 1, "direct session without inviter");
            await a.OnUi(() => a.Cards.Add(Card("first-direct", "Admission survived inviter departure")));
            await Until(() => c.Cards.Cards.Any(card => card.Id == "first-direct"), "direct sync after delayed admission");
        }
        finally
        {
            await a.Sync.StopAsync();
            await b.Sync.StopAsync();
            await c.Sync.StopAsync();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task CanceledThirdJoinKeepsOriginalDevicesInStep(bool firstOffline, bool afterAcceptance, bool lanOnly = false)
    {
        await using var relay = await Setup();
        if (lanOnly)
        {
            SyncService.Relays = () => [];
            SyncService.LanDiscovery = new LocalNetwork().Create;
        }
        var a = new Node();
        var b = new Node();
        var c = new Node();
        var previousUi = SyncService.Ui;
        var queued = new ConcurrentQueue<Action>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        try
        {
            await a.OnUi(() => a.Sync.CreateGroup("First"));
            await AddDevice(a, b, "Second", lanOnly ? "lan-qr" : "code");
            if (firstOffline)
            {
                await a.Sync.StopAsync();
                await Until(() => b.Sync.ConnectedCount == 0, "first disconnected");
            }
            await using var invitation = await b.Sync.InviteAsync(timeout.Token);
            if (afterAcceptance) SyncService.Ui = queued.Enqueue;
            var join = c.Sync.JoinAsync(lanOnly ? invitation.Qr : invitation.TypedCode!, "Third", null, cancellation.Token);
            await invitation.WaitAsync(timeout.Token);
            Task accept;
            if (afterAcceptance)
            {
                accept = invitation.AcceptAsync(timeout.Token);
                await Until(() => c.Sync.IsEnabled, "third received welcome");
                if (!firstOffline) await Until(() => a.Sync.Members.Count == 3, "first received provisional admission");
                Assert.False(accept.IsCompleted);
                cancellation.Cancel();
            }
            else
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => join);
                accept = invitation.AcceptAsync(timeout.Token);
            }
            if (afterAcceptance) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => join);
            await Assert.ThrowsAnyAsync<IOException>(() => accept);
            SyncService.Ui = previousUi;
            while (queued.TryDequeue(out var action)) previousUi(action);
            Assert.False(c.Sync.IsEnabled);
            AssertMembers(b, a, b);
            if (firstOffline) a.Sync.Start();
            await b.OnUi(() => b.Cards.Add(Card("after-cancel", "Still in the same group")));
            await Until(() => a.Sync.Members.Count == 2
                && a.Cards.Cards.Any(card => card.Id == "after-cancel"), "original devices sync after canceled admission");
        }
        finally
        {
            SyncService.Ui = previousUi;
            while (queued.TryDequeue(out var action)) previousUi(action);
            await a.Sync.StopAsync();
            await b.Sync.StopAsync();
            await c.Sync.StopAsync();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    [InlineData(1, true)]
    public async Task RoomRotationRecoversOfflineFirstAfterRestartAndBlocksRevokedThird(int rotations, bool preferLan = false)
    {
        await using var relay = await Setup();
        if (preferLan) SyncService.LanDiscovery = new LocalNetwork().Create;
        var bStore = new MemoryKeyValueStore();
        var a = new Node();
        var b = new Node(bStore);
        var c = new Node();
        try
        {
            await a.OnUi(() => a.Sync.CreateGroup("First"));
            await AddDevice(a, b, "Second", preferLan ? "lan-qr" : "code");
            var originalRoom = a.Sync.Locked(doc => (string?)doc.Find(EntityTypes.Group, "group")?.Value("room"));
            await a.Sync.StopAsync();
            await Until(() => b.Sync.ConnectedCount == 0, "first disconnected");
            await AddDevice(b, c, "Third", preferLan ? "lan-qr" : "code");
            var removed = c.Sync.DeviceId!;
            for (var i = 0; i < rotations; i++) await b.OnUi(() => b.Sync.Remove(removed));
            await Until(() => c.Sync.ConnectedCount == 0, "revoked third disconnected");
            Assert.Contains(originalRoom, new SyncStorage(bStore).LoadRooms());
            if (rotations > SyncDocument.HistoryDepth)
                Assert.DoesNotContain(b.Sync.Locked(doc => doc.Find(EntityTypes.Group, "group")!.Fields["room"].Versions),
                    version => (string?)version.Value == originalRoom);
            await b.Sync.StopAsync();
            b = new Node(bStore);
            b.Sync.Start();
            await b.OnUi(() => b.Cards.Add(Card("after-rotation", "Only active members receive this")));
            a.Sync.Start();
            await Until(() => a.Cards.Cards.Any(card => card.Id == "after-rotation"), "offline first recovered after inviter restart");
            AssertMembers(a, a, b);
            AssertMembers(b, a, b);
            Assert.NotNull(a.Sync.Locked(doc => doc.RevokedAfter(removed)));
            Assert.DoesNotContain(c.Cards.Cards, card => card.Id == "after-rotation");
            Assert.NotEqual(originalRoom, a.Sync.Locked(doc => (string?)doc.Find(EntityTypes.Group, "group")?.Value("room")));
            await Until(() => new SyncStorage(bStore).LoadRooms().Count == 1, "obsolete recovery rooms pruned");
            await c.OnUi(() => c.Cards.Add(Card("revoked-edit", "Must not reach active members")));
            await a.OnUi(() => a.Cards.Add(Card("active-edit", "Still syncing")));
            await Until(() => b.Cards.Cards.Any(card => card.Id == "active-edit"), "active members still sync");
            Assert.DoesNotContain(a.Cards.Cards, card => card.Id == "revoked-edit");
            Assert.DoesNotContain(b.Cards.Cards, card => card.Id == "revoked-edit");
        }
        finally
        {
            await a.Sync.StopAsync();
            await b.Sync.StopAsync();
            await c.Sync.StopAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondAddsThirdAndFirstLearnsOverLanWithoutRelay(bool firstOffline)
    {
        await using var relay = await Setup();
        SyncService.Relays = () => [];
        SyncService.LanDiscovery = new LocalNetwork().Create;
        var a = new Node();
        var b = new Node();
        var c = new Node();
        try
        {
            await a.OnUi(() => a.Sync.CreateGroup("First"));
            await AddDevice(a, b, "Second", "lan-qr");
            if (firstOffline)
            {
                await a.Sync.StopAsync();
                await Until(() => b.Sync.ConnectedCount == 0, "first disconnected from LAN");
            }
            await AddDevice(b, c, "Third", "lan-qr");
            if (firstOffline) a.Sync.Start();
            await Until(() => a.Sync.Members.Count == 3 && a.Sync.Members.Any(m => m.Id == c.Sync.DeviceId && m.IsOnline),
                "first learned third over LAN without relay");
            await b.Sync.StopAsync();
            await Until(() => a.Sync.ConnectedCount == 1 && c.Sync.ConnectedCount == 1, "direct LAN session");
            await c.OnUi(() => c.Cards.Add(Card("lan-third", "Third on local network")));
            await Until(() => a.Cards.Cards.Any(card => card.Id == "lan-third"), "direct LAN sync without inviter");
            Assert.Equal("lan", a.Sync.Members.Single(m => m.Id == c.Sync.DeviceId).Link);
        }
        finally
        {
            await a.Sync.StopAsync();
            await b.Sync.StopAsync();
            await c.Sync.StopAsync();
        }
    }
}
