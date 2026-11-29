using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Sync;
using Xunit;

namespace ChameLab.Tests.Sync;

public class RelayRoomTests
{
    [Fact]
    public async Task ClosingOnePeerNotifiesItAndKeepsOtherPeersConnected()
    {
        await using var relay = await TestRelay.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        const string room = "three_device_close_test_room";
        await using var a = await RelayRoom.JoinAsync(relay.Server, room, ct);
        await using var b = await RelayRoom.JoinAsync(relay.Server, room, ct);
        var ab = (await a.Arrivals.ReadAsync(ct)).Link;
        var ba = (await b.Arrivals.ReadAsync(ct)).Link;
        await using var c = await RelayRoom.JoinAsync(relay.Server, room, ct);
        var ac = (await a.Arrivals.ReadAsync(ct)).Link;
        var bc = (await b.Arrivals.ReadAsync(ct)).Link;
        var cPeers = new[] { (await c.Arrivals.ReadAsync(ct)).Link, (await c.Arrivals.ReadAsync(ct)).Link };

        await ab.DisposeAsync();
        Assert.Null(await ba.ReceiveAsync(ct));
        await ac.SendAsync(new byte[] { 1 }, ct);
        await bc.SendAsync(new byte[] { 2 }, ct);
        var packets = await Task.WhenAll(cPeers.Select(peer => peer.ReceiveAsync(ct)));
        Assert.Equal(new byte[] { 1, 2 }, packets.Select(packet => Assert.Single(packet!)).Order().ToArray());
    }
}
