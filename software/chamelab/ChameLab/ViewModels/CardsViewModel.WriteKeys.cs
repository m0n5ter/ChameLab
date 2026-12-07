using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

public sealed partial class CardsViewModel
{
    public MifareKeySearchSettingsViewModel KeySearchSettings => MifareKeySearchSettingsViewModel.Shared;
    private int _writeVersion;

    public bool IsWriteSuccessful
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            MifareWrite.IsWriteSuccessful = value;
            this.RaisePropertyChanged(nameof(CanChangeWriteOptions));
        }
    }

    public bool CanChangeWriteOptions => !IsBusy && !MifareWrite.HasSession && !IsWriteSuccessful;
    public bool ShowWriteSectors => IsMifareWrite;
    public bool ShowRecoveryTools => CanDump && (ShowDumpActions || IsDumpRunning);
    public bool ShowWriteProgress => false;
    public bool ShowMfkey32 => IsCardOpen || _cardPrng is not null;
    public bool HasRequiredWriteKeys => !IsGen2Write || MifareWrite.HasRequiredWriteKeys;
    public string? WriteKeyHint => IsMifareWrite ? MifareWrite.WriteKeyHint : null;
    public string TryKeysLabel => IsUltralightDump ? Strings.Common_Read : Strings.Common_TryKeys;
    public string TryKeysTip => IsUltralightDump
        ? Strings.Cards_ReadEveryPage
        : Strings.Cards_ReadMissingBlocks;
    public string RecoverySectorHint => Strings.Cards_RecoverySectorHint;
    public string? RecoveryIdentity => null;
    public int RecoverySelectedSector
    {
        get => Form?.SelectedSector ?? 0;
        set { if (Form is { } form) form.SelectedSector = value; }
    }

    private void RaiseWriteKeyAvailability()
    {
        this.RaisePropertyChanged(nameof(HasRequiredWriteKeys));
        this.RaisePropertyChanged(nameof(WriteKeyHint));
    }

    private void ResetWriteRecovery()
    {
        ClearWriteSession();
        WriteRecovery.SetGeneration(SelectedGeneration);
        RefreshWritePreview();
    }

    private void ClearWriteSession()
    {
        _writeVersion++;
        MifareWrite.InvalidateSession();
        IsWriteSuccessful = false;
        this.RaisePropertyChanged(nameof(CanChangeWriteOptions));
        RaiseWriteKeyAvailability();
    }

    // Starts a fresh write with the same options. A Gen2 target needs its own keys recovered first,
    // unless the previous target used the factory key everywhere: then the next one is assumed to as well.
    private async Task WriteAnotherAsync()
    {
        if (IsMifareWrite)
        {
            MifareWrite.PrepareWriteAnother();
            IsWriteSuccessful = false;
            WriteBlockStates = Array.Empty<MifareBlockState>();
            WriteProgressText = null;
            ClearMessages();
            if (HasRequiredWriteKeys) await WriteAsync();
            return;
        }
        ResetWriteRecovery();
        RaiseWriteKeyAvailability();
        WriteBlockStates = Array.Empty<MifareBlockState>();
        WriteProgressText = null;
        ClearMessages();
        if (HasRequiredWriteKeys) await WriteAsync();
    }

    private bool IncludeWriteBlock0 => SelectedGeneration != MagicGeneration.Gen2 || WriteGen2Block0;

    private void RefreshWritePreview()
    {
        if (!IsWriteOpen || !IsMifareWrite) return;
        try
        {
            if (ActionCard() is { } card) WriteRecovery.PreviewWrite(card.Tag, MifareWrite.BuildMifareWriteDump(card), IncludeWriteBlock0);
        }
        catch (FormatException)
        {
            if (ActionTag is { } tag) WriteRecovery.PreviewWrite(tag, writeBlock0: IncludeWriteBlock0);
        }
    }

    private CardSave ResolveRecoveryTargetCard(MifareDump target) =>
        ResolveRecoveryTargetCardAsync(target).GetAwaiter().GetResult();

    private async Task<CardSave> ResolveRecoveryTargetCardAsync(MifareDump target)
    {
        var expectedTag = MifareClassic.ToSlotTagType(target.Type);
        if (_library.IsReady)
        {
            var summaries = await _library.GetAllSummariesAsync().ConfigureAwait(false);
            foreach (var s in summaries)
            {
                if (s.Tag != expectedTag || !s.Uid.AsSpan().SequenceEqual(target.Uid)) continue;
                var card = await _library.GetCardAsync(s.Id).ConfigureAwait(false);
                if (card is not null && Mfkey32Wizard.FindSlot(_slotInfos, card) is not null)
                    return card;
            }
        }
        return CardFormats.FromMifareDump(target);
    }

    private IReadOnlyList<byte[]> SourceWriteKeys()
    {
        try
        {
            if (ActionCard() is not { } card || !card.Tag.IsMifareClassic()) return Array.Empty<byte[]>();
            var dump = card.ToMifareDump();
            return dump.KeyA.Concat(dump.KeyB).OfType<byte[]>()
                .Concat(Enumerable.Range(0, dump.SectorCount).SelectMany(dump.TrailerKeys))
                .DistinctBy(Convert.ToHexString).ToArray();
        }
        catch (FormatException) { return Array.Empty<byte[]>(); }
    }
}
