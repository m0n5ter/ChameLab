using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChameLab.Crypto;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;

namespace ChameLab.Cli;

public sealed partial class CliSession
{
    private partial void RegisterIso14443()
    {
        Add("hf seos eview", async (a, ct) =>
        {
            var slot = await Slot(a, ct);
            var (fields, hash, encryption) = await SeosData(slot, ct);
            foreach (var (name, value) in fields) Print($"{name}: {Convert.ToHexString(value)}");
            Print($"Hash: {hash}; encryption: {encryption}");
        });
        Add("hf seos eload", async (a, ct) =>
        {
            var slot = await Slot(a, ct);
            var (fields, hash, encryption) = await SeosData(slot, ct);
            foreach (var name in fields.Keys.ToArray()) if (a.Has(name)) fields[name] = a.Hex(name);
            Range(fields["data"].Length, 2, 255, "data length"); Range(fields["oid"].Length, 1, 32, "OID length");
            Range(fields["tag"].Length, 1, 2, "tag length"); Range(fields["diversifier"].Length, 1, 16, "diversifier length");
            _ = BerTlv.Read(fields["data"]);
            var payload = fields.Values.SelectMany(b => new[] { B(b.Length) }.Concat(b)).Concat([hash, encryption]).ToArray();
            await UpdateIdentity(a, ct);
            await Client.WriteSeosSlotDataAsync(slot, payload, ct);
        });
        Add("hf seos keys", async (a, ct) =>
        {
            byte[] keys = [.. a.Hex("auth", 16), .. a.Hex("privenc", 16), .. a.Hex("privmac", 16)];
            await Client.WriteSeosSlotKeysAsync(await Slot(a, ct), keys, ct);
        });
        Add("emv scan", EmvScanAsync);
        Add("emv load", async (a, ct) =>
        {
            if (await Client.SupportsSlotScopedCommandsAsync(ct))
            {
                await EmvLoadAsync(a, useSlotCmds: true, ct);
                return;
            }
            await InSlot(a, ct, () => EmvLoadAsync(a, useSlotCmds: false, ct));
        });
        Add("emv debug", async (_, ct) =>
        {
            var b = await Wire(6010, null, ct);
            if (b.Length < 4) throw new InvalidDataException("Invalid debug response.");
            Print($"I-blocks received: {b[0]}; sent: {b[1]}; PCB: {b[2]:X2}; static match: {b[3] != 0}");
        });
        Add("emv apdu", async (a, ct) =>
        {
                        var timeout = Range(a.Int("timeout"), 1000, 60000, "timeout");
            while (true)
            {
                var watch = Stopwatch.StartNew(); byte[]? request = null;
                while (watch.ElapsedMilliseconds < timeout)
                {
                    var f = await Client.Connection.SendAsync((Command)6000, ct: ct);
                    if (f.Status == Status.Success) { request = f.Data; break; }
                    if (f.Status != Status.HfTagNo) throw new ChameleonException(f.Status.Describe(), f.Status);
                    await Task.Delay(20, ct);
                }
                if (request is null) { Print("No APDU received within timeout."); return; }
                Print("Reader: " + Convert.ToHexString(request)); Output.Write("Response (hex, or quit): ");
                var line = await Host.ReadLineAsync(ct);
                if (line is null || line.Trim() is "quit" or "exit") return;
                var response = HexText(line); await Wire(6001, [.. U16(response.Length), .. response], ct);
            }
        });
        Add("hf emrtd info", (args, ct) => EmrtdAsync(args, false, ct));
        Add("hf emrtd dump", (args, ct) => EmrtdAsync(args, true, ct));
        Add("hf des info", DesInfoAsync);
        Add("hf des read", DesReadAsync);
        Add("hf des chk", DesCheckAsync);
    }

    private async Task<(Dictionary<string, byte[]> Fields, byte Hash, byte Encryption)> SeosData(int slot, CancellationToken ct)
    {
        if ((await Client.GetAllSlotsAsync(ct)).Single(s => s.Index == slot).HfType != TagSpecificType.Seos)
            throw new InvalidOperationException("The active slot is not SEOS.");
        var r = new PacketReader(await Client.ReadSeosSlotDataAsync(slot, ct));
        var fields = new Dictionary<string, byte[]>();
        foreach (var name in new[] { "data", "oid", "tag", "diversifier" }) fields[name] = r.Take(r.Byte());
        return (fields, r.Byte(), r.Byte());
    }

    private async Task EmvScanAsync(CliArguments a, CancellationToken ct)
    {
        var mode = await Client.GetDeviceModeAsync(ct);
        try
        {
            await Client.SetDeviceModeAsync(DeviceMode.Reader, ct);
            var capture = EmvCapture.Decode(await Wire(6005, null, ct, 15000));
            var document = capture.ToJson(); var text = document.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            Print(text);
            if (!string.IsNullOrEmpty(a.Get("file"))) await File.WriteAllTextAsync(FilePath(a.Text("file")), text, ct);
            if (a.Has("slot")) await InstallEmv(capture, Range(a.Int("slot"), 1, 8, "slot"), ct);
        }
        finally { if (Connected) await Client.SetDeviceModeAsync(mode, CancellationToken.None); }
    }

    private async Task EmvLoadAsync(CliArguments a, bool useSlotCmds, CancellationToken ct)
    {
        var slot = await Slot(a, ct);
        if (a.Flag("clear"))
        {
            if (useSlotCmds) await Client.SetHf14a4SlotStaticResponseAsync(slot, [0], ct);
            else await Wire(6003, [0], ct);
            return;
        }
        if (a.Has("cmd") || a.Has("resp"))
        {
            if (!a.Has("cmd") || !a.Has("resp")) throw new ArgumentException("Provide both --cmd and --resp.");
            await AddApduPair(HexText(a.Text("cmd")), HexText(a.Text("resp")), ct, useSlotCmds ? slot : null); return;
        }
        if (a.Flag("defaults"))
        {
            if (useSlotCmds) await Client.SetHf14a4SlotStaticResponseAsync(slot, [0], ct);
            else await Wire(6003, [0], ct);
            foreach (var pair in new[] {
                ("00A404000E325041592E5359532E4444463031", "6F23840E325041592E5359532E4444463031A511BF0C0E610C4F07A00000000410108701019000"),
                ("00A4040007A0000000041010", "6F1D8407A0000000041010A512500A4D6173746572436172648701019F38009000"),
                ("80A80000", "6985") }) await AddApduPair(HexText(pair.Item1), HexText(pair.Item2), ct, useSlotCmds ? slot : null);
            return;
        }
        if (string.IsNullOrEmpty(a.Get("file"))) throw new ArgumentException("Specify --file, --cmd/--resp, --clear or --defaults.");
        var capture = EmvCapture.FromJson(JsonNode.Parse(await File.ReadAllTextAsync(FilePath(a.Text("file")), ct))!.AsObject());
        await InstallEmv(capture, slot, ct);
    }
    private async Task InstallEmv(EmvCapture capture, int slot, CancellationToken ct)
    {
        ValidateEmvInstallation(capture);
        if (await Client.SupportsSlotScopedCommandsAsync(ct))
        {
            await Client.SetSlotTagTypeAsync(slot, TagSpecificType.Hf14a4, ct);
            await Client.SetSlotDataDefaultAsync(slot, TagSpecificType.Hf14a4, ct);
            await Client.SetSlotEnableAsync(slot, TagSenseType.Hf, true, ct);
            await Client.Hf14aSetAntiCollDataAsync(slot, capture.Uid, capture.Atqa, capture.Sak, capture.Ats, ct);
            await Client.SetHf14a4SlotStaticResponseAsync(slot, [0], ct);
            foreach (var pair in capture.Pairs) await AddApduPair(pair.Command, pair.Response, ct, slot);
            await Client.SaveSlotConfigAsync(ct);
            Print($"Slot {slot}: installed {capture.Pairs.Count} APDU responses.");
            return;
        }
        var previous = await Client.GetActiveSlotAsync(ct);
        try
        {
            await Client.SetActiveSlotAsync(slot, ct);
            await Client.SetSlotTagTypeAsync(slot, TagSpecificType.Hf14a4, ct);
            await Client.SetSlotDataDefaultAsync(slot, TagSpecificType.Hf14a4, ct);
            await Client.SetSlotEnableAsync(slot, TagSenseType.Hf, true, ct);
            await Wire(6002, [B(capture.Uid.Length), .. capture.Uid, .. capture.Atqa, capture.Sak, B(capture.Ats.Length), .. capture.Ats], ct);
            await Wire(6003, [0], ct);
            foreach (var pair in capture.Pairs) await AddApduPair(pair.Command, pair.Response, ct);
            await Client.SaveSlotConfigAsync(ct);
            Print($"Slot {slot}: installed {capture.Pairs.Count} APDU responses.");
        }
        finally { if (Connected) await Client.SetActiveSlotAsync(previous, CancellationToken.None); }
    }
    private async Task AddApduPair(byte[] command, byte[] response, CancellationToken ct, int? slot = null)
    {
        Range(command.Length, 1, 255, "APDU command length"); Range(response.Length, 2, 253, "APDU response length supported by persistent firmware slots");
        byte[] payload = [B(command.Length), .. command, .. U16(response.Length), .. response];
        if (slot is { } targetSlot) await Client.SetHf14a4SlotStaticResponseAsync(targetSlot, payload, ct);
        else await Wire(6003, payload, ct);
    }
    internal static void ValidateEmvInstallation(EmvCapture capture)
    {
        Range(capture.Pairs.Count, 1, 12, "APDU response count supported by firmware slots");
        Range(capture.Ats.Length, 0, 254, "ATS length");
        foreach (var pair in capture.Pairs)
        {
            Range(pair.Command.Length, 1, 255, "APDU command length");
            Range(pair.Response.Length, 2, 253, "APDU response length supported by persistent firmware slots");
        }
        if (capture.Pairs.Select(p => Convert.ToHexString(p.Command.AsSpan(0, Math.Min(16, p.Command.Length)))).Distinct().Count() != capture.Pairs.Count)
            throw new ArgumentException("Firmware matches only the first 16 command bytes; this capture contains ambiguous APDU responses.");
    }
    internal static byte[] HexText(string text) => Convert.FromHexString(string.Concat(text.Where(c => !char.IsWhiteSpace(c))));

    private async Task DesInfoAsync(CliArguments _, CancellationToken ct)
    {
        if (await Client.SupportsHf14a4SessionAsync(ct))
        {
            var card = await DesfireReader.ReadAsync(Client, new DesfireReadOptions { ReadOpenFiles = false }, ct: ct);
            PrintDesfireSummary(card);
            return;
        }

        Print("Note: update firmware for full ISO 14443-4 session and DESFire file reading.");
        var version = await DesExchange(0x60, [], ct);
        Print("Hardware: " + Convert.ToHexString(version[..^1]));
        if (version[^1] == 0xAF)
        {
            var sw = await DesExchange(0xAF, [], ct); Print("Software: " + Convert.ToHexString(sw[..^1]));
            if (sw[^1] == 0xAF) Print("Manufacturing: " + Convert.ToHexString((await DesExchange(0xAF, [], ct))[..^1]));
        }
        foreach (var aid in await DesApplications(ct))
        {
            Print("AID: " + Convert.ToHexString(aid));
            var selected = await DesExchange(0x5A, aid, ct);
            if (selected[^1] == 0) Print("Key settings: " + Convert.ToHexString(await DesExchange(0x45, [], ct)));
        }
    }

    private async Task DesReadAsync(CliArguments a, CancellationToken ct)
    {
        if (!await Client.SupportsHf14a4SessionAsync(ct))
            throw new NotSupportedException("Firmware update required to read DESFire files (ISO 14443-4 session command 2901 not supported).");

        var options = new DesfireReadOptions { ReadOpenFiles = !a.Flag("catalog_only") };
        var card = await DesfireReader.ReadAsync(Client, options, ct: ct);
        PrintDesfireSummary(card);

        if (!string.IsNullOrEmpty(a.Get("out")))
        {
            var path = FilePath(a.Text("out"));
            var json = card.ToJson().ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(path, json, ct);
            Print($"Saved DESFire snapshot to {path}");
        }
    }

    private void PrintDesfireSummary(CardSave card)
    {
        var snap = card.Extra.Desfire;
        if (snap is null) return;
        Print($"Chip: {snap.Version.VariantName} ({snap.Version.StorageSizeBytes} B)");
        Print($"UID: {card.UidHex}");
        Print($"Hardware: {Convert.ToHexString(snap.Version.Hardware)}");
        Print($"Software: {Convert.ToHexString(snap.Version.Software)}");
        Print($"Manufacturing: {Convert.ToHexString(snap.Version.Manufacturing)}");
        if (snap.MasterKeySettings.HasValue && snap.MasterMaxKeys.HasValue)
            Print($"Master key settings: {snap.MasterKeySettings.Value:X2} {snap.MasterMaxKeys.Value:X2}");
        if (snap.IsPartial)
            Print("Warning: snapshot is partial (card lost during read).");
        Print($"Directory: {snap.DirectoryStatus} ({snap.Applications.Count} application(s))");
        foreach (var app in snap.Applications)
        {
            var ks = app.KeySettings.HasValue && app.MaxKeys.HasValue
                ? $" (keys {app.KeySettings.Value:X2} {app.MaxKeys.Value:X2})"
                : string.Empty;
            Print($"  AID {app.Aid}{ks}: {app.FileListStatus}, {app.Files.Count} file(s)");
            foreach (var file in app.Files)
            {
                var detail = file.FileType switch
                {
                    DesfireFileType.Value when file.Value.HasValue => $"value={file.Value.Value}",
                    DesfireFileType.LinearRecord or DesfireFileType.CyclicRecord => $"{file.Records.Count}/{file.CurrentRecords} rec x {file.Size}B",
                    _ => $"{file.Data.Length}/{file.Size}B",
                };
                Print($"    File 0x{file.FileId:X2} ({file.FileType}, {file.CommMode}, AR={file.AccessRights:X4}): {file.Status} [{detail}]");
            }
        }
    }

    private async Task<byte[]> DesExchange(byte ins, byte[] data, CancellationToken ct)
    {
        var apdu = data.Length == 0 ? new byte[] { 0x90, ins, 0, 0, 0 } : [0x90, ins, 0, 0, B(data.Length), .. data, 0];
        var reply = await Wire(6004, apdu, ct);
        if (reply.Length < 2 || reply[^2] != 0x91) throw new InvalidDataException("Invalid DESFire response: " + Convert.ToHexString(reply));
        return [.. reply[..^2], reply[^1]];
    }
    private async Task<List<byte[]>> DesApplications(CancellationToken ct)
    {
        var result = new List<byte[]>(); var response = await DesExchange(0x6A, [], ct);
        for (var frame = 0; frame < 128; frame++)
        {
            for (var i = 0; i + 3 <= response.Length - 1; i += 3) result.Add(response[i..(i + 3)]);
            if (response[^1] != 0xAF) return result;
            response = await DesExchange(0xAF, [], ct);
        }
        throw new InvalidDataException("Too many DESFire continuation frames.");
    }
    private async Task DesCheckAsync(CliArguments a, CancellationToken ct)
    {
        Range(a.Int("keyno"), 0, 13, "keyno");
        var deadline = Stopwatch.StartNew(); var timeout = Range(a.Int("timeout"), 1, 60000, "timeout");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { if ((await Client.Hf14aScanAsync(ct)).Count > 0) break; }
            catch (ChameleonException ex) when (ex.Status == Status.HfTagNo && deadline.ElapsedMilliseconds < timeout) { }
            if (deadline.ElapsedMilliseconds >= timeout) throw new TimeoutException("No card found.");
            await Task.Delay(100, ct);
        }
        var aids = a.Has("aid") ? new List<byte[]> { a.Hex("aid", 3) } : new List<byte[]> { new byte[3] };
        if (!a.Has("aid")) aids.AddRange(await DesApplications(ct));
        var keys = new List<byte[]>();
        if (a.Has("key")) keys.Add(HexText(a.Text("key")));
        else
        {
            using var s = typeof(CliSession).Assembly.GetManifestResourceStream("ChameLab.Cli.DesfireKeys.json")!;
            keys.AddRange(JsonSerializer.Deserialize(s, CliJsonContext.Default.StringArray)!.Select(HexText));
            if (a.Has("file")) keys.AddRange(File.ReadLines(FilePath(a.Text("file"))).Select(l => l.Split('#')[0].Trim()).Where(l => l.Length > 0).Select(HexText));
            if (a.Flag("pattern1b")) for (var b = 0; b < 256; b++) { keys.Add(Enumerable.Repeat((byte)b, 8).ToArray()); keys.Add(Enumerable.Repeat((byte)b, 16).ToArray()); }
            if (a.Flag("pattern2b")) for (var n = 0; n < 65536; n++) keys.Add(Enumerable.Range(0, 16).Select(i => (byte)(i % 2 == 0 ? n >> 8 : n & 255)).ToArray());
        }
        if (keys.Any(k => k.Length is not (8 or 16 or 24))) throw new ArgumentException("DESFire keys must contain 8, 16 or 24 bytes.");
        keys = keys.DistinctBy(Convert.ToHexString).ToList();
        foreach (var aid in aids)
        {
            var found = false;
            foreach (var key in keys)
            {
                foreach (var aes in key.Length == 16 ? new[] { true, false } : new[] { false })
                {
                    ct.ThrowIfCancellationRequested();
                    if ((await DesExchange(0x5A, aid, ct))[^1] != 0) throw new IOException("Could not select application.");
                    if (await DesAuthenticate(key, B(a.Int("keyno")), aes, ct))
                    { Print($"AID {Convert.ToHexString(aid)} {(aes ? "AES" : "DES/3DES")}: {Convert.ToHexString(key)}"); found = true; break; }
                }
                if (found) break;
            }
            if (!found) Print($"AID {Convert.ToHexString(aid)}: no key found.");
        }
    }
    private async Task<bool> DesAuthenticate(byte[] key, byte keyNumber, bool aes, CancellationToken ct)
    {
        var ins = aes ? (byte)0xAA : key.Length == 24 ? (byte)0x1A : (byte)0x0A;
        var first = await DesExchange(ins, [keyNumber], ct);
        if (first[^1] != 0xAF) return false;
        var encB = first[..^1]; var block = aes ? 16 : 8;
        if (encB.Length != block) throw new InvalidDataException("Invalid encrypted nonce length.");
        var b = CardCipher.Cbc(false, aes, key, new byte[block], encB);
        var rndA = RandomNumberGenerator.GetBytes(block);
        var encrypted = CardCipher.Cbc(true, aes, key, encB, [.. rndA, .. b[1..], b[0]]);
        var response = await DesExchange(0xAF, encrypted, ct);
        if (response[^1] != 0 || response.Length != block + 1) return false;
        var verified = CardCipher.Cbc(false, aes, key, encrypted[^block..], response[..^1]);
        return CryptographicOperations.FixedTimeEquals(verified, [.. rndA[1..], rndA[0]]);
    }
}
