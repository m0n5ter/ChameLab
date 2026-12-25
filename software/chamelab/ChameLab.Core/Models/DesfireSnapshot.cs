using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace ChameLab.Models;

public enum DesfireReadStatus
{
    Ok = 0,
    Empty = 1,
    Unauthorized = 2,
    Unsupported = 3,
    LimitExceeded = 4,
    Error = 5,
    Interrupted = 6,
}

public enum DesfireFileType : byte
{
    StandardData = 0x00,
    BackupData = 0x01,
    Value = 0x02,
    LinearRecord = 0x03,
    CyclicRecord = 0x04,
    Unknown = 0xFF,
}

public enum DesfireCommMode : byte
{
    Plain = 0x00,
    Mac = 0x01,
    Enciphered = 0x03,
    Unknown = 0xFF,
}

public readonly record struct DesfireKeySettingsInfo(
    byte KeySettings,
    byte MaxKeys,
    string KeyType,
    int KeyCount,
    bool AllowChangeMasterKey,
    bool FreeDirectoryList,
    bool FreeCreateDelete,
    bool ConfigChangeable)
{
    public static DesfireKeySettingsInfo? Decode(byte? keySettings, byte? maxKeys)
    {
        if (!keySettings.HasValue || !maxKeys.HasValue) return null;
        var ks = keySettings.Value;
        var mk = maxKeys.Value;
        var keyType = (mk & 0xC0) switch
        {
            0x00 => "DES / 2K3DES",
            0x40 => "3K3DES",
            0x80 => "AES",
            _ => $"0x{mk & 0xC0:X2}",
        };
        var count = mk & 0x0F;
        return new DesfireKeySettingsInfo(
            ks,
            mk,
            keyType,
            count,
            AllowChangeMasterKey: (ks & 0x01) != 0,
            FreeDirectoryList: (ks & 0x02) != 0,
            FreeCreateDelete: (ks & 0x04) != 0,
            ConfigChangeable: (ks & 0x08) != 0);
    }
}

public sealed class DesfireChipVersion
{
    public byte[] Hardware { get; set; } = [];
    public byte[] Software { get; set; } = [];
    public byte[] Manufacturing { get; set; } = [];

    public bool IsValid => Hardware.Length == 7 && Software.Length == 7 && Manufacturing.Length == 14;

    public int StorageSizeBytes
    {
        get
        {
            if (Hardware.Length < 6) return 0;
            var code = Hardware[5];
            var exp = code >> 1;
            if (exp is < 6 or > 20) return 0;
            return 1 << exp;
        }
    }

    /// <summary>False when the storage size byte's LSB is 1 (exact capacity lies between this power of two and the next).</summary>
    public bool StorageSizeIsExact => Hardware.Length >= 6 && (Hardware[5] & 1) == 0;

    public string StorageSizeText
    {
        get
        {
            var bytes = StorageSizeBytes;
            if (bytes <= 0) return string.Empty;
            var prefix = StorageSizeIsExact ? string.Empty : ">";
            return bytes >= 1024 && bytes % 1024 == 0
                ? $"{prefix}{bytes / 1024} KiB"
                : $"{prefix}{bytes} B";
        }
    }

    public string? HardwareVersionText => Hardware.Length >= 5 ? $"{Hardware[3]}.{Hardware[4]}" : null;
    public string? SoftwareVersionText => Software.Length >= 5 ? $"{Software[3]}.{Software[4]}" : null;

    public string? VendorName => Hardware.Length >= 1
        ? Hardware[0] == 0x04 ? "NXP" : $"0x{Hardware[0]:X2}"
        : null;

    public int? ProductionWeek => Manufacturing.Length >= 13 && TryDecodeBcd(Manufacturing[12], out var w) && w is >= 1 and <= 53
        ? w : null;

    public int? ProductionYear => Manufacturing.Length >= 14 && TryDecodeBcd(Manufacturing[13], out var y)
        ? 2000 + y : null;

    public string? BatchHex => Manufacturing.Length >= 12
        ? Convert.ToHexString(Manufacturing.AsSpan(7, 5))
        : null;

    public string RawHex => IsValid
        ? $"{Convert.ToHexString(Hardware)} {Convert.ToHexString(Software)} {Convert.ToHexString(Manufacturing)}"
        : string.Empty;

    private static bool TryDecodeBcd(byte b, out int value)
    {
        var hi = b >> 4;
        var lo = b & 0x0F;
        if (hi > 9 || lo > 9)
        {
            value = 0;
            return false;
        }
        value = hi * 10 + lo;
        return true;
    }

    public string VariantName
    {
        get
        {
            if (Hardware.Length < 5) return "MIFARE DESFire";
            return Hardware[3] switch
            {
                0x00 => "MIFARE DESFire (D40)",
                0x01 => "MIFARE DESFire EV1",
                0x12 => "MIFARE DESFire EV2",
                0x33 => "MIFARE DESFire EV3",
                0x30 => "MIFARE DESFire Light",
                _ => $"MIFARE DESFire (0x{Hardware[3]:X2}.{Hardware[4]:X2})",
            };
        }
    }

    public JsonObject ToJson() => new()
    {
        ["hardware"] = Convert.ToHexString(Hardware),
        ["software"] = Convert.ToHexString(Software),
        ["manufacturing"] = Convert.ToHexString(Manufacturing),
    };

    public static DesfireChipVersion FromJson(JsonNode? node)
    {
        if (node is not JsonObject o) return new DesfireChipVersion();
        return new DesfireChipVersion
        {
            Hardware = ParseHex((string?)o["hardware"]),
            Software = ParseHex((string?)o["software"]),
            Manufacturing = ParseHex((string?)o["manufacturing"]),
        };
    }

    private static byte[] ParseHex(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] : Hex.Parse(text);
}

public sealed class DesfireFileSnapshot
{
    public byte FileId { get; set; }
    public DesfireFileType FileType { get; set; } = DesfireFileType.Unknown;
    public DesfireCommMode CommMode { get; set; } = DesfireCommMode.Unknown;
    public ushort AccessRights { get; set; }
    public int Size { get; set; }
    public int MaxRecords { get; set; }
    public int CurrentRecords { get; set; }
    public int? LowerLimit { get; set; }
    public int? UpperLimit { get; set; }
    public int? LimitedCreditValue { get; set; }
    public byte? LimitedCreditEnabled { get; set; }
    public DesfireReadStatus Status { get; set; } = DesfireReadStatus.Error;
    public byte? DesfireStatusCode { get; set; }
    public byte[] Data { get; set; } = [];
    public List<byte[]> Records { get; set; } = [];
    public int? Value { get; set; }

    public int ReadAccessNibble => (AccessRights >> 12) & 0x0F;
    public int WriteAccessNibble => (AccessRights >> 8) & 0x0F;
    public int ReadWriteAccessNibble => (AccessRights >> 4) & 0x0F;
    public int ChangeAccessNibble => AccessRights & 0x0F;

    public bool IsFreeRead => ReadAccessNibble == 0x0E || ReadWriteAccessNibble == 0x0E;

    public long PayloadByteCount =>
        Data.Length + Records.Sum(r => (long)r.Length) + (Value.HasValue ? 4 : 0);

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["id"] = (int)FileId,
            ["type"] = FileType.ToString(),
            ["commMode"] = CommMode.ToString(),
            ["accessRights"] = AccessRights.ToString("X4"),
            ["size"] = Size,
            ["status"] = Status.ToString(),
        };
        if (MaxRecords > 0) o["maxRecords"] = MaxRecords;
        if (CurrentRecords > 0) o["currentRecords"] = CurrentRecords;
        if (LowerLimit.HasValue) o["lowerLimit"] = LowerLimit.Value;
        if (UpperLimit.HasValue) o["upperLimit"] = UpperLimit.Value;
        if (LimitedCreditValue.HasValue) o["limitedCreditValue"] = LimitedCreditValue.Value;
        if (LimitedCreditEnabled.HasValue) o["limitedCreditEnabled"] = (int)LimitedCreditEnabled.Value;
        if (DesfireStatusCode.HasValue) o["desfireStatus"] = DesfireStatusCode.Value.ToString("X2");
        if (Data.Length > 0) o["data"] = Convert.ToHexString(Data);
        if (Records.Count > 0)
            o["records"] = new JsonArray(Records.Select(r => (JsonNode)Convert.ToHexString(r)).ToArray());
        if (Value.HasValue) o["value"] = Value.Value;
        return o;
    }

    public static DesfireFileSnapshot FromJson(JsonObject o)
    {
        var file = new DesfireFileSnapshot
        {
            FileId = (byte)((int?)o["id"] ?? 0),
            FileType = Enum.TryParse<DesfireFileType>((string?)o["type"], true, out var ft) ? ft : DesfireFileType.Unknown,
            CommMode = Enum.TryParse<DesfireCommMode>((string?)o["commMode"], true, out var cm) ? cm : DesfireCommMode.Unknown,
            AccessRights = ushort.TryParse((string?)o["accessRights"], System.Globalization.NumberStyles.HexNumber, null, out var ar) ? ar : (ushort)0,
            Size = (int?)o["size"] ?? 0,
            MaxRecords = (int?)o["maxRecords"] ?? 0,
            CurrentRecords = (int?)o["currentRecords"] ?? 0,
            LowerLimit = (int?)o["lowerLimit"],
            UpperLimit = (int?)o["upperLimit"],
            LimitedCreditValue = (int?)o["limitedCreditValue"],
            LimitedCreditEnabled = o["limitedCreditEnabled"] is not null ? (byte)(int)o["limitedCreditEnabled"]! : null,
            Status = Enum.TryParse<DesfireReadStatus>((string?)o["status"], true, out var st) ? st : DesfireReadStatus.Error,
            Value = (int?)o["value"],
        };
        if (byte.TryParse((string?)o["desfireStatus"], System.Globalization.NumberStyles.HexNumber, null, out var dsc))
            file.DesfireStatusCode = dsc;
        if ((string?)o["data"] is { Length: > 0 } dataHex)
            file.Data = Hex.Parse(dataHex);
        if (o["records"] is JsonArray recs)
        {
            foreach (var r in recs)
            {
                if ((string?)r is { } recHex)
                    file.Records.Add(Hex.Parse(recHex));
            }
        }
        return file;
    }
}

public sealed class DesfireApplicationSnapshot
{
    /// <summary>3-byte application identifier in 6-character uppercase hex (e.g. "3010F2").</summary>
    public string Aid { get; set; } = string.Empty;
    public byte? KeySettings { get; set; }
    public byte? MaxKeys { get; set; }
    public DesfireReadStatus FileListStatus { get; set; } = DesfireReadStatus.Ok;
    public byte? DesfireStatusCode { get; set; }
    public List<DesfireFileSnapshot> Files { get; set; } = [];

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["aid"] = Aid.ToUpperInvariant(),
            ["fileListStatus"] = FileListStatus.ToString(),
            ["files"] = new JsonArray(Files.Select(f => (JsonNode)f.ToJson()).ToArray()),
        };
        if (KeySettings.HasValue) o["keySettings"] = KeySettings.Value.ToString("X2");
        if (MaxKeys.HasValue) o["maxKeys"] = MaxKeys.Value.ToString("X2");
        if (DesfireStatusCode.HasValue) o["desfireStatus"] = DesfireStatusCode.Value.ToString("X2");
        return o;
    }

    public static DesfireApplicationSnapshot FromJson(JsonObject o)
    {
        var app = new DesfireApplicationSnapshot
        {
            Aid = ((string?)o["aid"] ?? string.Empty).Trim().ToUpperInvariant(),
            FileListStatus = Enum.TryParse<DesfireReadStatus>((string?)o["fileListStatus"], true, out var st) ? st : DesfireReadStatus.Error,
        };
        if (byte.TryParse((string?)o["keySettings"], System.Globalization.NumberStyles.HexNumber, null, out var ks))
            app.KeySettings = ks;
        if (byte.TryParse((string?)o["maxKeys"], System.Globalization.NumberStyles.HexNumber, null, out var mk))
            app.MaxKeys = mk;
        if (byte.TryParse((string?)o["desfireStatus"], System.Globalization.NumberStyles.HexNumber, null, out var dsc))
            app.DesfireStatusCode = dsc;
        if (o["files"] is JsonArray files)
        {
            foreach (var item in files)
            {
                if (item is JsonObject fo)
                    app.Files.Add(DesfireFileSnapshot.FromJson(fo));
            }
        }
        return app;
    }
}

public sealed class DesfireSnapshot
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public DesfireChipVersion Version { get; set; } = new();
    public byte? MasterKeySettings { get; set; }
    public byte? MasterMaxKeys { get; set; }
    public DesfireReadStatus DirectoryStatus { get; set; } = DesfireReadStatus.Ok;
    public byte? DirectoryStatusCode { get; set; }
    public bool IsPartial { get; set; }
    public List<DesfireApplicationSnapshot> Applications { get; set; } = [];

    public int TotalFiles => Applications.Sum(a => a.Files.Count);
    public int ReadableFiles => Applications.Sum(a => a.Files.Count(f => f.Status is DesfireReadStatus.Ok or DesfireReadStatus.Empty));
    public long TotalPayloadBytes => Applications.Sum(a => a.Files.Sum(f => f.PayloadByteCount));

    public DesfireApplicationSnapshot? FindApplication(string aidHex)
    {
        var normalized = aidHex.Trim().ToUpperInvariant();
        return Applications.FirstOrDefault(a => string.Equals(a.Aid, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["version"] = Version.ToJson(),
            ["directoryStatus"] = DirectoryStatus.ToString(),
            ["partial"] = IsPartial,
            ["applications"] = new JsonArray(Applications.Select(a => (JsonNode)a.ToJson()).ToArray()),
        };
        if (MasterKeySettings.HasValue) o["masterKeySettings"] = MasterKeySettings.Value.ToString("X2");
        if (MasterMaxKeys.HasValue) o["masterMaxKeys"] = MasterMaxKeys.Value.ToString("X2");
        if (DirectoryStatusCode.HasValue) o["directoryStatusCode"] = DirectoryStatusCode.Value.ToString("X2");
        return o;
    }

    public static DesfireSnapshot? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        var snap = new DesfireSnapshot
        {
            SchemaVersion = (int?)o["schemaVersion"] ?? CurrentSchemaVersion,
            Version = DesfireChipVersion.FromJson(o["version"]),
            DirectoryStatus = Enum.TryParse<DesfireReadStatus>((string?)o["directoryStatus"], true, out var st) ? st : DesfireReadStatus.Error,
            IsPartial = (bool?)o["partial"] ?? false,
        };
        if (byte.TryParse((string?)o["masterKeySettings"], System.Globalization.NumberStyles.HexNumber, null, out var mks))
            snap.MasterKeySettings = mks;
        if (byte.TryParse((string?)o["masterMaxKeys"], System.Globalization.NumberStyles.HexNumber, null, out var mmk))
            snap.MasterMaxKeys = mmk;
        if (byte.TryParse((string?)o["directoryStatusCode"], System.Globalization.NumberStyles.HexNumber, null, out var dsc))
            snap.DirectoryStatusCode = dsc;
        if (o["applications"] is JsonArray apps)
        {
            foreach (var item in apps)
            {
                if (item is JsonObject ao)
                    snap.Applications.Add(DesfireApplicationSnapshot.FromJson(ao));
            }
        }
        return snap;
    }
}
