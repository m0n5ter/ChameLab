using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.Transport;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

public class SlotAutoSaveTests
{
    [Fact]
    public async Task DebounceWritesWithoutAnExplicitSave()
    {
        var transport = new WriteTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = Editor(new ChameleonClient(connection), () => applied.TrySetResult());
        editor.AutoSaveDelay = TimeSpan.FromMilliseconds(20);
        editor.IsSlotEnabled = true;
        await applied.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(editor.HasPendingChanges);
        Assert.Single(transport.Requests, r => r.Command == Command.SlotDataConfigSave);
        editor.Abandon();
    }

    [Fact]
    public async Task DebounceCoalescesRapidEditsAndCloseFlushesImmediately()
    {
        var transport = new WriteTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var editor = Editor(new ChameleonClient(connection));
        editor.AutoSaveDelay = TimeSpan.FromHours(1);
        editor.IsSlotEnabled = true;
        editor.IsSlotEnabled = false;
        editor.IsSlotEnabled = true;
        Assert.Empty(transport.Requests);
        Assert.True(await editor.CloseAsync());
        Assert.Single(transport.Requests, r => r.Command == Command.SlotDataConfigSave);
        Assert.Single(transport.Requests, r => r.Command == Command.SetSlotEnable);
        Assert.False(editor.HasPendingChanges);
    }

    [Fact]
    public async Task EditsDuringWriteStayPendingAndStateReadsWaitForTheWholeTransaction()
    {
        var transport = new WriteTransport { BlockFirstEnable = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var editor = Editor(client);
        editor.IsSlotEnabled = true;
        var first = editor.FlushAsync();
        await transport.EnableStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(editor.IsApplying);
        Assert.False(editor.IsBusy);
        Assert.False(editor.HasActivity);
        editor.IsSlotEnabled = false;
        var stateRead = client.GetDeviceStateAsync();
        var second = editor.FlushAsync();
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.DeviceState);
        Assert.False(await connection.TryRunWhenIdleAsync(() => throw new InvalidOperationException()));
        transport.ReleaseEnable.TrySetResult();
        Assert.True(await first);
        Assert.True(await second);
        await stateRead;
        var requests = transport.Requests.ToArray();
        var stateIndex = Array.FindIndex(requests, r => r.Command == Command.DeviceState);
        Assert.True(Array.FindIndex(requests, r => r.Command == Command.SlotDataConfigSave) < stateIndex);
        Assert.Equal(new byte[] { 1, 0 }, requests.Where(r => r.Command == Command.SetSlotEnable).Select(r => r.Data[2]));
        Assert.Equal(2, requests.Count(r => r.Command == Command.SlotDataConfigSave));
        Assert.False(editor.HasPendingChanges);
        editor.Abandon();
    }

    [Fact]
    public void ClearingAnInitiallyEmptySideWhileUploadIsInFlightSurvivesAcknowledgement()
    {
        var side = new SlotSideViewModel(TagSenseType.Lf, new SlotInfo { Index = 1 },
            new CardLibrary(new MemoryKeyValueStore()), false, () => { }, _ => { }, _ => Task.CompletedTask, _ => { });
        var card = new CardSave { Tag = TagSpecificType.Em410x, Uid = [1, 2, 3, 4, 5], Name = "First" };
        side.Pick(card);
        var state = side.CaptureWrite();
        card.Uid[0] = 9;
        Assert.Equal(1, state.Card!.Uid[0]);
        side.ClearCommand.Execute(null);
        side.AcknowledgeWrite(state);
        Assert.False(side.HasCard);
        Assert.True(side.IsDirty);
        Assert.True(side.CaptureWrite().Cleared);
    }

    [Fact]
    public void AcknowledgedColorSurvivesAContentRefresh()
    {
        var side = new SlotSideViewModel(TagSenseType.Lf,
            new SlotInfo { Index = 1, LfType = TagSpecificType.Em410x },
            new CardLibrary(new MemoryKeyValueStore()), true, () => { }, _ => { }, _ => Task.CompletedTask, _ => { });
        side.ColorMode = SlotColorMode.Custom;
        side.CustomColor = "#FF4000";
        side.AcknowledgeWrite(side.CaptureWrite());
        side.CardRead(new CardSave { Tag = TagSpecificType.Em410x, Uid = [1, 2, 3, 4, 5] });
        Assert.Equal("#FF4000", side.EffectiveColor);
        Assert.False(side.IsDirty);
    }

    [Fact]
    public void LiveSnapshotKeepsTheEditorAndUnchangedLfRowsWithoutSchedulingWrites()
    {
        var device = new DeviceService([]);
        var library = new CardLibrary(new MemoryKeyValueStore());
        var info = new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024, LfType = TagSpecificType.Em410x };
        var editor = new SlotEditorViewModel(device, library, info, () => { }, _ => { });
        var snapshot = new SlotEditorViewModel(device, library,
            new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024, LfType = TagSpecificType.Em410x, LfEnabled = true },
            () => { }, _ => { });
        var row = Assert.Single(editor.LfCards.Cards);
        var hf = editor.Hf;
        var version = editor.EditVersion;
        Assert.True(editor.TryApplyLiveSnapshot(snapshot, version));
        Assert.True(editor.IsSlotEnabled);
        Assert.Same(hf, editor.Hf);
        Assert.Same(row, Assert.Single(editor.LfCards.Cards));
        Assert.False(editor.HasPendingChanges);
        Assert.Equal(version, editor.EditVersion);
        Assert.False(editor.HasActivity);
        Assert.False(editor.IsBusy);
        editor.Abandon();
        snapshot.Abandon();
    }

    [Fact]
    public void LiveSnapshotCannotOverwriteEditsEvenAfterTheyAreReverted()
    {
        var device = new DeviceService([]);
        var library = new CardLibrary(new MemoryKeyValueStore());
        var info = new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024 };
        var editor = new SlotEditorViewModel(device, library, info, () => { }, _ => { });
        var snapshot = new SlotEditorViewModel(device, library, info, () => { }, _ => { });
        var version = editor.EditVersion;
        editor.Gen1a = true;
        editor.Gen1a = false;
        Assert.False(editor.HasPendingChanges);
        Assert.False(editor.TryApplyLiveSnapshot(snapshot, version));
        editor.Abandon();
        snapshot.Abandon();
    }

    [Fact]
    public async Task SlotTransactionsAreReentrantWithinConsoleExclusiveUse()
    {
        await using var connection = new ChameleonConnection(new WriteTransport());
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        await connection.RunExclusiveAsync(() => client.WithSlotLockAsync(() =>
            client.WithSlotLockAsync(() => client.GetActiveSlotAsync()))).WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static SlotEditorViewModel Editor(ChameleonClient client, Action? changed = null)
    {
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        return new SlotEditorViewModel(device, new CardLibrary(new MemoryKeyValueStore()),
            new SlotInfo { Index = 3, LfType = TagSpecificType.Em410x }, changed ?? (() => { }), _ => { })
        {
            PostToUi = action => action(),
            AutoSaveDelay = TimeSpan.FromHours(1),
        };
    }

    private sealed class WriteTransport : ITransport
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly FrameParser _parser = new();
        private int _enables;
        public ConcurrentQueue<ChameleonFrame> Requests { get; } = new();
        public bool BlockFirstEnable { get; init; }
        public TaskCompletionSource EnableStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEnable { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TransportKind Kind => TransportKind.Serial;
        public string DisplayName => "Automatic slot writer";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            foreach (var request in _parser.Push(data))
            {
                Requests.Enqueue(request);
                if (request.Command == Command.SetSlotEnable && ++_enables == 1 && BlockFirstEnable)
                {
                    EnableStarted.TrySetResult();
                    await ReleaseEnable.Task.WaitAsync(ct);
                }
                var payload = request.Command switch
                {
                    Command.GetActiveSlot => new byte[] { 2 },
                    Command.DeviceState => new byte[41],
                    _ => [],
                };
                if (request.Command == Command.DeviceState) payload[0] = 1;
                _incoming.Writer.TryWrite(FrameCodec.Encode(request.Command, payload, (ushort)Status.Success));
            }
        }
        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var reply = await _incoming.Reader.ReadAsync(ct);
            reply.CopyTo(buffer);
            return reply.Length;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
