using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ChameLab.Models;
using ChameLab.Plugins;
using ChameLab.Protocol;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class MetrodroidCardParserPluginTests
{
    private static string PluginDir() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ChameLab.Plugins", "Examples", "metrodroid-card-parser"));

    private static (PluginManager Manager, PluginPackage Package) LoadPlugin()
    {
        var pkg = PluginPackage.FromDirectory(PluginDir());
        pkg.ValidateSources();
        var manager = new PluginManager(new MemoryKeyValueStore());
        manager.Install(pkg);
        manager.Enable(pkg.Manifest.Id, pkg.Sha256, []);
        return (manager, pkg);
    }

    private static CardSave BlankClassic(TagSpecificType tag = TagSpecificType.Mifare1024, byte[]? uid = null)
    {
        var blockCount = tag.MifareClassicBlocks();
        var data = Enumerable.Range(0, blockCount).Select(_ => new byte[16]).ToList();
        var u = uid ?? [0x11, 0x22, 0x33, 0x44];
        Array.Copy(u, data[0], Math.Min(u.Length, 4));
        return new CardSave
        {
            Id = "classic-test",
            Name = "Classic Test",
            Tag = tag,
            Uid = u,
            Sak = tag == TagSpecificType.Mifare4096 ? (byte)0x18 : (byte)0x08,
            Atqa = [0x04, 0x00],
            Data = data,
        };
    }

    private static CardSave BlankUltralight(int pages = 20, byte[]? uid = null)
    {
        var u = uid ?? [0x04, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66];
        var data = Enumerable.Range(0, pages).Select(_ => new byte[4]).ToList();
        data[0] = [u[0], u[1], u[2], (byte)(0x88 ^ u[0] ^ u[1] ^ u[2])];
        data[1] = [u[3], u[4], u[5], u[6]];
        return new CardSave
        {
            Id = "ul-test",
            Name = "Ultralight Test",
            Tag = TagSpecificType.Mf0Ul11,
            Uid = u,
            Sak = 0x00,
            Atqa = [0x44, 0x00],
            Data = data,
        };
    }

    private static void SetBlock(CardSave card, int sector, int block, byte[] bytes)
    {
        var idx = sector < 32 ? sector * 4 + block : 128 + (sector - 32) * 16 + block;
        card.Data[idx] = bytes;
    }

    private static void SetBlockHex(CardSave card, int sector, int block, string hex) =>
        SetBlock(card, sector, block, Convert.FromHexString(hex));

    private static byte[] MakeValueBlock(int value, byte addr)
    {
        var buf = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), value);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), ~value);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), value);
        buf[12] = addr;
        buf[13] = (byte)~addr;
        buf[14] = addr;
        buf[15] = (byte)~addr;
        return buf;
    }

    private static ushort Crc16Ibm(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
        }
        return crc;
    }

    [Fact]
    public void PackageMeetsLimitsAndCompilesCleanly()
    {
        var pkg = PluginPackage.FromDirectory(PluginDir());
        pkg.ValidateSources();

        Assert.Equal("chamelab.metrodroid-card-parser", pkg.Manifest.Id);
        Assert.Empty(pkg.Manifest.Permissions);
        Assert.Empty(pkg.Manifest.Actions);
        Assert.NotNull(pkg.Manifest.CardParser);

        var bytes = pkg.ToArray();
        Assert.InRange(bytes.Length, 1, PluginPackage.MaxArchiveBytes);

        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        Assert.InRange(zip.Entries.Count, 10, 64);
        Assert.True(zip.Entries.Sum(e => e.Length) <= PluginPackage.MaxExpandedBytes);
    }

    [Fact]
    public async Task BlankAndRussianCardsDoNotMatch()
    {
        var (manager, _) = LoadPlugin();

        Assert.Empty(await manager.ParseCardAsync(BlankClassic(TagSpecificType.Mifare1024), "en"));
        Assert.Empty(await manager.ParseCardAsync(BlankClassic(TagSpecificType.Mifare4096), "en"));
        Assert.Empty(await manager.ParseCardAsync(BlankUltralight(), "en"));

        // Synthetic Troika Ultralight (page 4 starts with 0x0A, 0x05, ... / Troika header 0x117)
        var troikaUl = BlankUltralight();
        troikaUl.Data[4] = [0x11, 0x70, 0x00, 0x01];
        troikaUl.Data[5] = [0x23, 0x45, 0x67, 0x89];
        Assert.Empty(await manager.ParseCardAsync(troikaUl, "en"));

        // Synthetic Troika Classic (MAD AID 0x2000 / 0x2001 in sector 0)
        var troikaClassic = BlankClassic();
        SetBlockHex(troikaClassic, 0, 1, "00002000200100000000000000000000");
        SetBlockHex(troikaClassic, 8, 0, "11700001234567890000000000000000");
        Assert.Empty(await manager.ParseCardAsync(troikaClassic, "en"));

        // Synthetic Podorozhnik Classic (key hash excluded)
        var podorozhnik = BlankClassic();
        SetBlockHex(podorozhnik, 4, 0, "E8030000000000000000000000000000");
        Assert.Empty(await manager.ParseCardAsync(podorozhnik, "en"));
    }

    [Fact]
    public async Task ParsesOysterClassicCard()
    {
        var (manager, _) = LoadPlugin();
        var card = BlankClassic();
        SetBlockHex(card, 0, 1, "964142434445464748494A4B4C4D0101");
        SetBlockHex(card, 0, 2, "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF");

        // Serial 123456789 at sector 1 block 0 bytes 1..4 LE
        var s1b0 = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(s1b0.AsSpan(1, 4), 123456789u);
        SetBlock(card, 1, 0, s1b0);

        // Purse at sector 1 block 1: seq=5, value=1250 (£12.50) at LE bit offset 25 (15 bits)
        var purse = new byte[16];
        purse[1] = 5;
        uint val = 1250;
        // LE bit offset 25 = byte 3 bit 1
        var shifted = val << 1;
        purse[3] = (byte)(shifted & 0xFF);
        purse[4] = (byte)((shifted >> 8) & 0xFF);
        SetBlock(card, 1, 1, purse);

        var matches = await manager.ParseCardAsync(card, "en");
        var match = Assert.Single(matches);
        Assert.Null(match.Error);
        Assert.NotNull(match.Result);
        Assert.Equal("Oyster", match.Result.Title);
        Assert.Equal("0123456789", match.Result.CardNumber);
        Assert.Equal("12.50 GBP", match.Result.Balances[0].Value);
    }

    [Fact]
    public async Task ParsesSeqGoNextfareCard()
    {
        var (manager, _) = LoadPlugin();
        var card = BlankClassic(uid: [0x78, 0x56, 0x34, 0x12]);
        // Sector 0 Block 1: [00] + MANUFACTURER (16181A1B1C1D1E1F) + SEQ SYSTEM_CODE1 (5A5B20212223) + [00]
        SetBlockHex(card, 0, 1, "0016181A1B1C1D1E1F5A5B2021222300");

        // Balance record in sector 1 block 0: balance = 2550 (25.50 AUD) LE at offset 2, version = 3 at offset 13
        var balBlk = new byte[16];
        balBlk[0] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(balBlk.AsSpan(2, 2), 2550);
        balBlk[13] = 3;
        SetBlock(card, 1, 0, balBlk);

        // Config record in sector 1 block 2: expiry 2028-06-15 00:00, ticket type 0x0801 (Adult)
        var cfgBlk = new byte[16];
        uint dateBits = (28u << 9) | (6u << 5) | 15u;
        BinaryPrimitives.WriteUInt32LittleEndian(cfgBlk.AsSpan(4, 4), dateBits);
        BinaryPrimitives.WriteUInt16LittleEndian(cfgBlk.AsSpan(8, 2), 0x0801);
        SetBlock(card, 1, 2, cfgBlk);

        var matches = await manager.ParseCardAsync(card, "en");
        var match = Assert.Single(matches);
        Assert.Null(match.Error);
        Assert.NotNull(match.Result);
        Assert.Equal("Go card", match.Result.Title);
        Assert.Equal("25.50 AUD", match.Result.Balances[0].Value);
        Assert.Contains(match.Result.Fields, f => f.Label == "Ticket Class" && f.Value == "Adult");
    }

    [Fact]
    public async Task ParsesEasyCardClassic()
    {
        var (manager, _) = LoadPlugin();
        var card = BlankClassic();
        SetBlockHex(card, 0, 1, "0E140001070208030904081000000000");

        var s2b0 = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(s2b0.AsSpan(0, 4), 350);
        SetBlock(card, 2, 0, s2b0);

        // Top-up in sector 2 block 2: Unix ts 1700000000, amount 500 TWD
        var s2b2 = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(s2b2.AsSpan(1, 4), 1700000000u);
        BinaryPrimitives.WriteUInt16LittleEndian(s2b2.AsSpan(6, 2), 500);
        SetBlock(card, 2, 2, s2b2);

        var matches = await manager.ParseCardAsync(card, "en");
        var match = Assert.Single(matches);
        Assert.Null(match.Error);
        Assert.NotNull(match.Result);
        Assert.Equal("EasyCard", match.Result.Title);
        Assert.Equal("350 TWD", match.Result.Balances[0].Value);
        Assert.Single(match.Result.Trips);
        Assert.Equal("topup", match.Result.Trips[0].Mode);
    }

    [Fact]
    public async Task ParsesBilheteUnicoClassic()
    {
        var (manager, _) = LoadPlugin();
        var card = BlankClassic();

        // Sector 3 valid CRC16-IBM across all 48 bytes (last 2 bytes = CRC16 LE)
        var sec3 = new byte[48];
        sec3[0] = 0x12;
        var crc = Crc16Ibm(sec3.AsSpan(0, 46));
        BinaryPrimitives.WriteUInt16LittleEndian(sec3.AsSpan(46, 2), crc);
        SetBlock(card, 3, 0, sec3[0..16]);
        SetBlock(card, 3, 1, sec3[16..32]);
        SetBlock(card, 3, 2, sec3[32..48]);

        // Value blocks in sectors 5..8 blocks 1 and 2
        for (var sec = 5; sec <= 8; sec++)
        {
            var addr = (byte)(sec * 4 + 1);
            var val = sec == 8 ? 4400 : 0; // R$ 44.00 in sector 8
            SetBlock(card, sec, 1, MakeValueBlock(val, addr));
            SetBlock(card, sec, 2, MakeValueBlock(val, addr));
        }

        var matches = await manager.ParseCardAsync(card, "en");
        var match = Assert.Single(matches);
        Assert.Null(match.Error);
        Assert.NotNull(match.Result);
        Assert.Equal("Bilhete Unico", match.Result.Title);
        Assert.Equal("44.00 BRL", match.Result.Balances[0].Value);
    }

    [Fact]
    public async Task ParsesWarsawClassicCard()
    {
        var (manager, _) = LoadPlugin();
        var card = BlankClassic(uid: [0x01, 0x02, 0x03, 0x04]);
        SetBlockHex(card, 0, 1, "00001320132013200000000000000000");

        // Sector 2 block 0: expiry 2027-05-20 at bit 16 (7y/4m/5d), ticket type 0xBF6 at bit 32 (12b)
        var s2b0 = new byte[16];
        ushort expBits = (ushort)((27 << 9) | (5 << 5) | 20);
        s2b0[2] = (byte)(expBits >> 8);
        s2b0[3] = (byte)(expBits & 0xFF);
        s2b0[4] = 0xBF;
        s2b0[5] = 0x60;
        SetBlock(card, 2, 0, s2b0);

        var matches = await manager.ParseCardAsync(card, "en");
        var match = Assert.Single(matches);
        Assert.Null(match.Error);
        Assert.NotNull(match.Result);
        Assert.Equal("Warszawska Karta Miejska", match.Result.Title);
        Assert.Equal("004 00197121", match.Result.CardNumber);
        Assert.Single(match.Result.Subscriptions);
        Assert.Equal("90-day Ticket", match.Result.Subscriptions[0].Name);
        Assert.Equal("2027-05-20", match.Result.Subscriptions[0].ValidTo);
    }

    [Fact]
    public async Task ParsesManlyFastFerryErgCard()
    {
        var (manager, _) = LoadPlugin();
        var card = BlankClassic();
        // ERG signature in sector 0 block 1
        SetBlockHex(card, 0, 1, "32320000000101000000000000000000");
        // Metadata in sector 0 block 2: agency 0x0227 at offset 2, epoch 5000 at offset 5, serial AABBCCDD at offset 7
        var s0b2 = new byte[16];
        BinaryPrimitives.WriteUInt16BigEndian(s0b2.AsSpan(2, 2), 0x0227);
        BinaryPrimitives.WriteUInt16BigEndian(s0b2.AsSpan(5, 2), 5000);
        s0b2[7] = 0xAA; s0b2[8] = 0xBB; s0b2[9] = 0xCC; s0b2[10] = 0xDD;
        SetBlock(card, 0, 2, s0b2);

        // Index in sector 1: version 1, allocate sector 3 block 0 (index 9 = o(6)+x(3)) as 0x03 (balance)
        var s1b0 = new byte[16];
        s1b0[2] = 1;
        s1b0[3] = 0x03;
        SetBlock(card, 1, 0, s1b0);

        // Balance record in sector 3 block 0: bytes 7..8 == 0, balance 1850 (18.50 AUD) BE at offset 11
        var s3b0 = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(s3b0.AsSpan(11, 4), 1850u);
        SetBlock(card, 3, 0, s3b0);

        var matches = await manager.ParseCardAsync(card, "en");
        var match = Assert.Single(matches);
        Assert.Null(match.Error);
        Assert.NotNull(match.Result);
        Assert.Equal("Manly Fast Ferry", match.Result.Title);
        Assert.Equal("AABBCCDD", match.Result.CardNumber);
        Assert.Equal("18.50 AUD", match.Result.Balances[0].Value);
    }

    [Fact]
    public async Task ParsesTartuPiletCard()
    {
        var (manager, _) = LoadPlugin();
        var card = BlankClassic();
        SetBlockHex(card, 0, 1, "000003E103E100000000000000000000");
        var s1b0 = new byte[16];
        Encoding.ASCII.GetBytes("pilet.ee:").CopyTo(s1b0, 7);
        SetBlock(card, 1, 0, s1b0);
        var s1b1 = Encoding.ASCII.GetBytes("ekaart:212345678");
        SetBlock(card, 1, 1, s1b1);

        var matches = await manager.ParseCardAsync(card, "en");
        var match = Assert.Single(matches);
        Assert.Null(match.Error);
        Assert.NotNull(match.Result);
        Assert.Equal("Tartu Bus", match.Result.Title);
        Assert.Equal("12345678", match.Result.CardNumber);
    }

    [Fact]
    public async Task ParsesUltralightTransitTickets()
    {
        var (manager, _) = LoadPlugin();

        // 1. Compass Ultralight (Vancouver, Canada)
        var compass = BlankUltralight();
        ushort baseDate = (ushort)((26 << 9) | (6 << 5) | 10); // 2026-06-10
        compass.Data[4] = [0x0A, 0x04, 0x00, (byte)(baseDate & 0xFF)];
        compass.Data[5] = [(byte)(baseDate >> 8), 0x01, 0x81, 0x00]; // bit 7 set + product 0x01 (DayPass)
        compass.Data[6] = [0x00, 0x00, 0x00, 0x00];
        compass.Data[7] = [0x34, 0x12, 0x00, 0x00];
        var compassMatches = await manager.ParseCardAsync(compass, "en");
        var compassMatch = Assert.Single(compassMatches);
        Assert.Null(compassMatch.Error);
        Assert.Equal("Compass", compassMatch.Result?.Title);
        Assert.Contains(compassMatch.Result!.Fields, f => f.Label == "Product" && f.Value == "DayPass");

        // 2. HSL Ultralight (Helsinki, Finland)
        var hsl = BlankUltralight();
        hsl.Data[4] = [0x10, 0x92, 0x46, 0x21]; // ver=1, appId=0x924621
        hsl.Data[5] = [0x01, 0x00, 0x00, 0x00];
        var hslMatches = await manager.ParseCardAsync(hsl, "en");
        var hslMatch = Assert.Single(hslMatches);
        Assert.Null(hslMatch.Error);
        Assert.Equal("HSL Ultralight", hslMatch.Result?.Title);

        // 3. MRT Ultralight (Bangkok, Thailand)
        var mrt = BlankUltralight();
        mrt.Data[3] = [0x20, 0x4F, 0x24, 0x00];
        BinaryPrimitives.WriteUInt32BigEndian(mrt.Data[15], 12345678u);
        var mrtMatches = await manager.ParseCardAsync(mrt, "en");
        var mrtMatch = Assert.Single(mrtMatches);
        Assert.Null(mrtMatch.Error);
        Assert.Equal("MRT Ultralight", mrtMatch.Result?.Title);
        Assert.Equal("0001 0000 1234 5678", mrtMatch.Result?.CardNumber);
    }

    private static CardSave MakeDesfireCard(params DesfireApplicationSnapshot[] apps) => new()
    {
        Id = "desfire-test",
        Name = "DESFire Test",
        Tag = TagSpecificType.Hf14a4,
        Uid = [0x04, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66],
        Sak = 0x20,
        Atqa = [0x44, 0x03],
        Ats = [0x06, 0x75, 0x77, 0x81, 0x02, 0x80],
        Extra = new CardSaveExtra
        {
            Desfire = new DesfireSnapshot
            {
                Version = new DesfireChipVersion
                {
                    Hardware = [0x04, 0x01, 0x01, 0x01, 0x00, 0x18, 0x05],
                    Software = [0x04, 0x01, 0x01, 0x01, 0x04, 0x18, 0x05],
                    Manufacturing = new byte[14],
                },
                DirectoryStatus = apps.Length == 0 ? DesfireReadStatus.Empty : DesfireReadStatus.Ok,
                Applications = [.. apps],
            },
        },
    };

    [Fact]
    public async Task ParsesOrcaDesfireCard()
    {
        var (manager, _) = LoadPlugin();

        var serialData = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(serialData.AsSpan(4, 4), 12345678u);

        var balData = new byte[48];
        BinaryPrimitives.WriteUInt16BigEndian(balData.AsSpan(41, 2), 1525); // $15.25

        var tripRec = new byte[48];
        // agency=0x06 (Sound Transit) at bit 24..27, ts=1700000000 at bit 28..59
        // Bits 24..31: [agency:4][ts_top4:4]
        const uint ts = 1700000000u;
        tripRec[3] = (byte)((0x06 << 4) | (int)((ts >> 28) & 0x0F));
        tripRec[4] = (byte)((ts >> 20) & 0xFF);
        tripRec[5] = (byte)((ts >> 12) & 0xFF);
        tripRec[6] = (byte)((ts >> 4) & 0xFF);
        tripRec[7] = (byte)((ts & 0x0F) << 4);
        // fare = 275 ($2.75) at bit 120..134 -> byte 15..16 top 15 bits
        tripRec[15] = (byte)((275 >> 7) & 0xFF);
        tripRec[16] = (byte)((275 & 0x7F) << 1);

        var card = MakeDesfireCard(
            new DesfireApplicationSnapshot
            {
                Aid = "FFFFFF",
                Files =
                [
                    new DesfireFileSnapshot { FileId = 0x0F, FileType = DesfireFileType.StandardData, Status = DesfireReadStatus.Ok, Size = 8, Data = serialData },
                ],
            },
            new DesfireApplicationSnapshot
            {
                Aid = "3010F2",
                Files =
                [
                    new DesfireFileSnapshot { FileId = 0x04, FileType = DesfireFileType.StandardData, Status = DesfireReadStatus.Ok, Size = 48, Data = balData },
                    new DesfireFileSnapshot { FileId = 0x02, FileType = DesfireFileType.CyclicRecord, Status = DesfireReadStatus.Ok, Size = 48, Records = [tripRec] },
                ],
            });

        var matches = await manager.ParseCardAsync(card, "en");
        var match = Assert.Single(matches);
        Assert.Null(match.Error);
        Assert.NotNull(match.Result);
        Assert.Equal("ORCA", match.Result.Title);
        Assert.Equal("12345678", match.Result.CardNumber);
        Assert.Contains(match.Result.Balances, b => b.Value == "15.25 USD");
        var trip = Assert.Single(match.Result.Trips);
        Assert.Equal("Sound Transit", trip.Agency);
        Assert.Equal("2.75 USD", trip.Fare);
    }

    [Fact]
    public async Task ParsesClipperDesfireCard()
    {
        var (manager, _) = LoadPlugin();

        var idData = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(idData.AsSpan(1, 4), 1098765432u);

        var balData = new byte[24];
        BinaryPrimitives.WriteInt16BigEndian(balData.AsSpan(18, 2), -250); // -$2.50

        var tripData = new byte[32];
        BinaryPrimitives.WriteUInt16BigEndian(tripData.AsSpan(2, 2), 0x04); // BART
        BinaryPrimitives.WriteUInt16BigEndian(tripData.AsSpan(6, 2), 450);  // $4.50
        BinaryPrimitives.WriteUInt32BigEndian(tripData.AsSpan(12, 4), 2208988800u + 1700000000u);

        var card = MakeDesfireCard(new DesfireApplicationSnapshot
        {
            Aid = "9011F2",
            Files =
            [
                new DesfireFileSnapshot { FileId = 0x08, FileType = DesfireFileType.StandardData, Status = DesfireReadStatus.Ok, Size = 8, Data = idData },
                new DesfireFileSnapshot { FileId = 0x02, FileType = DesfireFileType.StandardData, Status = DesfireReadStatus.Ok, Size = 24, Data = balData },
                new DesfireFileSnapshot { FileId = 0x0E, FileType = DesfireFileType.StandardData, Status = DesfireReadStatus.Ok, Size = 32, Data = tripData },
            ],
        });

        var matches = await manager.ParseCardAsync(card, "en");
        var match = Assert.Single(matches);
        Assert.Null(match.Error);
        Assert.Equal("Clipper", match.Result?.Title);
        Assert.Equal("1098765432", match.Result?.CardNumber);
        Assert.Contains(match.Result!.Balances, b => b.Value == "-2.50 USD");
        var trip = Assert.Single(match.Result.Trips);
        Assert.Equal("BART", trip.Agency);
        Assert.Equal("4.50 USD", trip.Fare);
    }

    [Fact]
    public async Task ParsesAdditionalDesfireCardsAndAvoidsEmvFalsePositive()
    {
        var (manager, _) = LoadPlugin();

        // Plain Hf14a4 (e.g. EMV) without Desfire snapshot must NOT match
        var emv = new CardSave { Id = "emv", Tag = TagSpecificType.Hf14a4, Uid = [1, 2, 3, 4], Sak = 0x20, Atqa = [0x04, 0x00] };
        Assert.Empty(await manager.ParseCardAsync(emv, "en"));

        // Myki (0011F2 / 0x0F)
        var mykiFile = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(mykiFile.AsSpan(0, 4), 308425u);
        BinaryPrimitives.WriteUInt32LittleEndian(mykiFile.AsSpan(4, 4), 12345678u);
        var myki = MakeDesfireCard(new DesfireApplicationSnapshot
        {
            Aid = "0011F2",
            Files = [new DesfireFileSnapshot { FileId = 0x0F, FileType = DesfireFileType.StandardData, Status = DesfireReadStatus.Ok, Size = 8, Data = mykiFile }],
        });
        var mykiMatch = Assert.Single(await manager.ParseCardAsync(myki, "en"));
        Assert.Equal("Myki", mykiMatch.Result?.Title);
        Assert.StartsWith("30842512345678", mykiMatch.Result?.CardNumber);

        // IstanbulKart (422201 / 0x02 + secondary serial from UID)
        var istCard = MakeDesfireCard(new DesfireApplicationSnapshot
        {
            Aid = "422201",
            Files = [new DesfireFileSnapshot { FileId = 0x02, FileType = DesfireFileType.StandardData, Status = DesfireReadStatus.Ok, Size = 8, Data = Convert.FromHexString("6370600123456789") }],
        });
        var istMatch = Assert.Single(await manager.ParseCardAsync(istCard, "en"));
        Assert.Equal("IstanbulKart", istMatch.Result?.Title);
        Assert.Equal("6370 6001 2345 6789", istMatch.Result?.CardNumber);
        Assert.Contains(istMatch.Result!.Fields, f => f.Label == "Secondary Card Number" && f.Value == "04112233445566");

        // Blank DESFire
        var blank = MakeDesfireCard();
        var blankMatch = Assert.Single(await manager.ParseCardAsync(blank, "en"));
        Assert.Equal("Blank MIFARE DESFire", blankMatch.Result?.Title);

        // Unauthorized DESFire
        var locked = MakeDesfireCard(new DesfireApplicationSnapshot
        {
            Aid = "AABBCC",
            Files = [new DesfireFileSnapshot { FileId = 0x01, Status = DesfireReadStatus.Unauthorized }],
        });
        var lockedMatch = Assert.Single(await manager.ParseCardAsync(locked, "en"));
        Assert.Equal("Locked MIFARE DESFire", lockedMatch.Result?.Title);
    }
}
