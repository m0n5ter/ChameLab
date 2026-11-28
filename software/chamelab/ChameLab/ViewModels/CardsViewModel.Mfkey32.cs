using System;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Localization;
using ChameLab.Models;
using ReactiveUI;

namespace ChameLab.ViewModels;

public sealed partial class CardsViewModel
{
    public Mfkey32DialogViewModel Mfkey32 { get; private set; } = null!;

    public ICommand Mfkey32Command { get; }

    public bool IsMfkey32Done => false;
    public bool IsMfkey32Progress => false;
    public string? Mfkey32FoundKey => null;
    public bool ShowMfkey32FoundKey => false;
    public string? Mfkey32CaptureText => null;
    public bool ShowMfkey32CaptureCount => false;

    public string DumpStopLabel => Strings.Common_Stop;
    public string DumpStopTip => Strings.Cards_StopKeepMemory;

    public bool CanRunMfkey32 => Mfkey32UnavailableReason is null;
    public string Mfkey32Tip => Mfkey32UnavailableReason ?? Strings.Cards_Mfkey32Tip;

    private string? Mfkey32UnavailableReason
    {
        get
        {
            if (!IsConnected) return Strings.Common_ConnectFirst;
            if (IsBusy) return Strings.Common_WaitForOperation;
            if (Form is not { IsMifareClassic: true } form) return Strings.Cards_Mfkey32NeedsClassic;
            try
            {
                form.Build();
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }
    }

    private void RaiseMfkey32Availability()
    {
        WriteRecovery.Refresh();
        Mfkey32?.RefreshAvailability();
        this.RaisePropertyChanged(nameof(CanRunMfkey32));
        this.RaisePropertyChanged(nameof(Mfkey32Tip));
    }

    private Task OpenMfkey32Async()
    {
        if (Form is not { IsMifareClassic: true } form) return Task.CompletedTask;
        CardSave card;
        try
        {
            card = form.Build();
        }
        catch (Exception ex)
        {
            ReportError(ex.Message);
            return Task.CompletedTask;
        }

        return Mfkey32.OpenAsync(card);
    }

    private Task StartAutoFromMfkey32Async(CardSave card)
    {
        _classicDump ??= card.ToMifareDump();
        if (DumpSectors.Count == 0) ResetDumpSectors(_classicDump.BlockCount);
        UpdateRecoveryMethods();
        return RecoverKeysCoreAsync(
            method: null,
            dictionary: Array.Empty<byte[]>(),
            useKnownUidKeys: true);
    }

    public override async Task OnDeactivatedAsync()
    {
        await ContinuousScan.StopAsync();
        await Mfkey32.CloseAsync();
        WriteRecovery.Cancel();
        if (WriteRecovery.RunningTask is { IsCompleted: false } recovery) await recovery;
        CancelWrite();
        await _writeTask;
    }
}
