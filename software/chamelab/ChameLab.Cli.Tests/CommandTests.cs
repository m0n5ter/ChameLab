using ChameLab.Protocol;
using ChameLab.Models;
using System.Buffers.Binary;
using Xunit;

namespace ChameLab.Cli.Tests;

public class CommandTests
{
    private static CliArguments Parse(string line)
    {
        var (command, args) = CommandCatalog.Find(CommandLine.Split(line));
        return CliArguments.Parse(command!, args);
    }

    [Fact]
    public async Task EveryLegacyCommandHasHandlerAndOfflineHelp()
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        await using var cli = new CliSession(output, error);
        Assert.Equal(165, CommandCatalog.Commands.Count);
        Assert.Equal(CommandCatalog.Commands.Select(c => c.Name).Order(), cli.ImplementedCommands.Order());
        foreach (var command in CommandCatalog.Commands)
        {
            output.GetStringBuilder().Clear();
            Assert.Equal(0, await cli.ExecuteAsync(command.Name + " --help"));
            Assert.Contains(command.Name, output.ToString());
        }
        Assert.Equal("", error.ToString());
    }

    [Theory]
    [InlineData("hw slot change")]
    [InlineData("hw slot change --slot 9")]
    [InlineData("hw slot delete -s 2")]
    [InlineData("hw slot delete -s 2 --hf --lf")]
    [InlineData("hw mode --reader --emulator")]
    [InlineData("hf 14a raw --unknown")]
    [InlineData("hf mf rdbl --blk 2 -k FFFFFFFFFFFF -a -b")]
    [InlineData("hf mf autopwn --method invalid")]
    [InlineData("hf mf autopwn --sector-order invalid")]
    [InlineData("hf mf autopwn --start-sector text")]
    [InlineData("hf mf autopwn --method")]
    public void InvalidArgumentsFailBeforeExecution(string line) => Assert.Throws<ArgumentException>(() => Parse(line));

    [Fact]
    public async Task AutopwnSearchOptionsHaveDefaultsHelpAndCompletion()
    {
        var defaults = Parse("hf mf autopwn");
        Assert.Equal("all-sectors", defaults.Text("method"));
        Assert.Equal("sequential", defaults.Text("sector_order"));
        Assert.Equal(0, defaults.Int("start_sector"));
        var selected = Parse("hf mf autopwn --method=one-sector --start-sector 5 --sector-order random");
        Assert.Equal("one-sector", selected.Text("method"));
        Assert.Equal(5, selected.Int("start_sector"));
        Assert.Equal("random", selected.Text("sector_order"));
        using var output = new StringWriter();
        await using var cli = new CliSession(output, TextWriter.Null);
        Assert.Equal(0, await cli.ExecuteAsync("hf mf autopwn --help"));
        foreach (var option in new[] { "--method", "--start-sector", "--sector-order" })
        {
            Assert.Contains(option, output.ToString());
            Assert.Contains("hf mf autopwn " + option, LineEditor.Complete("hf mf autopwn --"));
        }
    }

    [Fact]
    public void ParserKeepsConstDefaultsAndCombinedFlags()
    {
        var raw = Parse("hf 14a raw -sc -d 26 --timeout=100");
        Assert.True(raw.Flag("select_tag")); Assert.True(raw.Flag("crc"));
        Assert.Equal(new byte[] { 0x26 }, raw.Hex("data")); Assert.Equal(100, raw.Int("timeout"));
        Assert.Equal(0, Parse("hw slot prng --type 0").Int("type"));
    }

    [Fact]
    public void TokenizerPreservesWindowsPathsAndEmptyArguments()
    {
        Assert.Equal(new[] { "hf", "mf", "eload", "-f", @"C:\My Cards\card.bin", "" },
            CommandLine.Split("hf mf eload -f \"C:\\My Cards\\card.bin\" ''"));
        Assert.Throws<ArgumentException>(() => CommandLine.Split("rem 'unfinished"));
        Assert.Contains("hf mf hardnested", LineEditor.Complete("hf mf hard"));
        Assert.Contains("hf 14a raw --timeout", LineEditor.Complete("hf 14a raw --time"));
    }

    [Fact]
    public async Task RawCommandEncodesBitsFlagsAndRestoresMode()
    {
        using var error = new StringWriter(); using var output = new StringWriter();
        await using var cli = new CliSession(output, error);
        var device = new ScriptedTransport(r => ScriptedTransport.Reply(r,
            r.Command == Command.GetDeviceMode ? [0] : r.RawCommand == 2010 ? [4, 0] : []));
        await cli.AttachAsync(device);
        Assert.Equal(0, await cli.ExecuteAsync("hf 14a raw -sc -d 26 -b 7 --timeout 100"));
        var raw = Assert.Single(device.Requests, r => r.RawCommand == 2010);
        Assert.Equal(Convert.FromHexString("700064000726"), raw.Data);
        Assert.Equal(new byte[] { 0 }, device.Requests.Last().Data);
        Assert.Equal((ushort)1001, device.Requests.Last().RawCommand);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HfSniffRequestsTimingAndAcceptsLegacyFirmware(bool strictLegacy)
    {
        using var output = new StringWriter();
        await using var cli = new CliSession(output, TextWriter.Null);
        var device = new ScriptedTransport(r => ScriptedTransport.Reply(r,
            r.Command == Command.Hf14aSniff ? [0, 7, 0x26] : [],
            strictLegacy && r.Command == Command.Hf14aSniff && r.Data.Length == 3 ? Status.ParErr : Status.Success));
        await cli.AttachAsync(device);
        Assert.Equal(0, await cli.ExecuteAsync("hf 14a sniff --timeout 3000"));
        var requests = device.Requests.Where(r => r.Command == Command.Hf14aSniff).ToArray();
        Assert.Equal(strictLegacy ? 2 : 1, requests.Length);
        Assert.Equal(new byte[] { 0x0B, 0xB8, 1 }, requests[0].Data);
        if (strictLegacy) Assert.Equal(new byte[] { 0x0B, 0xB8 }, requests[1].Data);
        Assert.Contains("REQA", output.ToString());
        Assert.DoesNotContain("Δ", output.ToString());
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 130)]
    public async Task ReaderModeRestoredAfterFailureOrCancellation(bool cancel, int exitCode)
    {
        using var cts = new CancellationTokenSource();
        await using var cli = new CliSession(TextWriter.Null, TextWriter.Null);
        var device = new ScriptedTransport(r =>
        {
            if (r.RawCommand == 2010 && cancel)
            {
                cts.Cancel();
                return null;
            }
            return ScriptedTransport.Reply(r, r.Command == Command.GetDeviceMode ? [0] : [],
                r.RawCommand == 2010 ? Status.HfTagNo : Status.Success);
        });
        await cli.AttachAsync(device);
        Assert.Equal(exitCode, await cli.ExecuteAsync("hf 14a raw -d 26", cts.Token));
        Assert.Equal((ushort)1001, device.Requests.Last().RawCommand);
        Assert.Equal(new byte[] { 0 }, device.Requests.Last().Data);
    }

    [Fact]
    public async Task ChangingSlotPersistsWhereasScopedEmulatorOperationRestoresIt()
    {
        await using var cli = new CliSession(TextWriter.Null, TextWriter.Null);
        var device = new ScriptedTransport(r => ScriptedTransport.Reply(r,
            r.Command == Command.GetActiveSlot ? [2] : [], r.RawCommand == 4026 ? Status.InvalidSlotType : Status.Success));
        await cli.AttachAsync(device);
        Assert.Equal(0, await cli.ExecuteAsync("hw slot change --slot 8"));
        Assert.Single(device.Requests);
        Assert.Equal(new byte[] { 7 }, device.Requests.Single().Data);
        Assert.False(CommandCatalog.Commands.Single(c => c.Name == "hw slot change").ScopedSlot);
        device.Requests.Clear();
        // A read operation on another emulator must restore the previous active slot.
        var scoped = new ScriptedTransport(r => ScriptedTransport.Reply(r,
            r.Command == Command.GetActiveSlot ? [2] : r.RawCommand == 4034 ? [0, 0, 0, 0] : []));
        await cli.AttachAsync(scoped);
        Assert.Equal(0, await cli.ExecuteAsync("hf mfu edetect -s 7 --count 0"));
        var changes = scoped.Requests.Where(r => r.Command == Command.SetActiveSlot).ToArray();
        Assert.Equal(2, changes.Length);
        Assert.Equal(new byte[] { 6 }, changes[0].Data);
        Assert.Equal(new byte[] { 2 }, changes[1].Data);
    }

    [Fact]
    public async Task UltralightWriteExpectsShortAckWithoutReceiveCrcCheck()
    {
        await using var cli = new CliSession(TextWriter.Null, TextWriter.Null);
        var device = new ScriptedTransport(r => ScriptedTransport.Reply(r,
            r.Command == Command.GetDeviceMode ? [1] : r.RawCommand == 2010 ? [0x0A] : []));
        await cli.AttachAsync(device);
        Assert.Equal(0, await cli.ExecuteAsync("hf mfu wrpg -p 4 -d 01020304"));
        var raw = Assert.Single(device.Requests, r => r.RawCommand == 2010);
        Assert.Equal(Convert.FromHexString("7003E80030A20401020304"), raw.Data);
    }

    [Fact]
    public async Task DisconnectedCommandsAndUnknownCommandsReturnFailures()
    {
        await using var cli = new CliSession(TextWriter.Null, TextWriter.Null);
        Assert.Equal(1, await cli.ExecuteAsync("hw version"));
        Assert.Equal(2, await cli.ExecuteAsync("does not exist"));
        Assert.Equal(0, await cli.ExecuteAsync("rem test"));
        Assert.Equal(0, await cli.ExecuteAsync("quit"));
        Assert.True(cli.ExitRequested);
    }

    [Fact]
    public async Task FailedAuthTraceStillDecryptsReaderResponseAndKeepsNineByteSelect()
    {
        // NT/NR/AR from the original C fixture crypto_vectors.json, key 000000000000.
        var trace = new List<byte>();
        void Frame(bool card, byte[] data)
        {
            var header = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(header, (ushort)(data.Length * 8 | (card ? 0x8000 : 0)));
            trace.AddRange(header); trace.AddRange(data);
        }
        byte[] Crc(byte[] bytes) { var crc = HfSniff.CrcA(bytes); return [.. bytes, (byte)crc, (byte)(crc >> 8)]; }
        byte[] Word(uint value) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, value); return b; }
        Frame(false, Crc([0x93, 0x70, 0x12, 0x34, 0x56, 0x78, 0x08]));
        Frame(false, Crc([0x60, 0]));
        Frame(true, Word(2271560481));
        Frame(false, [.. Word(3870924339), .. Word(927515771)]);
        using var output = new StringWriter();
        await using var cli = new CliSession(output, TextWriter.Null);
        var device = new ScriptedTransport(r => ScriptedTransport.Reply(r,
            r.Command == Command.GetDeviceMode ? [1] : r.RawCommand == 2017 ? trace.ToArray() : [],
            r.RawCommand == 2017 ? Status.MfErrAuth : Status.Success));
        await cli.AttachAsync(device);
        Assert.Equal(1, await cli.ExecuteAsync("hf 14a auth-trace --blk 0 -k 000000000000"));
        Assert.Contains("UID=12345678", output.ToString());
        Assert.Contains("; MATCH", output.ToString());
        Assert.DoesNotContain("MISMATCH", output.ToString());
        Assert.Contains("AT not received", output.ToString());
    }

    [Theory]
    [InlineData("H10301", 256, 1)]
    [InlineData("H10301", 1, 65536)]
    [InlineData("H10302", 1, 1)]
    [InlineData("H10302", 0, -1)]
    public void HidRejectsValuesThatWouldBeSilentlyTruncated(string format, long fc, long cn)
        => Assert.Throws<ArgumentException>(() => HidLimits.Validate(format, fc, cn, 0, 0));

    [Fact]
    public async Task ElectraUsesItsOwnWriteCommandAndThirteenByteId()
    {
        await using var cli = new CliSession(TextWriter.Null, TextWriter.Null);
        var device = new ScriptedTransport(r => ScriptedTransport.Reply(r, r.Command == Command.GetDeviceMode ? [1] : []));
        await cli.AttachAsync(device);
        Assert.Equal(0, await cli.ExecuteAsync("lf em 410x write --id DEADBEEF880102030405060708"));
        Assert.Equal(Convert.FromHexString("DEADBEEF880102030405060708"), Assert.Single(device.Requests, r => r.RawCommand == 3006).Data[..13]);
    }

    [Fact]
    public async Task IdteckReadUsesNativeScanAndRestoresEmulatorMode()
    {
        byte[] id = Convert.FromHexString("4944544B351FBE4B");
        var mode = DeviceMode.Tag;
        using var output = new StringWriter();
        await using var cli = new CliSession(output, TextWriter.Null);
        var device = new ScriptedTransport(request =>
        {
            if (request.Command == Command.ChangeDeviceMode) mode = (DeviceMode)request.Data[0];
            return ScriptedTransport.Reply(request,
                request.Command == Command.GetDeviceMode ? [(byte)mode] :
                request.Command == Command.IdteckScan ? id : [],
                request.Command == Command.IdteckScan ? Status.LfTagOk : Status.Success);
        });
        await cli.AttachAsync(device);
        Assert.Equal(0, await cli.ExecuteAsync("lf idteck read"));
        Assert.Contains(Convert.ToHexString(id), output.ToString());
        Assert.Empty(Assert.Single(device.Requests, r => r.Command == Command.IdteckScan).Data);
        Assert.Equal(DeviceMode.Tag, mode);
    }

    [Fact]
    public async Task IndalaReadUsesNativeScanAndRestoresEmulatorMode()
    {
        byte[] id = Convert.FromHexString("A000000087AE90E1");
        var mode = DeviceMode.Tag;
        using var output = new StringWriter();
        await using var cli = new CliSession(output, TextWriter.Null);
        var device = new ScriptedTransport(request =>
        {
            if (request.Command == Command.ChangeDeviceMode) mode = (DeviceMode)request.Data[0];
            return ScriptedTransport.Reply(request,
                request.Command == Command.GetDeviceMode ? [(byte)mode] :
                request.Command == Command.Indala ? id : [],
                request.Command == Command.Indala ? Status.LfTagOk : Status.Success);
        });
        await cli.AttachAsync(device);
        Assert.Equal(0, await cli.ExecuteAsync("lf indala read"));
        Assert.Contains(Convert.ToHexString(id), output.ToString());
        Assert.Equal(new byte[] { 0 }, Assert.Single(device.Requests, r => r.Command == Command.Indala).Data);
        Assert.Equal(DeviceMode.Tag, mode);
    }

    [Fact]
    public async Task Em4305CommandsPreserveNewMainFeaturesAndVerifyWrites()
    {
        await using var cli = new CliSession(TextWriter.Null, TextWriter.Null);
        var device = new ScriptedTransport(r => ScriptedTransport.Reply(r,
            r.Command == Command.GetDeviceMode ? [1] : r.RawCommand == 3030 ? [1] : r.RawCommand == 3036 ? Convert.FromHexString("12345678") : [],
            r.Command == Command.Em410xScan ? Status.LfTagNoFound :
            r.RawCommand is 3030 or (ushort)Command.Em410xWriteToEm4x05 or 3035 or 3036 ? Status.LfTagOk : Status.Success));
        await cli.AttachAsync(device);
        Assert.Equal(0, await cli.ExecuteAsync("lf em 410x write --id 0102030405 --em4305 --pwd AABBCCDD"));
        Assert.Equal(Convert.FromHexString("05010203040510AABBCCDD00000000"), Assert.Single(device.Requests, r => r.Command == Command.Em410xWriteToEm4x05).Data);
        Assert.Equal(0, await cli.ExecuteAsync("lf em 4x05 wrbl -b 5 -d 12345678 --pwd AABBCCDD"));
        Assert.Equal(Convert.FromHexString("0512345678AABBCCDD"), Assert.Single(device.Requests, r => r.RawCommand == 3035).Data);
        Assert.Equal(Convert.FromHexString("05AABBCCDD"), Assert.Single(device.Requests, r => r.RawCommand == 3036 && r.Data[0] == 5).Data);
        var count = device.Requests.Count;
        Assert.Equal(2, await cli.ExecuteAsync("lf em 4x05 wrbl -b 1 -d 12345678"));
        Assert.DoesNotContain(device.Requests.Skip(count), r => r.RawCommand == 3035);
    }

    [Fact]
    public async Task LfSniffFetchesChunksWhenSupportedAndFallsBackOnLegacyFirmware()
    {
        var full = Enumerable.Range(0, 9500).Select(i => (byte)(i & 0xFF)).ToArray();
        var caps = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(caps, (ushort)Command.LfSniffChunk);

        using var output = new StringWriter();
        await using var cli = new CliSession(output, TextWriter.Null);
        var chunked = new ScriptedTransport(r =>
        {
            if (r.Command == Command.GetDeviceCapabilities) return ScriptedTransport.Reply(r, caps);
            if (r.Command == Command.LfSniff)
            {
                Assert.Equal(4, r.Data.Length);
                var len = new byte[8];
                BinaryPrimitives.WriteUInt32BigEndian(len, 123);
                BinaryPrimitives.WriteUInt32BigEndian(len.AsSpan(4), (uint)full.Length);
                return ScriptedTransport.Reply(r, len, Status.LfTagOk);
            }
            if (r.Command == Command.LfSniffChunk)
            {
                Assert.Equal(10, r.Data.Length);
                Assert.Equal(123u, BinaryPrimitives.ReadUInt32BigEndian(r.Data));
                var off = (int)BinaryPrimitives.ReadUInt32BigEndian(r.Data.AsSpan(4, 4));
                var reqLen = (int)BinaryPrimitives.ReadUInt16BigEndian(r.Data.AsSpan(8, 2));
                return ScriptedTransport.Reply(r, full.AsSpan(off, Math.Min(reqLen, full.Length - off)).ToArray());
            }
            return ScriptedTransport.Reply(r);
        });
        await cli.AttachAsync(chunked);
        Assert.Equal(0, await cli.ExecuteAsync("lf sniff --timeout 1500"));
        Assert.Contains("\"SampleCount\": 9500", output.ToString());
        Assert.Equal(3, chunked.Requests.Count(r => r.Command == Command.LfSniffChunk));

        output.GetStringBuilder().Clear();
        var legacy = new ScriptedTransport(r =>
            r.Command == Command.LfSniff ? ScriptedTransport.Reply(r, full[..4000], Status.LfTagOk) : ScriptedTransport.Reply(r));
        await cli.AttachAsync(legacy);
        Assert.Equal(0, await cli.ExecuteAsync("lf sniff --timeout 1500"));
        Assert.Contains("\"SampleCount\": 4000", output.ToString());
        Assert.Equal(2, Assert.Single(legacy.Requests, r => r.Command == Command.LfSniff).Data.Length);
    }
    [Theory]
    [InlineData(40000, 4000)]
    [InlineData(9500, 3999)]
    [InlineData(9500, 0)]
    [InlineData(9500, 4001)]
    public async Task LfSniffRejectsInvalidLengthAndIncompleteChunks(uint total, int chunkLength)
    {
        using var output = new StringWriter();
        await using var cli = new CliSession(output, output);
        await cli.AttachAsync(new ScriptedTransport(r =>
        {
            if (r.Command == Command.GetDeviceCapabilities)
            {
                var caps = new byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(caps, (ushort)Command.LfSniffChunk);
                return ScriptedTransport.Reply(r, caps);
            }
            if (r.Command == Command.LfSniff)
            {
                var descriptor = new byte[8];
                BinaryPrimitives.WriteUInt32BigEndian(descriptor, 123);
                BinaryPrimitives.WriteUInt32BigEndian(descriptor.AsSpan(4), total);
                return ScriptedTransport.Reply(r, descriptor, Status.LfTagOk);
            }
            return ScriptedTransport.Reply(r, new byte[chunkLength]);
        }));
        Assert.Equal(1, await cli.ExecuteAsync("lf sniff"));
        Assert.DoesNotContain("SampleCount", output.ToString());
    }

    [Fact]
    public async Task HfSniffDecryptsPostAuthFramesAfterKeyRecovery()
    {
        const uint uid = 0x12345678;
        const ulong key = 0xFFFFFFFFFFFFUL;
        const uint nt = 0x01200145;
        const uint nr = 0x11223344;
        var trace = new List<byte>();
        void Frame(bool card, byte[] data)
        {
            // Real hf 14a sniff frames carry 9 bits per byte (8 data + odd parity, LSB first).
            var bits = new List<int>(data.Length * 9);
            foreach (var b in data)
            {
                for (var bit = 0; bit < 8; bit++) bits.Add((b >> bit) & 1);
                bits.Add(Crypto.Crypto1.OddParity8(b));
            }
            var packed = new byte[(bits.Count + 7) / 8];
            for (var i = 0; i < bits.Count; i++) packed[i / 8] |= (byte)(bits[i] << (i % 8));
            var header = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(header, (ushort)(bits.Count | (card ? 0x8000 : 0)));
            trace.AddRange(header);
            trace.AddRange(packed);
        }
        byte[] Crc(byte[] bytes) { var crc = HfSniff.CrcA(bytes); return [.. bytes, (byte)crc, (byte)(crc >> 8)]; }
        byte[] Word(uint value) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, value); return b; }

        var state = new Crypto.Crypto1State(key);
        Crypto.Crypto1.Crypto1Word(ref state, uid ^ nt);
        var nrEnc = nr ^ Crypto.Crypto1.Crypto1Word(ref state, nr);
        var arEnc = Crypto.Crypto1.PrngSuccessor(nt, 64) ^ Crypto.Crypto1.Crypto1Word(ref state);
        var atEnc = Crypto.Crypto1.PrngSuccessor(nt, 96) ^ Crypto.Crypto1.Crypto1Word(ref state);
        var readCmd = Crc([0x30, 1]);
        for (var i = 0; i < readCmd.Length; i++) readCmd[i] ^= Crypto.Crypto1.Crypto1Byte(ref state);
        var block1 = Convert.FromHexString("12222222222000000000000000000000");
        var readResp = Crc(block1);
        for (var i = 0; i < readResp.Length; i++) readResp[i] ^= Crypto.Crypto1.Crypto1Byte(ref state);

        Frame(false, Crc([0x93, 0x70, 0x12, 0x34, 0x56, 0x78, 0x08]));
        Frame(false, Crc([0x60, 0x01]));
        Frame(true, Word(nt));
        Frame(false, [.. Word(nrEnc), .. Word(arEnc)]);
        Frame(true, Word(atEnc));
        Frame(false, readCmd);
        Frame(true, readResp);

        using var output = new StringWriter();
        await using var cli = new CliSession(output, TextWriter.Null);
        await cli.AttachAsync(new ScriptedTransport(r => ScriptedTransport.Reply(r,
            r.Command == Command.Hf14aSniff ? trace.ToArray() : [])));
        Assert.Equal(0, await cli.ExecuteAsync("hf 14a sniff --timeout 1000"));
        var text = output.ToString();
        Assert.Contains("READ block 1", text);
        Assert.Contains("12222222222000000000000000000000", text);
        Assert.Contains("FFFFFFFFFFFF (mfkey64)", text);
    }

    [Fact]
    public async Task SlotLfFreqCommandParsesKHzAndHzAndRestoresSlot()
    {
        using var output = new StringWriter();
        await using var cli = new CliSession(output, TextWriter.Null);
        var freqs = new[] { 125_000, 134_200 };
        var device = new ScriptedTransport(r =>
        {
            if (r.Command == Command.GetActiveSlot) return ScriptedTransport.Reply(r, [0]);
            if (r.Command == Command.LfGetFrequency)
                return ScriptedTransport.Reply(r, LfCardCycle.EncodeFrequencies(freqs).AsSpan(1).ToArray());
            if (r.Command == Command.LfSetFrequency)
            {
                freqs = LfCardCycle.DecodeFrequencies(r.Data.AsSpan(1));
                return ScriptedTransport.Reply(r);
            }
            return ScriptedTransport.Reply(r);
        });
        await cli.AttachAsync(device);
        Assert.Equal(0, await cli.ExecuteAsync("hw slot lffreq -s 2 --freq 134.83"));
        Assert.Equal([134_830, 134_200], freqs);
        Assert.Contains("134.83 kHz", output.ToString());

        Assert.Equal(0, await cli.ExecuteAsync("hw slot lffreq -s 2 -i 1 --default"));
        Assert.Equal([134_830, 125_000], freqs);
    }

    [Fact]
    public async Task SlotCyclePosCommandReadsCurrentIndexAndCount()
    {
        using var output = new StringWriter();
        await using var cli = new CliSession(output, TextWriter.Null);
        var device = new ScriptedTransport(r =>
        {
            if (r.Command == Command.GetActiveSlot) return ScriptedTransport.Reply(r, [0]);
            if (r.Command == Command.LfGetCyclePos) return ScriptedTransport.Reply(r, [2, 4, 1]);
            return ScriptedTransport.Reply(r);
        });
        await cli.AttachAsync(device);
        Assert.Equal(0, await cli.ExecuteAsync("hw slot cyclepos -s 1"));
        Assert.Contains("Card 2 / 4 (emulating)", output.ToString());
    }

    [Fact]
    public async Task SlotScopedCommandsAvoidSwitchingActiveSlotWhenSupported()
    {
        using var output = new StringWriter();
        await using var cli = new CliSession(output, TextWriter.Null);
        Command[] slotCaps =
        [
            Command.Hf14aGetSlotAntiColl, Command.Hf14aSetSlotAntiColl,
            Command.Mf1ReadSlotEmuBlockData, Command.Mf1WriteSlotEmuBlockData,
            Command.Mf1GetSlotEmulatorConfig, Command.Mf1SetSlotEmulatorConfig,
            Command.Mf0NtagReadSlotEmuPageData, Command.Mf0NtagWriteSlotEmuPageData,
            Command.Mf0NtagGetSlotEmulatorConfig, Command.Mf0NtagSetSlotEmulatorConfig,
            Command.SeosReadSlotEmuData, Command.SeosWriteSlotEmuData, Command.SeosWriteSlotEmuKeys,
            Command.Hf14a4SlotStaticResp,
            Command.LfGetSlotEmuId, Command.LfSetSlotEmuId,
            Command.LfSetSlotCycle, Command.LfSetSlotCycleMode, Command.LfSetSlotFreq,
            Command.LfGetAllFrequencies,
        ];
        var capBytes = new byte[slotCaps.Length * 2];
        for (var i = 0; i < slotCaps.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(capBytes.AsSpan(i * 2), (ushort)slotCaps[i]);

        var freqs = new[] { 125_000 };
        var mf1Cfg = new byte[] { 0, 0, 0, 0, 0, 0, 1, 0x01, 0x02, 0x03, 0x04 };
        var mf0Cfg = new byte[59];
        mf0Cfg[3] = 45;
        byte[] antiColl = [4, 0x11, 0x22, 0x33, 0x44, 0x04, 0x00, 0x08, 0];
        byte[] lfId = [0x00, 0x64, 0x01, 0x02, 0x03, 0x04, 0x05];

        var device = new ScriptedTransport(r =>
        {
            if (r.Command == Command.LfSetSlotFreq)
            {
                freqs = LfCardCycle.DecodeFrequencies(r.Data.AsSpan(2));
                return ScriptedTransport.Reply(r);
            }
            return r.Command switch
            {
                Command.GetDeviceCapabilities => ScriptedTransport.Reply(r, capBytes),
                Command.Mf1GetSlotEmulatorConfig => ScriptedTransport.Reply(r, mf1Cfg),
                Command.Mf1SetSlotEmulatorConfig => ScriptedTransport.Reply(r),
                Command.Mf0NtagGetSlotEmulatorConfig => ScriptedTransport.Reply(r, mf0Cfg),
                Command.Hf14aGetSlotAntiColl => ScriptedTransport.Reply(r, antiColl),
                Command.LfGetSlotEmuId => ScriptedTransport.Reply(r, lfId),
                Command.LfGetAllFrequencies => ScriptedTransport.Reply(r, Enumerable.Range(0, 8).SelectMany(i =>
                {
                    var entry = new byte[LfCardCycle.AllFrequenciesEntrySize];
                    if (i == 3) LfCardCycle.EncodeFrequencies(freqs).CopyTo(entry, 0);
                    return entry;
                }).ToArray()),
                _ => ScriptedTransport.Reply(r),
            };
        });
        await cli.AttachAsync(device);

        Assert.Equal(0, await cli.ExecuteAsync("hw slot prng -s 5 -t 0 --nonce 11223344"));
        Assert.Equal(0, await cli.ExecuteAsync("hw slot lffreq -s 4 --freq 134.2"));
        Assert.Equal(0, await cli.ExecuteAsync("lf em 410x econfig -s 6 --id 0102030405"));
        Assert.Equal(0, await cli.ExecuteAsync("hf mf econfig -s 3 --enable-gen1a --uid DEADBEEF"));
        Assert.Equal(0, await cli.ExecuteAsync("hf mfu econfig -s 2 --enable-uid-magic"));
        Assert.Equal(0, await cli.ExecuteAsync("emv load -s 7 --clear"));

        Assert.DoesNotContain(device.Requests, r => r.Command == Command.SetActiveSlot);
        Assert.Contains(device.Requests, r => r.Command == Command.Mf1SetSlotEmulatorConfig && r.Data[0] == 4);
        Assert.Contains(device.Requests, r => r.Command == Command.LfSetSlotFreq && r.Data[0] == 3);
        Assert.Contains(device.Requests, r => r.Command == Command.LfSetSlotEmuId && r.Data[0] == 5);
        Assert.Contains(device.Requests, r => r.Command == Command.Hf14aSetSlotAntiColl && r.Data[0] == 2);
        Assert.Contains(device.Requests, r => r.Command == Command.Mf0NtagSetSlotEmulatorConfig && r.Data[0] == 1);
        Assert.Contains(device.Requests, r => r.Command == Command.Hf14a4SlotStaticResp && r.Data[0] == 6);
        Assert.Equal([134_200], freqs);
    }

    [Fact]
    public async Task LfPcf7931ReadAndWriteFormatSummaryAndEnforceOptions()
    {
        var mem = new byte[Pcf7931Dump.MemorySize];
        mem[7] = 0x00;
        mem[8] = 0x02; // block 1 protected
        for (var i = 0; i < 8; i++) mem[16 + i] = (byte)(0xB0 + i);
        mem[16 + 14] = 0x80; // RB1=1, RFB=0
        mem[16 + 15] = 0x02; // RLB=2
        for (var i = 0; i < 16; i++) mem[32 + i] = 0x11;

        var readPayload = new byte[1 + Pcf7931Dump.MemorySize + 2 + Pcf7931Dump.BlockCount];
        readPayload[0] = 0x07;
        mem.CopyTo(readPayload, 1);
        readPayload[1 + 128] = 4;
        readPayload[2 + 128] = 1;
        readPayload[3 + 128 + 2] = 2;

        using var output = new StringWriter();
        using var error = new StringWriter();
        await using var cli = new CliSession(output, error);
        var device = new ScriptedTransport(r =>
        {
            if (r.Command == Command.GetDeviceMode) return ScriptedTransport.Reply(r, [0]);
            if (r.Command == Command.Pcf7931Read) return ScriptedTransport.Reply(r, (byte[])readPayload.Clone(), Status.LfTagOk);
            if (r.Command == Command.Pcf7931Write)
            {
                var blk = r.Data[0];
                var addr = r.Data[1];
                mem[blk * 16 + addr] = r.Data[2];
                mem.CopyTo(readPayload, 1);
                var reply = new byte[30];
                reply[0] = 1;
                reply[1] = 1;
                Array.Copy(mem, blk * 16, reply, 2, 16);
                return ScriptedTransport.Reply(r, reply, Status.LfTagOk);
            }
            return ScriptedTransport.Reply(r);
        });
        await cli.AttachAsync(device);

        Assert.Equal(0, await cli.ExecuteAsync("lf pcf7931 read"));
        Assert.Contains("Blocks per cycle: 4, numbering from block 1 (RFB/RLB/RB1)", output.ToString());
        Assert.Contains("write-protected blocks: 1", output.ToString());
        Assert.Equal((ushort)1001, device.Requests.Last().RawCommand);
        Assert.Equal(new byte[] { 0 }, device.Requests.Last().Data);

        output.GetStringBuilder().Clear();
        // Writing block 0 without --force fails with argument error (exit code 2).
        Assert.Equal(2, await cli.ExecuteAsync("lf pcf7931 write -b 0 --byte 9 -d AA"));
        // Writing protected block 1 fails.
        Assert.Equal(1, await cli.ExecuteAsync("lf pcf7931 write -b 1 --byte 0 -d AA"));
        // Writing block 2 byte 3 (others match 0x11 -> 15 skipped, 1 written).
        var blockHex = "111111AA" + new string('1', 24);
        Assert.Equal(0, await cli.ExecuteAsync($"lf pcf7931 write -b 2 --block-data {blockHex}"));
        Assert.Contains("already set, skipped", output.ToString());
        Assert.Contains("blk 2 byte  3 <= aa : OK", output.ToString());
        Assert.Single(device.Requests, r => r.Command == Command.Pcf7931Write);
    }

    [Fact]
    public async Task ButtonWakeLockCommandGetsAndSetsFlag()
    {
        var enabled = false;
        using var output = new StringWriter();
        using var error = new StringWriter();
        await using var cli = new CliSession(output, error);
        var device = new ScriptedTransport(r =>
        {
            if (r.Command == Command.SetButtonWakeLock)
            {
                enabled = r.Data.Length == 1 && r.Data[0] != 0;
                return ScriptedTransport.Reply(r);
            }
            if (r.Command == Command.GetButtonWakeLock)
                return ScriptedTransport.Reply(r, [(byte)(enabled ? 1 : 0)]);
            return ScriptedTransport.Reply(r);
        });
        await cli.AttachAsync(device);

        Assert.Equal(0, await cli.ExecuteAsync("hw settings btnlock"));
        Assert.Equal("False", output.ToString().Trim());
        output.GetStringBuilder().Clear();

        Assert.Equal(0, await cli.ExecuteAsync("hw settings btnlock --enable"));
        Assert.Equal("True", output.ToString().Trim());
        output.GetStringBuilder().Clear();

        Assert.Equal(0, await cli.ExecuteAsync("hw settings btnlock --disable"));
        Assert.Equal("False", output.ToString().Trim());
        Assert.Equal(2, await cli.ExecuteAsync("hw settings btnlock --enable --disable"));
    }

    [Fact]
    public async Task HardwareSettingsLedBrightnessGetsAndSetsPercent()
    {
        byte brightness = 100;
        using var output = new StringWriter();
        using var error = new StringWriter();
        await using var cli = new CliSession(output, error);
        var device = new ScriptedTransport(r =>
        {
            if (r.Command == Command.SetLedBrightness)
            {
                brightness = r.Data[0];
                return ScriptedTransport.Reply(r);
            }
            if (r.Command == Command.GetLedBrightness)
                return ScriptedTransport.Reply(r, [brightness]);
            return ScriptedTransport.Reply(r);
        });
        await cli.AttachAsync(device);

        Assert.Equal(0, await cli.ExecuteAsync("hw settings brightness"));
        Assert.Equal("100%", output.ToString().Trim());
        output.GetStringBuilder().Clear();

        Assert.Equal(0, await cli.ExecuteAsync("hw settings brightness -b 35"));
        Assert.Equal("35%", output.ToString().Trim());
        output.GetStringBuilder().Clear();

        Assert.Equal(0, await cli.ExecuteAsync("hw settings brightness --brightness 0"));
        Assert.Equal("0%", output.ToString().Trim());
        Assert.Equal(2, await cli.ExecuteAsync("hw settings brightness -b 101"));
    }

    [Fact]
    public async Task MifareWriteBlock0AndCloneValidateBlock0AndSupportForce()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "chamelab-block0-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dumpPath = Path.Combine(tempDir, "card7b.bin");
            var dicPath = Path.Combine(tempDir, "keys.dic");
            var dump = new byte[320];
            Convert.FromHexString("04A1B2C3D4E5F60844000000000000AA").CopyTo(dump, 0);
            for (var s = 0; s < 5; s++)
                MifareClassic.BlankBlock(MifareClassic.SectorTrailerBlock(s)).CopyTo(dump, MifareClassic.SectorTrailerBlock(s) * 16);
            await File.WriteAllBytesAsync(dumpPath, dump);
            await File.WriteAllTextAsync(dicPath, "FFFFFFFFFFFF\n");

            var keyBytes = Convert.FromHexString("FFFFFFFFFFFF");
            var targetSak = (byte)0x08;
            byte[] targetAtqa = [0x04, 0x00];

            using var output = new StringWriter();
            using var error = new StringWriter();
            await using var cli = new CliSession(output, error);
            var device = new ScriptedTransport(r => r.Command switch
            {
                Command.GetDeviceMode => ScriptedTransport.Reply(r, [0]),
                Command.Hf14aScan => ScriptedTransport.Reply(r, [4, 1, 2, 3, 4, targetAtqa[0], targetAtqa[1], targetSak, 0], Status.HfTagOk),
                Command.Mf1CheckKeysOnBlock => ScriptedTransport.Reply(r, [1, .. keyBytes], Status.HfTagOk),
                Command.Mf1WriteOneBlock => ScriptedTransport.Reply(r, [], Status.HfTagOk),
                _ => ScriptedTransport.Reply(r),
            });
            await cli.AttachAsync(device);

            // Invalid BCC on block 0 is rejected without --force.
            Assert.Equal(1, await cli.ExecuteAsync("hf mf wrbl --blk 0 -k FFFFFFFFFFFF -d 4D4F4E53000804006263646566676869"));
            Assert.DoesNotContain(device.Requests, r => r.Command == Command.Mf1WriteOneBlock);
            Assert.Contains("--force", error.ToString());

            // --force overrides the block 0 safety check.
            error.GetStringBuilder().Clear();
            Assert.Equal(0, await cli.ExecuteAsync("hf mf wrbl --blk 0 -k FFFFFFFFFFFF -d 4D4F4E53000804006263646566676869 --force"));
            Assert.Single(device.Requests, r => r.Command == Command.Mf1WriteOneBlock);

            // Recovery case: valid 4-byte block 0 onto a tag with corrupted SAK/ATQA prints a warning and proceeds.
            device.Requests.Clear();
            output.GetStringBuilder().Clear();
            targetSak = 0xE5;
            targetAtqa = [0xF6, 0x08];
            Assert.Equal(0, await cli.ExecuteAsync("hf mf wrbl --blk 0 -k FFFFFFFFFFFF -d 4D4F4E531F0804006263646566676869"));
            Assert.Contains("Warning:", output.ToString());
            Assert.Single(device.Requests, r => r.Command == Command.Mf1WriteOneBlock);

            // hf mf clone rejects a 7-byte dump on a 4-byte tag before writing any block, and succeeds with --force.
            device.Requests.Clear();
            error.GetStringBuilder().Clear();
            targetSak = 0x08;
            targetAtqa = [0x04, 0x00];
            Assert.Equal(1, await cli.ExecuteAsync($"hf mf clone -f \"{dumpPath}\" -d \"{dicPath}\""));
            Assert.DoesNotContain(device.Requests, r => r.Command == Command.Mf1WriteOneBlock);
            Assert.Contains("--force", error.ToString());

            Assert.Equal(0, await cli.ExecuteAsync($"hf mf clone -f \"{dumpPath}\" -d \"{dicPath}\" --force"));
            Assert.Equal(20, device.Requests.Count(r => r.Command == Command.Mf1WriteOneBlock));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

}
