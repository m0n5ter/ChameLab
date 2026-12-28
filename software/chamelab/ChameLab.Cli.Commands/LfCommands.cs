using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;

namespace ChameLab.Cli;

public sealed partial class CliSession
{
    private async Task TraceEm4x05LoginAsync(byte[] password, CancellationToken ct)
    {
        var trace = await Wire((int)Command.Em4x05Scan, [2, .. password], ct, 5000);
        if (trace.Length != 68 || trace[1] > 5 || trace[2] > 8)
            throw new IOException("EM4305 LOGIN tracing requires updated ChameLab firmware.");

        var intervals = new List<ushort>();
        for (var offset = 4; offset < trace.Length; offset += 2)
        {
            var interval = BinaryPrimitives.ReadUInt16BigEndian(trace.AsSpan(offset));
            if (interval == 0) break;
            intervals.Add(interval);
        }
        Print($"Carrier cycles from end of TX, then between edges: {string.Join(" ", intervals)}");
        if (trace[2] > 0)
        {
            var modulation = trace[1] < 2 ? "Manchester" : "Bi-phase";
            var rate = trace[1] % 2 == 0 ? 64 : 32;
            var prefix = Convert.ToString(trace[3], 2).PadLeft(trace[2], '0');
            Print($"{modulation} RF/{rate} prefix: {prefix}");
        }
        if (trace[0] == 2)
            throw new IOException("Reply matches the LOGIN error pattern. Check the password and RF signal.");
        if (trace[0] != 1 && intervals.Count == 0)
            throw new IOException("No reply edges captured.");
        if (trace[0] != 1) throw new IOException("No valid LOGIN acknowledgement decoded.");
        Print("Password verified by LOGIN.");
    }

    private static readonly (string Path, TagSpecificType Type, int Scan, int Write)[] LfFamilies =
    [
        ("em 410x", TagSpecificType.Em410x, 3000, 3001),
        ("hid prox", TagSpecificType.HidProx, 3002, 3003),
        ("ioprox", TagSpecificType.IoProx, 3010, 3011),
        ("pac", TagSpecificType.Pac, 3014, 3015),
        ("viking", TagSpecificType.Viking, 3004, 3005),
        ("jablotron", TagSpecificType.Jablotron, 3019, 3020),
        ("idteck", TagSpecificType.Idteck, (int)Command.IdteckScan, 3018),
        ("indala", TagSpecificType.Indala, (int)Command.Indala, (int)Command.Indala),
        ("pyramid", TagSpecificType.FarpointePyramid, 3021, (int)Command.LfT55xxWrite),
        ("paradox", TagSpecificType.Paradox, (int)Command.LfAutoScan, (int)Command.LfT55xxWrite)
    ];

    private partial void RegisterLf()
    {
        foreach (var family in LfFamilies)
        {
            if (family.Scan != 0) Add($"lf {family.Path} read", async (a, ct) =>
            {
                if (family.Type == TagSpecificType.Em410x)
                {
                    var card = await Client.Em410xScanAsync(ct); Print($"{card.Type}: {card.IdHex}");
                }
                else if (family.Type is TagSpecificType.Indala or TagSpecificType.Paradox or TagSpecificType.Idteck)
                {
                    var card = await Client.LfScanAsync(family.Type, ct);
                    PrintLf(card.Type, card.Id);
                }
                else
                {
                    var bytes = await Wire(family.Scan, family.Type == TagSpecificType.HidProx ? [B(a.Has("format") ? CommandCatalog.EnumValue("HIDFormat", a.Text("format")) : 0)] : null, ct, 4000);
                    PrintLf(family.Type, bytes);
                }
            });
            if (family.Write != 0) Add($"lf {family.Path} write", async (a, ct) =>
            {
                if (family.Type == TagSpecificType.Em410x && a.Flag("em4305"))
                {
                    await WriteEm4305Async(a, a.Hex("id"), ct);
                    return;
                }
                if (new[] { "pwd", "dict", "new_pwd", "clear_pwd" }.Any(a.Has)) throw new ArgumentException("Password options require --em4305.");
                var electra = family.Type == TagSpecificType.Em410x && a.Hex("id").Length == 13;
                var type = electra ? TagSpecificType.Em410xElectra : family.Type;
                await WriteLf(type, electra ? 3006 : family.Write, await LfId(type, a, ct), ct);
            });
            Add($"lf {family.Path} econfig", async (a, ct) =>
            {
                var useSlotCmds = await Client.SupportsSlotScopedCommandsAsync(ct);
                var slot = useSlotCmds ? await Slot(a, ct) : 0;
                if (new[] { "id", "cn", "raw", "raw8", "fc", "ver" }.Any(a.Has))
                {
                    var setType = family.Type == TagSpecificType.Em410x && a.Has("id") && a.Hex("id").Length == 13
                        ? TagSpecificType.Em410xElectra
                        : family.Type;
                    if (useSlotCmds)
                        await Client.SetLfEmulatorIdAsync(slot, setType, await LfId(setType, a, ct), ct);
                    else
                        await Client.SetLfEmulatorIdAsync(setType, await LfId(setType, a, ct), ct);
                }
                var currentId = useSlotCmds
                    ? await Client.GetLfEmulatorIdAsync(slot, family.Type, ct)
                    : await Client.GetLfEmulatorIdAsync(family.Type, ct);
                var displayType = family.Type == TagSpecificType.Em410x && currentId.Length == 13
                    ? TagSpecificType.Em410xElectra
                    : family.Type;
                PrintLf(displayType, currentId);
            });
        }
        Add("lf search", async (_, ct) =>
        {
            var tag = await Client.LfAutoScanAsync(ct);
            PrintLf(tag.Type, tag.Id);
        });
        Add("lf em 4x05 read", async (a, ct) =>
        {
            var data = await Wire(3030, a.Has("pwd") ? a.Hex("pwd", 4) : [], ct, 5000);
            if (data.Length != 14) throw new InvalidDataException("Invalid EM4305 scan response.");
            var config = BinaryPrimitives.ReadUInt32BigEndian(data);
            Print($"EM4205/EM4305 UID: {BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4)):X8} (block {data[13]}); config: {config:X8}");
            Print($"RF/{((config & 63) + 1) * 2}; encoder: {(config >> 6) & 15}; last read word: {(config >> 14) & 15}");
            if ((config & (1 << 18)) != 0) Print("Read login required.");
            if ((config & (1 << 20)) != 0) Print("Write login required.");
        });
        Add("lf em 4x05 rdbl", async (a, ct) => Print($"{await ReadEm4305Word(a, ct):X8}"));
        Add("lf em 4x05 wrbl", async (a, ct) =>
        {
            var block = Range(a.Int("block"), 2, 13, "writable block"); var word = a.Hex("data", 4);
            var client = Client;
            await client.RequireEm4x05ExtensionAsync(ct);
            await client.WriteEm4x05WordAsync(B(block), BinaryPrimitives.ReadUInt32BigEndian(word), a.Has("pwd") ? a.Hex("pwd", 4) : null, ct);
            if (block == 2)
            {
                if (!await client.CheckEm4x05PasswordAsync(word, ct)) throw new IOException("Password verification failed.");
                Print("Password written and verified by LOGIN."); return;
            }
            if (await ReadEm4305Word(a, ct) != BinaryPrimitives.ReadUInt32BigEndian(word)) throw new IOException("EM4305 read-back did not match.");
            Print("Word written and verified.");
        });
        Add("lf em 4x05 check", async (a, ct) =>
        {
            var password = a.Hex("pwd", 4);
            if (a.Flag("trace"))
            {
                await TraceEm4x05LoginAsync(password, ct);
                return;
            }
            if (!await Client.CheckEm4x05PasswordAsync(password, ct)) throw new IOException("Password not accepted.");
            Print("Password verified by LOGIN.");
        });
        Add("lf em 4x05 recover", async (a, ct) =>
        {
            var client = Client;
            await client.RequireEm4x05ExtensionAsync(ct);
            var uid = await client.ReadEm4x05WordAsync(1, ct: ct);
            foreach (var key in Em4305Keys(a))
            {
                if (await client.ReadEm4x05WordAsync(1, ct: ct) != uid) throw new IOException("Tag changed.");
                if (!await client.CheckEm4x05PasswordAsync(key, ct)) continue;
                Print($"Password: {Convert.ToHexString(key)}"); return;
            }
            throw new IOException("No matching password in dictionary.");
        });
        Add("lf em 4x05 password", async (a, ct) =>
        {
            if (a.Has("new_pwd") == a.Flag("clear_pwd")) throw new ArgumentException("Choose --new-pwd or --clear-pwd.");
            var client = Client;
            await client.SetEm4x05PasswordAsync(a.Hex("pwd", 4), a.Has("new_pwd") ? a.Hex("new_pwd", 4) : null, ct);
            Print(a.Flag("clear_pwd") ? "Password protection removed; stored password unchanged." : "Password set and verified.");
        });
        Add("lf pcf7931 read", async (a, ct) =>
        {
            if (a.Has("rawenv"))
            {
                var path = FilePath(a.Text("rawenv"));
                var env = await Client.CapturePcf7931RawAsync(lastWrite: false, ct);
                await File.WriteAllBytesAsync(path, env, ct);
                Print($"Captured {env.Length} envelope samples -> {path}");
                return;
            }
            var dump = await Client.ReadPcf7931Async(ct);
            var numbering = dump.NumberedFromBlock1
                ? "from block 1 (RFB/RLB/RB1)"
                : "assumed RFB=0 (block 1 not transmitted)";
            Print($"Blocks per cycle: {dump.Period}, numbering {numbering}");
            for (var blk = 0; blk < Pcf7931Dump.BlockCount; blk++)
            {
                if (!dump.IsBlockValid(blk))
                {
                    Print($" blk {blk}: not transmitted / not decoded");
                    continue;
                }
                var chunk = dump.GetBlock(blk);
                var ascii = new string(chunk.Select(b => b is >= 32 and < 127 ? (char)b : '.').ToArray());
                Print($" blk {blk}: {Hex.Spaced(chunk)}  |{ascii}|  x{dump.Copies[blk]}");
            }
            if (dump.HasConfirmedBlock0)
            {
                var prot = Enumerable.Range(0, Pcf7931Dump.BlockCount).Where(dump.IsBlockWriteProtected).ToArray();
                var pwdText = dump.PasswordRequired ? "hidden (reads as zero)" : Hex.Spaced(dump.Password);
                var protText = prot.Length > 0 ? string.Join(", ", prot) : "none";
                Print($" Block 0: PAC={(dump.PasswordRequired ? 1 : 0)} (password {(dump.PasswordRequired ? "required" : "not required")}), password {pwdText}, write-protected blocks: {protText}");
            }
            if (dump.HasBlock1)
            {
                Print($" Block 1: sync {Hex.Spaced(dump.SyncPattern)}, RFB={dump.Rfb}, RLB={dump.Rlb}, RB1={(dump.Rb1 ? 1 : 0)}");
            }
        });
        Add("lf pcf7931 write", async (a, ct) =>
        {
            var block = B(Range(a.Int("block"), 0, Pcf7931Dump.BlockCount - 1, "block"));
            var pwd = a.Has("pwd") ? a.Hex("pwd", Pcf7931Dump.PasswordLength) : null;
            List<Pcf7931ByteWrite> writes;
            if (a.Has("block_data"))
            {
                var blkBytes = a.Hex("block_data", Pcf7931Dump.BlockSize);
                writes = blkBytes.Select((v, i) => new Pcf7931ByteWrite(block, (byte)i, v)).ToList();
            }
            else if (a.Has("byte") && a.Has("data"))
            {
                var byteAddr = B(Range(a.Int("byte"), 0, Pcf7931Dump.BlockSize - 1, "byte"));
                var val = a.Hex("data", 1)[0];
                writes = [new Pcf7931ByteWrite(block, byteAddr, val)];
            }
            else
            {
                throw new ArgumentException("Provide either --byte/--data or --block-data.");
            }

            var force = a.Flag("force");
            if (block == 0 && !force)
                throw new ArgumentException("Refusing to write control block 0 without --force.");

            var debugPath = a.Has("debug") ? FilePath(a.Text("debug")) : null;
            var noSkip = a.Flag("no_skip");
            var client = Client;
            var initial = await client.TryReadPcf7931Async(tries: 2, ct)
                ?? throw new IOException("Could not read the tag; nothing written.");
            if (initial.HasConfirmedBlock0)
            {
                if (initial.IsBlockWriteProtected(block))
                    throw new IOException($"Block {block} is write-protected (BWP=0x{initial.WriteProtectionMask:x2}); the tag will refuse it.");
                if (initial.PasswordRequired && pwd is null)
                    throw new ArgumentException("The tag requires a password (PAC=1): pass --pwd.");
            }

            var failed = false;
            await client.WritePcf7931BytesAsync(
                writes,
                pwd,
                force,
                noSkip,
                debug: debugPath is not null,
                currentDump: initial,
                onOutcome: async o =>
                {
                    var label = $" blk {o.Block} byte {o.ByteAddress,2} <= {o.Value:x2} :";
                    if (o.Skipped)
                    {
                        Print($"{label} already set, skipped");
                        return;
                    }
                    if (debugPath is not null && o.Result is { } dbg)
                    {
                        var env = await client.CapturePcf7931RawAsync(lastWrite: true, ct);
                        var path = writes.Count == 1 ? debugPath : $"{debugPath}.{o.ByteAddress}";
                        await File.WriteAllBytesAsync(path, env, ct);
                        Print($"   debug: {env.Length} samples from T0 {dbg.RawStart} -> {path} (PMC pulse at T0 {dbg.PulseAt}, frame end at T0 {dbg.TxEnd})");
                    }
                    if (o.Verified)
                    {
                        var detail = o.ConfirmedByReadBack ? "confirmed by read-back" : "tag echoed";
                        Print($"{label} OK ({detail} {Hex.Spaced(o.BlockData ?? [])})");
                        return;
                    }
                    failed = true;
                    Print($"{label} NOT VERIFIED");
                    if (o.Result is { } r)
                    {
                        if (r.ReadBackBlock is not null)
                            Print($"   tag echoed {Hex.Spaced(r.ReadBackBlock)} {r.RbOffset} T0 after the frame");
                        else
                            Print("   no read-after-write block: the tag did not enter program mode, or rejected the frame (password, protection, parity)");
                        Print($"   power-up timing: probe {r.FirstRiseA} T0, write session {r.FirstRiseB} T0");
                    }
                },
                ct: ct);

            if (failed)
                throw new IOException("PCF7931 write verification failed.");
            Print("Write complete.");
        });
        Add("lf generic adcread", async (_, ct) => Print(await Wire(3009, null, ct)));
        Add("lf clone", async (a, ct) =>
        {
            if (a.Text("type") == "hid" && (!a.Has("format") || !a.Has("cn"))) throw new ArgumentException("HID clone requires --format and --cn.");
            var path = a.Text("type") switch { "em410x" or "electra" => "em 410x", "hid" => "hid prox", var p => p };
            var f = LfFamilies.Single(x => x.Path == path);
            var electra = a.Text("type") == "electra";
            var type = electra ? TagSpecificType.Em410xElectra : f.Type;
            if (a.Flag("em4305"))
            {
                if (type is not (TagSpecificType.Em410x or TagSpecificType.Em410xElectra)) throw new ArgumentException("EM4305 cloning supports EM410x and Electra.");
                await WriteEm4305Async(a, await LfId(type, a, ct), ct); return;
            }
            if (new[] { "pwd", "dict", "new_pwd", "clear_pwd" }.Any(a.Has)) throw new ArgumentException("Password options require --em4305.");
            await WriteLf(type, electra ? 3006 : f.Write, await LfId(type, a, ct), ct);
        });
        Add("lf sniff", async (a, ct) =>
        {
            _lfCapture = await Client.LfSniffAsync(Range(a.Int("timeout"), 1, 10000, "timeout"), ct);
            Json(LfSniff.Summarize(_lfCapture));
            if (a.Has("out")) await File.WriteAllBytesAsync(FilePath(a.Text("out")), _lfCapture, ct);
            if (a.Flag("hex")) Dump(_lfCapture, 16);
        });
        Add("data hexsamples", (a, _) => { Dump(Capture().Take(Range(a.Int("num"), 1, int.MaxValue, "num")).ToArray(), 16); return Task.CompletedTask; });
        Add("data modulation", (_, _) => { Json(LfSniff.DetectModulation(Capture())); return Task.CompletedTask; });
        Add("data manrawdecode", (a, _) =>
        {
            var d = LfSniff.DecodeManchester(Capture(), Range(a.Int("clock"), 2, 65535, "clock"), a.Flag("invert"));
            Print(d.BitString); Print(d.Hex); Print($"Errors: {d.Errors}"); return Task.CompletedTask;
        });
        Add("data plot", PlotLfAsync);
    }

    private byte[][] Em4305Keys(CliArguments a)
    {
        if (a.Has("pwd") && a.Has("dict")) throw new ArgumentException("Choose --pwd or --dict.");
        if (a.Has("pwd")) return [a.Hex("pwd", 4)];
        return a.Has("dict") ? File.ReadLines(FilePath(a.Text("dict")))
            .Select(line => line.Split('#')[0].Trim()).Where(line => line.Length != 0)
            .Select(HexText).Where(key => key.Length == 4).DistinctBy(Convert.ToHexString).ToArray() : [];
    }

    private async Task WriteEm4305Async(CliArguments a, byte[] id, CancellationToken ct)
    {
        if (id.Length is not (5 or 13)) throw new ArgumentException("Use a 5-byte EM410x ID or a 13-byte Electra ID.");
        if (a.Has("new_pwd") && a.Flag("clear_pwd")) throw new ArgumentException("Choose --new-pwd or --clear-pwd.");
        var mode = a.Has("new_pwd") ? Em4x05PasswordMode.Set : a.Flag("clear_pwd") ? Em4x05PasswordMode.Clear : Em4x05PasswordMode.Keep;
        var result = await Em4x05PasswordRecovery.WriteAsync(Client, id, Em4305Keys(a), mode,
            a.Has("new_pwd") ? a.Hex("new_pwd", 4) : null, ct: ct);
        Print($"{(id.Length == 13 ? "Electra" : "EM410x")} written to EM4305 and verified.");
        if (result.Key is { } found) Print($"Matched password: {Convert.ToHexString(found)}");
        Print(result.NewKey is { } final ? $"Password: {Convert.ToHexString(final)}" : "Password protection disabled.");
    }

    private byte[] Capture() => _lfCapture ?? throw new InvalidOperationException("No capture in buffer - run lf sniff first.");
    private async Task<uint> ReadEm4305Word(CliArguments a, CancellationToken ct)
    {
        var bytes = await Wire(3036, [B(Range(a.Int("block"), 0, 15, "block")), .. (a.Has("pwd") ? a.Hex("pwd", 4) : [])], ct);
        if (bytes.Length != 4) throw new InvalidDataException("Invalid EM4305 word response.");
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }
    private void Dump(byte[] data, int width)
    {
        for (var i = 0; i < data.Length; i += width)
        {
            var row = data.AsSpan(i, Math.Min(width, data.Length - i));
            Print($"{i / width,4} | {Convert.ToHexString(row)} | {new string(row.ToArray().Select(b => b is >= 32 and < 127 ? (char)b : '.').ToArray())}");
        }
    }

    private async Task WriteLf(TagSpecificType type, int command, byte[] id, CancellationToken ct)
    {
        if (type is TagSpecificType.FarpointePyramid or TagSpecificType.Indala or TagSpecificType.Paradox)
        {
            await Client.WriteLfToT55xxAsync(type, id, ct: ct);
            Print($"{type.DisplayName()} frame written to T55xx and verified.");
            return;
        }
        var expected = type.LfIdLength();
        if (id.Length != expected) throw new ArgumentException($"{type} requires {expected} ID bytes.");
        await Wire(command, [.. id, .. ChameleonClient.DefaultT55xxKey, .. ChameleonClient.DefaultT55xxOldKeys.SelectMany(k => k)], ct, 5000);
        Print("Write sent. T55xx does not acknowledge writes; scan the tag to verify it.");
    }

    private async Task<byte[]> LfId(TagSpecificType type, CliArguments a, CancellationToken ct)
    {
        switch (type)
        {
            case TagSpecificType.HidProx:
                var formatName = a.Text("format", "H10301");
                var format = CommandCatalog.EnumValue("HIDFormat", formatName);
                HidLimits.Validate(formatName, a.Long("fc"), a.Long("cn"), a.Long("il"), a.Long("oem"));
                var cn = a.Long("cn"); if (cn < 0 || cn > 0xFFFFFFFFFFL) throw new ArgumentException("Invalid HID card number.");
                return [B(format), .. U32(checked((uint)a.Long("fc"))), B((int)(cn >> 32)), .. U32((uint)(cn & uint.MaxValue)), B(a.Int("il")), .. U16(a.Int("oem"))];
            case TagSpecificType.IoProx:
                if (a.Has("raw8")) return await Wire(3012, a.Hex("raw8", 8), ct);
                var fc = a.Text("fc", "0");
                var facility = fc.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? int.Parse(fc[2..], NumberStyles.HexNumber) : int.Parse(fc, CultureInfo.InvariantCulture);
                return await Wire(3013, [B(a.Int("ver", 1)), B(facility), .. U16(a.Int("cn"))], ct);
            case TagSpecificType.Pac:
                if (a.Has("raw")) return DecodePac(a.Hex("raw", 16));
                var card = a.Text("cn", a.Text("id"));
                if (card.Length != 8 || card.Any(c => c > 127)) throw new ArgumentException("PAC card number must be eight ASCII characters.");
                return Encoding.ASCII.GetBytes(card);
            case TagSpecificType.Paradox:
                if (a.Has("raw") || a.Has("id"))
                {
                    var frame = a.Hex(a.Has("raw") ? "raw" : "id", ParadoxFrame.Length);
                    if (!ParadoxFrame.TryDecode(frame, out _, out _)) throw new ArgumentException("Invalid Paradox frame.");
                    return frame;
                }
                if (!a.Has("fc") || !a.Has("cn")) throw new ArgumentException("Provide both --fc and --cn, or --raw.");
                return ParadoxFrame.Encode(B(a.Int("fc")), checked((ushort)a.Int("cn")));
            case TagSpecificType.FarpointePyramid:
                if (a.Has("raw")) return a.Hex("raw", 16);
                if (a.Has("id")) return a.Hex("id", 16);
                if (!a.Has("fc") || !a.Has("cn")) throw new ArgumentException("Provide both --fc and --cn, or --raw.");
                return PyramidFrame.Encode26(B(a.Int("fc")), checked((ushort)a.Int("cn")));
            case TagSpecificType.Idteck:
                var id = a.Hex("id"); if (id.Length == 4) id = [0x49, 0x44, 0x54, 0x4B, .. id];
                if (id.Length != 8) throw new ArgumentException("IDTECK ID must contain four or eight bytes.");
                return id;
            case TagSpecificType.Indala:
                var indala = a.Hex("id"); if (indala.Length == 4) indala = [0xA0, 0x00, 0x00, 0x00, .. indala];
                if (indala.Length != 8) throw new ArgumentException("Indala ID must contain four or eight bytes.");
                return indala;
            default: return a.Hex("id", type.LfIdLength());
        }
    }

    private void PrintLf(TagSpecificType type, byte[] id)
    {
        Print($"{type.DisplayName()}: {Convert.ToHexString(id)}");
        if (type == TagSpecificType.HidProx && id.Length >= 13)
        {
            var oem = BinaryPrimitives.ReadUInt16BigEndian(id.AsSpan(11));
            var oemLabel = id[0] == 0x1C ? "Frame bits (--oem)" : "OEM";
            Print($"Format: {id[0]}; FC: {BinaryPrimitives.ReadUInt32BigEndian(id.AsSpan(1))}; CN: {((ulong)id[5] << 32) | BinaryPrimitives.ReadUInt32BigEndian(id.AsSpan(6))}; IL: {id[10]}; {oemLabel}: {oem}");
        }
        if (type == TagSpecificType.IoProx && id.Length >= 12)
            Print($"Version: {id[0]}; FC: {id[1]}; CN: {BinaryPrimitives.ReadUInt16BigEndian(id.AsSpan(2))}; Raw: {Convert.ToHexString(id.AsSpan(4, 8))}");
        if (type == TagSpecificType.Pac) Print("CN: " + Encoding.ASCII.GetString(id));
        if (type == TagSpecificType.FarpointePyramid) Print(PyramidFrame.Decode(id));
        if (type == TagSpecificType.Paradox && ParadoxFrame.TryDecode(id, out var facility, out var card))
            Print($"FC: {facility}; CN: {card}");
    }

    internal static byte[] DecodePac(byte[] raw)
    {
        if (raw.Length != 16 || raw[0] != 255) throw new ArgumentException("Invalid PAC sync marker.");
        int Bit(int pos) => (raw[pos >> 3] >> (7 - (pos & 7))) & 1;
        var decoded = new byte[12];
        for (var frame = 0; frame < 12; frame++)
        {
            var start = 8 + frame * 10; var ones = Bit(start + 8);
            if (Bit(start) != 0 || Bit(start + 9) != 1) throw new ArgumentException("Invalid PAC UART framing.");
            for (var i = 0; i < 7; i++) { var bit = Bit(start + 1 + i); decoded[frame] |= (byte)(bit << i); ones += bit; }
            if ((ones & 1) == 0) throw new ArgumentException("Invalid PAC parity.");
        }
        if (decoded[0] != 2 || decoded[1] != '2' || decoded[2] != '0' || decoded[3..11].Aggregate(0, (a, b) => a ^ b) != decoded[11])
            throw new ArgumentException("Invalid PAC header/checksum.");
        return decoded[3..11];
    }

    private async Task PlotLfAsync(CliArguments a, CancellationToken ct)
    {
        var capture = Capture(); var start = Range(a.Int("start"), 0, capture.Length - 1, "start");
        var samples = capture.Skip(start).Take(Range(a.Int("len"), 1, int.MaxValue, "len")).ToArray();
        if (!a.Flag("ascii")) { await Host.ShowWaveformAsync(samples, start, ct); return; }
        const int columns = 64;
        var buckets = samples.Chunk(Math.Max(1, (samples.Length + columns - 1) / columns)).Select(c => c.Average(b => (double)b)).ToArray();
        for (var level = 224; level >= 0; level -= 32)
            Print($"{level:X2} |" + new string(buckets.Select(v => v >= level ? '#' : ' ').ToArray()));
        Print($"Samples {start}-{start + samples.Length}, 8 us/sample");
    }
}
