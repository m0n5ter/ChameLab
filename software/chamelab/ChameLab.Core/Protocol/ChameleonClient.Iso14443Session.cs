using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ChameLab.Protocol;

/// <summary>
/// Active ISO 14443-4 T=CL reader session on a ChameleonUltra.
/// Keeps the HF field alive and preserves card selection and T=CL block numbering
/// across multiple APDU exchanges.
/// </summary>
public sealed class Iso14443Session
{
    private const byte ProtocolVersion = 1;
    private const byte OpOpen = 1;
    private const byte OpExchange = 2;
    private const byte OpClose = 3;

    private readonly ChameleonConnection _conn;
    private bool _closed;

    internal Iso14443Session(
        ChameleonConnection conn,
        byte sessionId,
        byte[] uid,
        byte[] atqa,
        byte sak,
        byte[] ats)
    {
        _conn = conn;
        SessionId = sessionId;
        Uid = uid;
        Atqa = atqa;
        Sak = sak;
        Ats = ats;
    }

    public byte SessionId { get; }
    public byte[] Uid { get; }
    public byte[] Atqa { get; }
    public byte Sak { get; }
    public byte[] Ats { get; }

    public async Task<byte[]> ExchangeApduAsync(ReadOnlyMemory<byte> apdu, int timeoutMs = 5000, CancellationToken ct = default)
    {
        if (_closed) throw new ObjectDisposedException(nameof(Iso14443Session));
        if (apdu.Length == 0) throw new ArgumentException("APDU cannot be empty.", nameof(apdu));
        if (apdu.Length > 512) throw new ArgumentOutOfRangeException(nameof(apdu), "APDU exceeds maximum supported length (512 bytes).");

        var payload = new byte[3 + apdu.Length];
        payload[0] = ProtocolVersion;
        payload[1] = OpExchange;
        payload[2] = SessionId;
        apdu.Span.CopyTo(payload.AsSpan(3));

        var frame = await _conn.SendAsync(Command.Hf14a4Session, payload, timeoutMs: timeoutMs, ct: ct).ConfigureAwait(false);
        if (frame.Status != Status.HfTagOk)
            throw new ChameleonException(frame.Status.Describe(), frame.Status);
        if (frame.Data.Length < 2 || frame.Data[0] != ProtocolVersion || frame.Data[1] != SessionId)
            throw new InvalidDataException("Invalid ISO 14443-4 session exchange response.");

        return frame.Data[2..];
    }

    internal async Task CloseBestEffortAsync()
    {
        if (_closed) return;
        _closed = true;
        try
        {
            using var cts = new CancellationTokenSource(2000);
            await _conn.SendAsync(Command.Hf14a4Session, [ProtocolVersion, OpClose, SessionId], timeoutMs: 2000, ct: cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup on close/disconnect.
        }
    }

    internal static async Task<Iso14443Session> OpenAsync(ChameleonConnection conn, int timeoutMs, CancellationToken ct)
    {
        var frame = await conn.SendAsync(Command.Hf14a4Session, [ProtocolVersion, OpOpen], timeoutMs: timeoutMs, ct: ct).ConfigureAwait(false);
        if (frame.Status != Status.HfTagOk)
            throw new ChameleonException(frame.Status.Describe(), frame.Status);

        var data = frame.Data;
        if (data.Length < 7 || data[0] != ProtocolVersion || data[1] == 0)
            throw new InvalidDataException("Invalid ISO 14443-4 session open response.");

        var sessionId = data[1];
        var pos = 2;
        var uidLen = data[pos++];
        if (pos + uidLen + 4 > data.Length)
            throw new InvalidDataException("Truncated ISO 14443-4 session open response.");

        var uid = data[pos..(pos + uidLen)];
        pos += uidLen;
        var atqa = data[pos..(pos + 2)];
        pos += 2;
        var sak = data[pos++];
        var atsLen = data[pos++];
        if (pos + atsLen > data.Length)
            throw new InvalidDataException("Truncated ATS in ISO 14443-4 session open response.");

        var ats = data[pos..(pos + atsLen)];
        return new Iso14443Session(conn, sessionId, uid, atqa, sak, ats);
    }
}

public sealed partial class ChameleonClient
{
    public Task<bool> SupportsHf14a4SessionAsync(CancellationToken ct = default) =>
        HasCommandAsync(Command.Hf14a4Session, ct);

    /// <summary>
    /// Opens an exclusive ISO 14443-4 T=CL reader session on the device, runs <paramref name="work"/>,
    /// and guarantees session close and previous device mode restoration in <c>finally</c>.
    /// </summary>
    public async Task<T> RunIso14443SessionAsync<T>(
        Func<Iso14443Session, Task<T>> work,
        int openTimeoutMs = 5000,
        CancellationToken ct = default)
    {
        if (!await SupportsHf14a4SessionAsync(ct).ConfigureAwait(false))
            throw new NotSupportedException("Firmware update required: device does not support persistent ISO 14443-4 sessions.");

        T result = default!;
        await conn.RunExclusiveAsync(async () =>
        {
            var previousMode = await GetDeviceModeAsync(ct).ConfigureAwait(false);
            var switchedMode = previousMode != DeviceMode.Reader;
            Iso14443Session? session = null;
            try
            {
                if (switchedMode)
                    await SetDeviceModeAsync(DeviceMode.Reader, ct).ConfigureAwait(false);

                session = await Iso14443Session.OpenAsync(conn, openTimeoutMs, ct).ConfigureAwait(false);
                result = await work(session).ConfigureAwait(false);
            }
            finally
            {
                if (session is not null)
                    await session.CloseBestEffortAsync().ConfigureAwait(false);

                if (switchedMode && conn.IsConnected)
                {
                    try
                    {
                        using var restoreCts = new CancellationTokenSource(2000);
                        await SetDeviceModeAsync(previousMode, restoreCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore mode restore failure if device disconnected.
                    }
                }
            }
        }, ct).ConfigureAwait(false);
        return result;
    }
}
