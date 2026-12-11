using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Services;

/// <summary>Summary of captured reader authentications for one classic block and key type.</summary>
public sealed record Mfkey32NonceGroup(int Sector, int Block, MfKeyType KeyType, int DistinctCount, int TotalCount)
{
    /// <summary>True when at least two distinct exchanges exist for mfkey32 recovery.</summary>
    public bool IsReady => DistinctCount >= 2;
}

/// <summary>
/// Manages device emulation state and incremental mfkey32 detection log collection for a single card session.
/// </summary>
public sealed class Mfkey32Session
{
    private readonly List<DetectionLog> _capturedLogs = new();
    private readonly HashSet<(int Block, MfKeyType KeyType, string UidHex, string NtHex, string NrHex, string ArHex)> _seen = new();

    private DeviceMode _previousMode;
    private int _previousSlot;
    private Mf1EmulatorConfig? _originalConfig;
    private bool _slotChanged;
    private bool _modeChanged;
    private bool _emulationModified;
    private int _lastRawLogCount = -1;

    public Mfkey32Session(ChameleonClient client, CardSave card)
    {
        Client = client;
        Card = card;
    }

    public ChameleonClient Client { get; }
    public CardSave Card { get; }
    public int SelectedSlot { get; private set; }
    public bool SlotUploaded { get; private set; }
    public IReadOnlyList<DetectionLog> CapturedLogs => _capturedLogs;
    public bool NeedsRestore => _slotChanged || _modeChanged || _emulationModified;

    /// <summary>
    /// Ensures <paramref name="slot1Based"/> holds <see cref="Card"/> and starts tag emulation with detection enabled.
    /// </summary>
    public async Task PrepareSlotAsync(
        int slot1Based,
        IReadOnlyList<SlotInfo> slots,
        IProgress<MifareProgress>? uploadProgress = null,
        CancellationToken ct = default)
    {
        SelectedSlot = slot1Based;
        SlotUploaded = false;

        // Capture mode and active slot before any state mutation so cancellation can restore cleanly.
        _previousMode = await Client.GetDeviceModeAsync(ct);
        _previousSlot = await Client.GetActiveSlotAsync(ct);

        var existingSlot = slots.FirstOrDefault(s => s.Index == slot1Based);
        var needsUpload = existingSlot is null || !ChameleonClient.SlotHoldsCard(existingSlot, Card);

        _slotChanged = _previousSlot != slot1Based;
        await Client.SetActiveSlotAsync(slot1Based, ct);

        if (!needsUpload)
        {
            try
            {
                var identity = await Client.GetHf14aEmulatorIdentityAsync(ct);
                if (identity.Uid.Length > 0
                    && (!identity.Uid.AsSpan().SequenceEqual(Card.Uid) || identity.Sak != Card.Sak))
                    needsUpload = true;
            }
            catch (ChameleonException)
            {
                // Ignore unsupported/empty anti-collision query when SlotHoldsCard already matched.
            }
        }

        if (needsUpload)
        {
            _slotChanged = true;
            _modeChanged = true;
            await Client.LoadCardToSlotAsync(Card, slot1Based, uploadProgress, ct);
            SlotUploaded = true;
            await Client.SetActiveSlotAsync(slot1Based, ct);
        }

        await EnterDetectionEmulationAsync(ct);
    }

    /// <summary>Re-enters detection emulation on <see cref="SelectedSlot"/> when collecting additional nonces.</summary>
    public async Task ResumeEmulationAsync(CancellationToken ct = default)
    {
        if (SelectedSlot <= 0)
            throw new InvalidOperationException("Slot has not been prepared.");

        _previousMode = await Client.GetDeviceModeAsync(ct);
        _previousSlot = await Client.GetActiveSlotAsync(ct);

        _slotChanged = _previousSlot != SelectedSlot;
        await Client.SetActiveSlotAsync(SelectedSlot, ct);

        await EnterDetectionEmulationAsync(ct);
    }

    private async Task EnterDetectionEmulationAsync(CancellationToken ct)
    {
        _originalConfig = await Client.GetMf1EmulatorConfigAsync(ct);

        _modeChanged = true;
        await Client.SetDeviceModeAsync(DeviceMode.Tag, ct);

        // Record intent before sending: cancellation can arrive after the device applied a command.
        _emulationModified = true;
        await Client.SetMf1WriteModeAsync(EmulatorWriteMode.Denied, ct);
        await Client.SetMf1DetectionEnableAsync(false, ct);
        await Client.SetMf1DetectionEnableAsync(true, ct);
        _lastRawLogCount = 0;
    }

    /// <summary>
    /// Polls device detection logs and merges matching classic authentications into <see cref="CapturedLogs"/>.
    /// Returns true if new distinct exchanges were added.
    /// </summary>
    public async Task<bool> PollLogsAsync(CancellationToken ct = default)
    {
        var count = await Client.GetMf1DetectionCountAsync(ct);
        if (count == 0 && _lastRawLogCount == 0)
            return false;
        if (count == _lastRawLogCount)
            return false;

        var logs = await Client.GetAllMf1DetectionLogsAsync(ct);
        _lastRawLogCount = count;

        var maxBlock = Card.Tag.MifareClassicBlocks();
        var uidTail = Card.Uid.Length >= 4 ? Card.Uid.AsSpan(Card.Uid.Length - 4) : Card.Uid.AsSpan();
        var added = false;

        foreach (var log in logs)
        {
            if (log.IsNested || log.Block >= maxBlock || !log.Uid.AsSpan().SequenceEqual(uidTail))
                continue;

            var key = (log.Block, log.KeyType, log.UidHex, log.NtHex, log.NrHex, log.ArHex);
            if (_seen.Add(key))
            {
                _capturedLogs.Add(log);
                added = true;
            }
        }

        return added;
    }

    /// <summary>
    /// Restores emulator write/detection settings, active slot, and device mode. Idempotent across multiple calls.
    /// </summary>
    public async Task<bool> RestoreAsync()
    {
        var origConfig = _originalConfig;
        var restoreEmulation = _emulationModified && origConfig is not null;
        var restoreSlot = _slotChanged;
        var restoreMode = _modeChanged;
        if (!restoreEmulation && !restoreSlot && !restoreMode)
            return true;

        _emulationModified = false;
        _slotChanged = false;
        _modeChanged = false;

        try
        {
            await Client.WithSlotLockAsync(async () =>
            {
                if (restoreEmulation && origConfig is not null)
                {
                    await Client.SetActiveSlotAsync(SelectedSlot);
                    await Client.SetMf1WriteModeAsync(origConfig.WriteMode);
                    await Client.SetMf1DetectionEnableAsync(origConfig.Detection);
                }

                if (restoreSlot)
                    await Client.SetActiveSlotAsync(_previousSlot);

                if (restoreMode)
                    await Client.SetDeviceModeAsync(_previousMode);
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Groups captured logs by block and key type in sector order.</summary>
    public static IReadOnlyList<Mfkey32NonceGroup> SummarizeLogs(IReadOnlyList<DetectionLog> logs)
    {
        if (logs.Count == 0)
            return Array.Empty<Mfkey32NonceGroup>();

        return logs
            .GroupBy(l => (l.Block, l.KeyType))
            .Select(g => new Mfkey32NonceGroup(
                MifareClassic.SectorOfBlock(g.Key.Block),
                g.Key.Block,
                g.Key.KeyType,
                g.Select(x => (x.NtHex, x.NrHex, x.ArHex)).Distinct().Count(),
                g.Count()))
            .OrderBy(x => x.Sector)
            .ThenBy(x => x.Block)
            .ThenBy(x => x.KeyType)
            .ToList();
    }

    /// <summary>True when at least one (Block, KeyType, Uid) group has at least two distinct exchanges.</summary>
    public static bool HasRecoverablePair(IReadOnlyList<DetectionLog> logs)
    {
        return logs
            .GroupBy(l => (l.Block, l.KeyType, l.UidHex))
            .Any(g => g.Select(x => (x.NtHex, x.NrHex, x.ArHex)).Distinct().Count() >= 2);
    }

    /// <summary>Waits until <paramref name="uid"/> is presented on the RF reader antenna.</summary>
    public static async Task WaitForCardAsync(
        ChameleonClient client,
        byte[] uid,
        CancellationToken ct,
        TimeSpan? pollInterval = null)
    {
        var delay = pollInterval ?? TimeSpan.FromMilliseconds(350);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var tags = await client.Hf14aScanAsync(ct);
                if (tags.Count > 0 && tags[0].Uid.AsSpan().SequenceEqual(uid))
                    return;
            }
            catch (ChameleonException ex) when (ex.Status == Status.HfTagNo)
            {
            }

            await Task.Delay(delay, ct);
        }
    }
}
