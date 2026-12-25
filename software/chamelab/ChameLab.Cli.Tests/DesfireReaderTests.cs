using System.Buffers.Binary;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class DesfireReaderTests
{
    private static byte[] CapBytes(params Command[] cmds)
    {
        var buf = new byte[cmds.Length * 2];
        for (var i = 0; i < cmds.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(i * 2, 2), (ushort)cmds[i]);
        return buf;
    }

    private static byte[] SessionExchangeResp(byte sid, byte[] payload, byte sw2) =>
        [1, sid, .. payload, 0x91, sw2];

    private static ScriptedTransport QueueTransport(params (Command Cmd, Status Status, byte[] Data)[] replies)
    {
        var queue = new Queue<(Command Cmd, Status Status, byte[] Data)>(replies);
        return new ScriptedTransport(req =>
        {
            Assert.True(queue.Count > 0, $"Unexpected command {req.Command}");
            var next = queue.Dequeue();
            Assert.Equal(next.Cmd, req.Command);
            return ScriptedTransport.Reply(req, next.Data, next.Status);
        });
    }

    [Fact]
    public async Task ReadsDesfireVersionAppsAndOpenFiles()
    {
        var transport = QueueTransport(
            (Command.GetDeviceCapabilities, Status.Success, CapBytes(Command.Hf14a4Session)),
            (Command.GetDeviceMode, Status.Success, [0]), // Tag mode
            (Command.ChangeDeviceMode, Status.Success, []), // Switch to Reader
            // Open session -> version=1, sid=7, uid(7), atqa(2), sak(1), ats(2)
            (Command.Hf14a4Session, Status.HfTagOk,
                [1, 7, 7, 0x04, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x44, 0x03, 0x20, 2, 0x05, 0x75]),
            // GetVersion (3 frames)
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, [0x04, 0x01, 0x01, 0x01, 0x00, 0x18, 0x05], 0xAF)),
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, [0x04, 0x01, 0x01, 0x01, 0x04, 0x18, 0x05], 0xAF)),
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, new byte[14], 0x00)),
            // Select master 000000 + GetKeySettings
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, [], 0x00)),
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, [0x0F, 0x01], 0x00)),
            // GetApplicationIds -> 3010F2
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, [0x30, 0x10, 0xF2], 0x00)),
            // Select 3010F2 + GetKeySettings + GetFileIds (0x04, 0x05)
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, [], 0x00)),
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, [0x0F, 0x02], 0x00)),
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, [0x04, 0x05], 0x00)),
            // File 0x04: StandardData, Plain, AR=EEEE (free read), size=4
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, [0x00, 0x00, 0xEE, 0xEE, 0x04, 0x00, 0x00], 0x00)),
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, [0xDE, 0xAD, 0xBE, 0xEF], 0x00)),
            // File 0x05: Value, Plain, AR=0000 (auth required)
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(7, [0x02, 0x00, 0x00, 0x00, 0, 0, 0, 0, 100, 0, 0, 0, 0, 0, 0, 0, 0], 0x00)),
            // Close session + restore Tag mode
            (Command.Hf14a4Session, Status.Success, []),
            (Command.ChangeDeviceMode, Status.Success, []));

        await using var conn = new ChameleonConnection(transport);
        await conn.OpenAsync();
        var client = new ChameleonClient(conn);

        var card = await DesfireReader.ReadAsync(client);
        Assert.Equal(TagSpecificType.Hf14a4, card.Tag);
        Assert.True(card.IsDesfireSnapshot);
        Assert.NotNull(card.Extra.Desfire);
        var snap = card.Extra.Desfire!;
        Assert.False(snap.IsPartial);
        Assert.Equal("MIFARE DESFire EV1", snap.Version.VariantName);
        Assert.Equal(4096, snap.Version.StorageSizeBytes);

        var app = Assert.Single(snap.Applications);
        Assert.Equal("3010F2", app.Aid);
        Assert.Equal(2, app.Files.Count);
        Assert.Equal(DesfireReadStatus.Ok, app.Files[0].Status);
        Assert.Equal("DEADBEEF", Convert.ToHexString(app.Files[0].Data));
        Assert.Equal(DesfireReadStatus.Unauthorized, app.Files[1].Status);

        // Round-trip JSON + Clone + ToSyncJson strips desfire
        var roundTrip = CardSave.FromJson(card.ToJson());
        Assert.NotNull(roundTrip.Extra.Desfire);
        Assert.Equal("DEADBEEF", Convert.ToHexString(roundTrip.Extra.Desfire!.Applications[0].Files[0].Data));

        var synced = CardSave.FromJson(card.ToSyncJson());
        Assert.Null(synced.Extra.Desfire);
        Assert.Equal(card.ContentHash(), synced.ContentHash());
    }

    [Fact]
    public async Task CardLostDuringReadProducesPartialSnapshot()
    {
        var transport = QueueTransport(
            (Command.GetDeviceCapabilities, Status.Success, CapBytes(Command.Hf14a4Session)),
            (Command.GetDeviceMode, Status.Success, [1]), // Already Reader
            (Command.Hf14a4Session, Status.HfTagOk,
                [1, 3, 7, 0x04, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x44, 0x03, 0x20, 2, 0x05, 0x75]),
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(3, [0x04, 0x01, 0x01, 0x01, 0x00, 0x18, 0x05], 0xAF)),
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(3, [0x04, 0x01, 0x01, 0x01, 0x04, 0x18, 0x05], 0xAF)),
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(3, new byte[14], 0x00)),
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(3, [], 0x00)),
            (Command.Hf14a4Session, Status.HfTagOk, SessionExchangeResp(3, [0x0F, 0x01], 0x00)),
            // Card lost on GetApplicationIds
            (Command.Hf14a4Session, Status.HfTagNo, []),
            // Close session
            (Command.Hf14a4Session, Status.Success, []));

        await using var conn = new ChameleonConnection(transport);
        await conn.OpenAsync();
        var client = new ChameleonClient(conn);

        var card = await DesfireReader.ReadAsync(client);
        Assert.NotNull(card.Extra.Desfire);
        Assert.True(card.Extra.Desfire!.IsPartial);
    }
}
