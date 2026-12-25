using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Services;

public sealed record DesfireReadOptions
{
    public int MaxFileBytes { get; init; } = 8192;
    public int MaxTotalBytes { get; init; } = 65536;
    public int MaxContinuationFrames { get; init; } = 64;
    public int ApduTimeoutMs { get; init; } = 5000;
    public bool ReadOpenFiles { get; init; } = true;
    public bool ReturnPartialOnCancel { get; init; }
}

public sealed record DesfireReadProgress(
    string Stage,
    int CompletedSteps,
    int TotalSteps,
    string? CurrentAid = null,
    byte? CurrentFileId = null);

public readonly record struct DesfireResponse(byte Status, byte[] Data);

/// <summary>
/// Native-wrapped DESFire command layer over an active <see cref="Iso14443Session"/>.
/// Handles ISO 7816-4 native wrapping (<c>90 INS 00 00 [Lc Data] 00</c>) and <c>91 AF</c>
/// continuation frames with strict bounds on frame count and payload size.
/// </summary>
public sealed class DesfireNativeClient
{
    public const byte InsGetVersion = 0x60;
    public const byte InsGetApplicationIds = 0x6A;
    public const byte InsSelectApplication = 0x5A;
    public const byte InsGetKeySettings = 0x45;
    public const byte InsGetFileIds = 0x6F;
    public const byte InsGetFileSettings = 0xF5;
    public const byte InsReadData = 0xBD;
    public const byte InsGetValue = 0x6C;
    public const byte InsReadRecords = 0xBB;
    public const byte InsAdditionalFrame = 0xAF;

    public const byte StatusOk = 0x00;
    public const byte StatusNoChanges = 0x0C;
    public const byte StatusOutOfEeprom = 0x0E;
    public const byte StatusIllegalCommand = 0x1C;
    public const byte StatusIntegrityError = 0x1E;
    public const byte StatusNoSuchKey = 0x40;
    public const byte StatusLengthError = 0x7E;
    public const byte StatusPermissionDenied = 0x9D;
    public const byte StatusParameterError = 0x9E;
    public const byte StatusAppNotFound = 0xA0;
    public const byte StatusAuthenticationError = 0xAE;
    public const byte StatusAdditionalFrame = 0xAF;
    public const byte StatusBoundaryError = 0xBE;
    public const byte StatusCommandAborted = 0xCA;
    public const byte StatusFileNotFound = 0xF0;

    private readonly Iso14443Session _session;
    private readonly int _timeoutMs;

    public DesfireNativeClient(Iso14443Session session, int timeoutMs = 5000)
    {
        _session = session;
        _timeoutMs = timeoutMs;
    }

    public async Task<DesfireResponse> SendSingleAsync(byte ins, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        byte[] apdu;
        if (data.Length == 0)
        {
            apdu = [0x90, ins, 0x00, 0x00, 0x00];
        }
        else
        {
            if (data.Length > 255)
                throw new ArgumentOutOfRangeException(nameof(data), "DESFire native APDU payload cannot exceed 255 bytes.");
            apdu = new byte[6 + data.Length];
            apdu[0] = 0x90;
            apdu[1] = ins;
            apdu[2] = 0x00;
            apdu[3] = 0x00;
            apdu[4] = (byte)data.Length;
            data.Span.CopyTo(apdu.AsSpan(5));
            apdu[^1] = 0x00;
        }

        var reply = await _session.ExchangeApduAsync(apdu, _timeoutMs, ct).ConfigureAwait(false);
        if (reply.Length < 2 || reply[^2] != 0x91)
            throw new InvalidDataException($"Invalid DESFire status word: {Convert.ToHexString(reply)}");

        return new DesfireResponse(reply[^1], reply[..^2]);
    }

    public async Task<DesfireResponse> SendChainedAsync(
        byte ins,
        ReadOnlyMemory<byte> data,
        int maxFrames = 64,
        int maxBytes = 65536,
        CancellationToken ct = default)
    {
        var first = await SendSingleAsync(ins, data, ct).ConfigureAwait(false);
        if (first.Status != StatusAdditionalFrame)
            return first;

        using var ms = new MemoryStream(first.Data.Length * 2);
        ms.Write(first.Data);

        var frames = 1;
        var current = first;
        while (current.Status == StatusAdditionalFrame)
        {
            if (frames >= maxFrames)
                throw new InvalidDataException($"DESFire continuation frame limit ({maxFrames}) exceeded.");
            current = await SendSingleAsync(InsAdditionalFrame, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
            frames++;
            if (ms.Length + current.Data.Length > maxBytes)
                throw new InvalidDataException($"DESFire response size limit ({maxBytes} bytes) exceeded.");
            ms.Write(current.Data);
        }

        return new DesfireResponse(current.Status, ms.ToArray());
    }
}

/// <summary>
/// High-level MIFARE DESFire reader that confirms the chip via GetVersion,
/// enumerates applications and file settings, and reads open files into a
/// <see cref="DesfireSnapshot"/> attached to a <see cref="CardSave"/>.
/// </summary>
public static class DesfireReader
{
    private const int ReadChunkBytes = 256;

    /// <summary>
    /// Quick probe via GetVersion to identify a MIFARE DESFire chip without enumerating applications or files.
    /// Returns null if the tag does not answer with a valid 3-frame DESFire version response.
    /// </summary>
    public static async Task<DesfireChipVersion?> ProbeVersionAsync(
        ChameleonClient client,
        int timeoutMs = 2000,
        CancellationToken ct = default)
    {
        if (!await client.SupportsHf14a4SessionAsync(ct).ConfigureAwait(false))
            return null;

        try
        {
            return await client.RunIso14443SessionAsync(async session =>
            {
                var des = new DesfireNativeClient(session, timeoutMs);
                var version = await ReadVersionAsync(des, ct).ConfigureAwait(false);
                return version.IsValid ? version : null;
            }, timeoutMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    public static async Task<CardSave> ReadAsync(
        ChameleonClient client,
        DesfireReadOptions? options = null,
        IProgress<DesfireReadProgress>? progress = null,
        CancellationToken ct = default)
    {
        options ??= new DesfireReadOptions();

        return await client.RunIso14443SessionAsync(async session =>
        {
            var des = new DesfireNativeClient(session, options.ApduTimeoutMs);
            var snapshot = new DesfireSnapshot();

            progress?.Report(new DesfireReadProgress("GetVersion", 0, 1));
            snapshot.Version = await ReadVersionAsync(des, ct).ConfigureAwait(false);
            if (!snapshot.Version.IsValid)
                throw new InvalidDataException("Card did not return a valid MIFARE DESFire version response.");

            // Select PICC master application (000000) and read key settings + directory.
            try
            {
                var selMaster = await des.SendSingleAsync(DesfireNativeClient.InsSelectApplication, new byte[3], ct).ConfigureAwait(false);
                if (selMaster.Status == DesfireNativeClient.StatusOk)
                {
                    var mks = await des.SendSingleAsync(DesfireNativeClient.InsGetKeySettings, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
                    if (mks.Status == DesfireNativeClient.StatusOk && mks.Data.Length >= 2)
                    {
                        snapshot.MasterKeySettings = mks.Data[0];
                        snapshot.MasterMaxKeys = mks.Data[1];
                    }
                }

                progress?.Report(new DesfireReadProgress("GetApplicationIds", 0, 1));
                var appResp = await des.SendChainedAsync(
                    DesfireNativeClient.InsGetApplicationIds,
                    ReadOnlyMemory<byte>.Empty,
                    options.MaxContinuationFrames,
                    options.MaxTotalBytes,
                    ct).ConfigureAwait(false);

                if (appResp.Status == DesfireNativeClient.StatusOk)
                {
                    snapshot.DirectoryStatus = appResp.Data.Length == 0 ? DesfireReadStatus.Empty : DesfireReadStatus.Ok;
                    var aids = ParseAids(appResp.Data);
                    var totalSteps = Math.Max(1, aids.Count);
                    long totalBytes = 0;

                    for (var i = 0; i < aids.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var aidBytes = aids[i];
                        var aidHex = Convert.ToHexString(aidBytes);
                        progress?.Report(new DesfireReadProgress("Application", i, totalSteps, aidHex));

                        var appSnap = new DesfireApplicationSnapshot { Aid = aidHex };
                        snapshot.Applications.Add(appSnap);

                        var sel = await des.SendSingleAsync(DesfireNativeClient.InsSelectApplication, aidBytes, ct).ConfigureAwait(false);
                        if (sel.Status != DesfireNativeClient.StatusOk)
                        {
                            appSnap.FileListStatus = MapStatus(sel.Status);
                            appSnap.DesfireStatusCode = sel.Status;
                            continue;
                        }

                        var ks = await des.SendSingleAsync(DesfireNativeClient.InsGetKeySettings, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
                        if (ks.Status == DesfireNativeClient.StatusOk && ks.Data.Length >= 2)
                        {
                            appSnap.KeySettings = ks.Data[0];
                            appSnap.MaxKeys = ks.Data[1];
                        }

                        var fids = await des.SendChainedAsync(
                            DesfireNativeClient.InsGetFileIds,
                            ReadOnlyMemory<byte>.Empty,
                            options.MaxContinuationFrames,
                            4096,
                            ct).ConfigureAwait(false);

                        if (fids.Status != DesfireNativeClient.StatusOk)
                        {
                            appSnap.FileListStatus = MapStatus(fids.Status);
                            appSnap.DesfireStatusCode = fids.Status;
                            continue;
                        }

                        appSnap.FileListStatus = fids.Data.Length == 0 ? DesfireReadStatus.Empty : DesfireReadStatus.Ok;
                        foreach (var fid in fids.Data)
                        {
                            ct.ThrowIfCancellationRequested();
                            progress?.Report(new DesfireReadProgress("File", i, totalSteps, aidHex, fid));

                            var fileSnap = await ReadFileAsync(des, fid, options, totalBytes, ct).ConfigureAwait(false);
                            totalBytes += fileSnap.PayloadByteCount;
                            appSnap.Files.Add(fileSnap);
                        }
                    }
                    progress?.Report(new DesfireReadProgress("Done", totalSteps, totalSteps));
                }
                else
                {
                    snapshot.DirectoryStatus = MapStatus(appResp.Status);
                    snapshot.DirectoryStatusCode = appResp.Status;
                }
            }
            catch (ChameleonException ex) when (IsCardLostStatus(ex.Status))
            {
                MarkInterrupted(snapshot);
            }
            catch (OperationCanceledException) when (options.ReturnPartialOnCancel && ct.IsCancellationRequested)
            {
                MarkInterrupted(snapshot);
            }

            var card = new CardSave
            {
                Name = snapshot.Version.VariantName,
                Tag = TagSpecificType.Hf14a4,
                Uid = session.Uid,
                Atqa = session.Atqa,
                Sak = session.Sak,
                Ats = session.Ats,
                Extra = new CardSaveExtra { Desfire = snapshot },
            };
            return card;
        }, options.ApduTimeoutMs, ct).ConfigureAwait(false);
    }

    private static async Task<DesfireChipVersion> ReadVersionAsync(DesfireNativeClient des, CancellationToken ct)
    {
        var hw = await des.SendSingleAsync(DesfireNativeClient.InsGetVersion, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
        if (hw.Status != DesfireNativeClient.StatusAdditionalFrame || hw.Data.Length != 7)
            return new DesfireChipVersion();

        var sw = await des.SendSingleAsync(DesfireNativeClient.InsAdditionalFrame, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
        if (sw.Status != DesfireNativeClient.StatusAdditionalFrame || sw.Data.Length != 7)
            return new DesfireChipVersion();

        var mfg = await des.SendSingleAsync(DesfireNativeClient.InsAdditionalFrame, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
        if (mfg.Status != DesfireNativeClient.StatusOk || mfg.Data.Length != 14)
            return new DesfireChipVersion();

        return new DesfireChipVersion
        {
            Hardware = hw.Data,
            Software = sw.Data,
            Manufacturing = mfg.Data,
        };
    }

    private static async Task<DesfireFileSnapshot> ReadFileAsync(
        DesfireNativeClient des,
        byte fileId,
        DesfireReadOptions options,
        long totalBytesSoFar,
        CancellationToken ct)
    {
        var file = new DesfireFileSnapshot { FileId = fileId };

        var settings = await des.SendSingleAsync(DesfireNativeClient.InsGetFileSettings, new[] { fileId }, ct).ConfigureAwait(false);
        if (settings.Status != DesfireNativeClient.StatusOk || settings.Data.Length < 4)
        {
            file.Status = settings.Status == DesfireNativeClient.StatusOk
                ? DesfireReadStatus.Error
                : MapStatus(settings.Status);
            file.DesfireStatusCode = settings.Status;
            return file;
        }

        ParseFileSettings(file, settings.Data);

        if (!options.ReadOpenFiles)
        {
            file.Status = file.IsFreeRead ? DesfireReadStatus.Empty : DesfireReadStatus.Unauthorized;
            return file;
        }

        if (!file.IsFreeRead)
        {
            file.Status = DesfireReadStatus.Unauthorized;
            return file;
        }

        if (file.CommMode is DesfireCommMode.Enciphered or DesfireCommMode.Unknown)
        {
            file.Status = DesfireReadStatus.Unsupported;
            return file;
        }

        switch (file.FileType)
        {
            case DesfireFileType.StandardData:
            case DesfireFileType.BackupData:
                await ReadStandardFileAsync(des, file, options, totalBytesSoFar, ct).ConfigureAwait(false);
                break;

            case DesfireFileType.Value:
                await ReadValueFileAsync(des, file, ct).ConfigureAwait(false);
                break;

            case DesfireFileType.LinearRecord:
            case DesfireFileType.CyclicRecord:
                await ReadRecordFileAsync(des, file, options, totalBytesSoFar, ct).ConfigureAwait(false);
                break;

            default:
                file.Status = DesfireReadStatus.Unsupported;
                break;
        }

        return file;
    }

    private static async Task ReadStandardFileAsync(
        DesfireNativeClient des,
        DesfireFileSnapshot file,
        DesfireReadOptions options,
        long totalBytesSoFar,
        CancellationToken ct)
    {
        if (file.Size <= 0)
        {
            file.Status = DesfireReadStatus.Empty;
            return;
        }
        if (file.Size > options.MaxFileBytes || totalBytesSoFar + file.Size > options.MaxTotalBytes)
        {
            file.Status = DesfireReadStatus.LimitExceeded;
            return;
        }

        var buffer = new byte[file.Size];
        var offset = 0;
        while (offset < file.Size)
        {
            var toRead = Math.Min(ReadChunkBytes, file.Size - offset);
            var req = new byte[7];
            req[0] = file.FileId;
            WriteUInt24Le(req.AsSpan(1, 3), offset);
            WriteUInt24Le(req.AsSpan(4, 3), toRead);

            var resp = await des.SendChainedAsync(
                DesfireNativeClient.InsReadData,
                req,
                options.MaxContinuationFrames,
                options.MaxFileBytes,
                ct).ConfigureAwait(false);

            if (resp.Status != DesfireNativeClient.StatusOk)
            {
                file.Status = MapStatus(resp.Status);
                file.DesfireStatusCode = resp.Status;
                return;
            }
            if (resp.Data.Length != toRead)
            {
                file.Status = DesfireReadStatus.Error;
                return;
            }
            resp.Data.CopyTo(buffer.AsSpan(offset));
            offset += toRead;
        }

        file.Data = buffer;
        file.Status = DesfireReadStatus.Ok;
    }

    private static async Task ReadValueFileAsync(
        DesfireNativeClient des,
        DesfireFileSnapshot file,
        CancellationToken ct)
    {
        var resp = await des.SendSingleAsync(DesfireNativeClient.InsGetValue, new[] { file.FileId }, ct).ConfigureAwait(false);
        if (resp.Status != DesfireNativeClient.StatusOk)
        {
            file.Status = MapStatus(resp.Status);
            file.DesfireStatusCode = resp.Status;
            return;
        }
        if (resp.Data.Length < 4)
        {
            file.Status = DesfireReadStatus.Error;
            return;
        }
        file.Value = BinaryPrimitives.ReadInt32LittleEndian(resp.Data.AsSpan(0, 4));
        file.Status = DesfireReadStatus.Ok;
    }

    private static async Task ReadRecordFileAsync(
        DesfireNativeClient des,
        DesfireFileSnapshot file,
        DesfireReadOptions options,
        long totalBytesSoFar,
        CancellationToken ct)
    {
        if (file.CurrentRecords <= 0 || file.Size <= 0)
        {
            file.Status = DesfireReadStatus.Empty;
            return;
        }

        var expectedBytes = (long)file.CurrentRecords * file.Size;
        if (expectedBytes > options.MaxFileBytes || totalBytesSoFar + expectedBytes > options.MaxTotalBytes)
        {
            file.Status = DesfireReadStatus.LimitExceeded;
            return;
        }

        var recordsPerChunk = Math.Max(1, ReadChunkBytes / file.Size);
        var records = new List<byte[]>(file.CurrentRecords);
        var offset = 0;

        while (offset < file.CurrentRecords)
        {
            var count = Math.Min(recordsPerChunk, file.CurrentRecords - offset);
            var req = new byte[7];
            req[0] = file.FileId;
            WriteUInt24Le(req.AsSpan(1, 3), offset);
            WriteUInt24Le(req.AsSpan(4, 3), count);

            var resp = await des.SendChainedAsync(
                DesfireNativeClient.InsReadRecords,
                req,
                options.MaxContinuationFrames,
                options.MaxFileBytes,
                ct).ConfigureAwait(false);

            if (resp.Status != DesfireNativeClient.StatusOk)
            {
                file.Status = MapStatus(resp.Status);
                file.DesfireStatusCode = resp.Status;
                return;
            }
            if (resp.Data.Length != count * file.Size)
            {
                file.Status = DesfireReadStatus.Error;
                return;
            }

            for (var r = 0; r < count; r++)
                records.Add(resp.Data[(r * file.Size)..((r + 1) * file.Size)]);

            offset += count;
        }

        file.Records = records;
        file.Status = DesfireReadStatus.Ok;
    }

    internal static void ParseFileSettings(DesfireFileSnapshot file, ReadOnlySpan<byte> data)
    {
        file.FileType = data[0] switch
        {
            0x00 => DesfireFileType.StandardData,
            0x01 => DesfireFileType.BackupData,
            0x02 => DesfireFileType.Value,
            0x03 => DesfireFileType.LinearRecord,
            0x04 => DesfireFileType.CyclicRecord,
            _ => DesfireFileType.Unknown,
        };

        file.CommMode = (data[1] & 0x03) switch
        {
            0x00 or 0x02 => DesfireCommMode.Plain,
            0x01 => DesfireCommMode.Mac,
            0x03 => DesfireCommMode.Enciphered,
            _ => DesfireCommMode.Unknown,
        };

        file.AccessRights = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(2, 2));

        switch (file.FileType)
        {
            case DesfireFileType.StandardData:
            case DesfireFileType.BackupData:
                if (data.Length >= 7)
                    file.Size = ReadUInt24Le(data.Slice(4, 3));
                break;

            case DesfireFileType.Value:
                file.Size = 4;
                if (data.Length >= 17)
                {
                    file.LowerLimit = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(4, 4));
                    file.UpperLimit = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(8, 4));
                    file.LimitedCreditValue = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(12, 4));
                    file.LimitedCreditEnabled = data[16];
                }
                break;

            case DesfireFileType.LinearRecord:
            case DesfireFileType.CyclicRecord:
                if (data.Length >= 13)
                {
                    file.Size = ReadUInt24Le(data.Slice(4, 3));
                    file.MaxRecords = ReadUInt24Le(data.Slice(7, 3));
                    file.CurrentRecords = ReadUInt24Le(data.Slice(10, 3));
                }
                break;
        }
    }

    private static List<byte[]> ParseAids(byte[] data)
    {
        var result = new List<byte[]>(data.Length / 3);
        for (var i = 0; i + 3 <= data.Length; i += 3)
            result.Add(data[i..(i + 3)]);
        return result;
    }

    private static int ReadUInt24Le(ReadOnlySpan<byte> span) =>
        span[0] | (span[1] << 8) | (span[2] << 16);

    private static void WriteUInt24Le(Span<byte> span, int value)
    {
        span[0] = (byte)(value & 0xFF);
        span[1] = (byte)((value >> 8) & 0xFF);
        span[2] = (byte)((value >> 16) & 0xFF);
    }

    private static DesfireReadStatus MapStatus(byte status) => status switch
    {
        DesfireNativeClient.StatusOk => DesfireReadStatus.Ok,
        DesfireNativeClient.StatusPermissionDenied or DesfireNativeClient.StatusAuthenticationError => DesfireReadStatus.Unauthorized,
        DesfireNativeClient.StatusIllegalCommand => DesfireReadStatus.Unsupported,
        _ => DesfireReadStatus.Error,
    };

    private static void MarkInterrupted(DesfireSnapshot snapshot)
    {
        snapshot.IsPartial = true;
        var lastApp = snapshot.Applications.LastOrDefault();
        if (lastApp is null) return;
        var lastFile = lastApp.Files.LastOrDefault();
        if (lastFile is not null && lastFile.Status == DesfireReadStatus.Error)
            lastFile.Status = DesfireReadStatus.Interrupted;
    }

    private static bool IsCardLostStatus(Status status) =>
        status is Status.HfTagNo or Status.HfErrStat or Status.HfErrCrc or Status.HfErrParity or Status.StateConflict;
}
