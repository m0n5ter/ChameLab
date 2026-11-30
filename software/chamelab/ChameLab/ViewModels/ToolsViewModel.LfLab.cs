using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

public sealed record LfDemodulatorOption(LfDemodulatorKind Value, string Label);

public sealed record LfIntOption(int Value, string Label);

public sealed record LfPhaseChip(int Phase, string Label, bool IsSelected, bool HasMatch)
{
    public ICommand? SelectCommand { get; init; }
}

public sealed class LfProbeResultItem(string title, string detail, bool hasMatch, LfLabPresetMatch preset) : ReactiveObject
{
    public string Title { get; } = title;
    public string Detail { get; } = detail;
    public bool HasMatch { get; } = hasMatch;
    public LfLabPresetMatch Preset { get; } = preset;
    public ICommand? ApplyCommand { get; init; }
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => this.RaiseAndSetIfChanged(ref _isSelected, value);
    }
}

public sealed partial class ToolsViewModel
{
    private LfDemodulatorKind _labDemodulator = LfDemodulatorKind.Manchester;
    private int _labSettleSamples = LfSniff.SettleSamples;
    private int _labMedianWindow = 1;
    private bool _labDcBlock;
    private bool _labSpikeClip;
    private int _labHysteresis;
    private int _labMinPulse;
    private bool _labAutoThreshold = true;
    private int _labManualThreshold = 128;
    private bool _labAutoPhase = true;
    private bool _applyingLabSettings;
    private int _labManualPhase;

    private LfFilteredCapture? _filtered;
    private LfDemodulationResult? _labResult;
    private IReadOnlyList<LfPhaseChip> _labTopPhases = [];
    private IReadOnlyList<LfProbeResultItem> _labProbeResults = [];

    public IReadOnlyList<LfDemodulatorOption> LabDemodulators { get; } =
    [
        new(LfDemodulatorKind.Manchester, "Manchester"),
        new(LfDemodulatorKind.Diphase, "Diphase / Biphase"),
        new(LfDemodulatorKind.AskNrz, "ASK / NRZ"),
        new(LfDemodulatorKind.Fsk2a, "FSK2a (fc/8, fc/10)"),
        new(LfDemodulatorKind.Psk1, "PSK1 (fc/2)"),
    ];

    public IReadOnlyList<int> LabSettleOptions => new[] { 0, 100, 200, 400, 800, _labSettleSamples }.Distinct().Order().ToArray();

    public IReadOnlyList<LfIntOption> LabMedianOptions => LfSniffLab.MedianWindows.Append(_labMedianWindow).Distinct().Order()
        .Select(v => new LfIntOption(v, v == 1 ? Strings.Tools_LabOff : $"{v}")).ToArray();

    public IReadOnlyList<LfIntOption> LabHysteresisOptions => LfSniffLab.HysteresisOptions.Append(_labHysteresis).Distinct().Order()
        .Select(v => new LfIntOption(v, v == 0 ? Strings.Tools_LabOff : $"{v}%")).ToArray();

    public IReadOnlyList<LfIntOption> LabMinPulseOptions => LfSniffLab.MinPulseOptions.Append(_labMinPulse).Distinct().Order()
        .Select(v => new LfIntOption(v, v == 0 ? Strings.Tools_LabOff : $"{v}")).ToArray();

    public ICommand AutoProbeCommand { get; private set; } = null!;
    public ICommand ResetLabCommand { get; private set; } = null!;

    private void InitLfLab(CardLibrary cards)
    {
        _lfCards = cards;
        var hasCapture = this.WhenAnyValue(x => x.HasCapture);
        SaveLabSessionCommand = ReactiveCommand.CreateFromTask(SaveLabSessionAsync, this.WhenAnyValue(x => x.HasCapture, x => x.IsLabAnalyzing, (has, busy) => has && !busy));
        RecoverLabRepeatsCommand = ReactiveCommand.Create(RecoverLabRepeats, this.WhenAnyValue(x => x.HasBits, x => x.IsLabAnalyzing, (has, busy) => has && !busy));
        CancelLabAnalysisCommand = ReactiveCommand.Create(CancelLabAnalysis);
        ClearLabSelectionCommand = ReactiveCommand.Create(() => { LabAnalyzeSelection = false; LabSelectionStart = LabSelectionEnd = -1; });
        AutoProbeCommand = ReactiveCommand.Create(RunAutoProbeAndApplyBest, hasCapture);
        ResetLabCommand = ReactiveCommand.Create(ResetLabFilters, hasCapture);
    }

    public LfDemodulatorOption SelectedLabDemodulator
    {
        get => LabDemodulators.First(d => d.Value == _labDemodulator);
        set
        {
            if (_applyingLabSettings) return;
            if (value is null || value.Value == _labDemodulator) return;
            _labDemodulator = value.Value;
            this.RaisePropertyChanged();
            ClampManualPhase();
            this.RaisePropertyChanged(nameof(LabUsesThreshold));
            this.RaisePropertyChanged(nameof(LabDecisionLabel));
            Redecode();
        }
    }

    public int LabSettleSamples
    {
        get => _labSettleSamples;
        set
        {
            if (_applyingLabSettings) return;
            if (value == _labSettleSamples) return;
            this.RaiseAndSetIfChanged(ref _labSettleSamples, value);
            RefilterAndDecode();
        }
    }

    public LfIntOption SelectedLabMedian
    {
        get => LabMedianOptions.First(m => m.Value == _labMedianWindow);
        set
        {
            if (_applyingLabSettings) return;
            if (value is null || value.Value == _labMedianWindow) return;
            _labMedianWindow = value.Value;
            this.RaisePropertyChanged();
            RefilterAndDecode();
        }
    }

    public bool LabDcBlock
    {
        get => _labDcBlock;
        set
        {
            if (_applyingLabSettings) return;
            if (value == _labDcBlock) return;
            this.RaiseAndSetIfChanged(ref _labDcBlock, value);
            RefilterAndDecode();
        }
    }

    public bool LabSpikeClip
    {
        get => _labSpikeClip;
        set
        {
            if (_applyingLabSettings) return;
            if (value == _labSpikeClip) return;
            this.RaiseAndSetIfChanged(ref _labSpikeClip, value);
            RefilterAndDecode();
        }
    }

    public LfIntOption SelectedLabHysteresis
    {
        get => LabHysteresisOptions.First(h => h.Value == _labHysteresis);
        set
        {
            if (_applyingLabSettings) return;
            if (value is null || value.Value == _labHysteresis) return;
            _labHysteresis = value.Value;
            this.RaisePropertyChanged();
            RefilterAndDecode();
        }
    }

    public LfIntOption SelectedLabMinPulse
    {
        get => LabMinPulseOptions.First(p => p.Value == _labMinPulse);
        set
        {
            if (_applyingLabSettings) return;
            if (value is null || value.Value == _labMinPulse) return;
            _labMinPulse = value.Value;
            this.RaisePropertyChanged();
            RefilterAndDecode();
        }
    }

    public bool LabAutoThreshold
    {
        get => _labAutoThreshold;
        set
        {
            if (_applyingLabSettings) return;
            if (value == _labAutoThreshold) return;
            this.RaiseAndSetIfChanged(ref _labAutoThreshold, value);
            if (!value && _filtered is { } f)
            {
                _labManualThreshold = f.Threshold;
                this.RaisePropertyChanged(nameof(LabManualThreshold));
            }
            RefilterAndDecode();
        }
    }

    public int LabManualThreshold
    {
        get => _labManualThreshold;
        set
        {
            if (_applyingLabSettings) return;
            var clamped = Math.Clamp(value, 0, 255);
            if (clamped == _labManualThreshold) return;
            this.RaiseAndSetIfChanged(ref _labManualThreshold, clamped);
            if (!_labAutoThreshold) RefilterAndDecode();
        }
    }

    public bool LabAutoPhase
    {
        get => _labAutoPhase;
        set
        {
            if (_applyingLabSettings) return;
            if (value == _labAutoPhase) return;
            this.RaiseAndSetIfChanged(ref _labAutoPhase, value);
            if (!value && _labResult is { } r)
            {
                _labManualPhase = Math.Clamp(r.Phase, 0, Math.Max(0, _clockDivisor - 1));
                this.RaisePropertyChanged(nameof(LabManualPhase));
            }
            Redecode();
        }
    }

    public int LabManualPhase
    {
        get => _labManualPhase;
        set
        {
            if (_applyingLabSettings) return;
            var clamped = Math.Clamp(value, 0, Math.Max(0, _clockDivisor - 1));
            if (clamped == _labManualPhase) return;
            this.RaiseAndSetIfChanged(ref _labManualPhase, clamped);
            if (!_labAutoPhase) Redecode();
        }
    }

    public int LabMaxPhase => Math.Max(0, _clockDivisor - 1);

    public byte[]? DisplaySamples => _filtered?.Samples ?? _samples;
    public int DisplayThreshold => _filtered?.Threshold ?? _summary?.Threshold ?? 0;
    public int DisplayGapThreshold => _filtered?.GapThreshold ?? _summary?.GapThreshold ?? 0;

    public string DisplayThresholdLegend => string.Format(Strings.Tools_DecodeThreshold, DisplayThreshold);
    public string DisplayGapLegend => string.Format(Strings.Tools_GapThreshold, DisplayGapThreshold);

    public string HysteresisRangeText => LabUsesThreshold && _filtered is { } f && _labHysteresis > 0
        ? string.Format(Strings.Tools_LabHysteresisRange, f.LowThreshold, f.HighThreshold)
        : "";

    public IReadOnlyList<LfPhaseChip> LabTopPhases => _labTopPhases;
    public bool HasLabTopPhases => _labTopPhases.Count > 0;

    public IReadOnlyList<LfMatchItem> LabMatches => _labMatches;
    public bool HasLabMatches => LabMatches.Count > 0;
    public bool NoLabMatches => HasCapture && !HasLabMatches;

    public IReadOnlyList<LfProbeResultItem> LabProbeResults => _labProbeResults;
    public bool HasLabProbeResults => _labProbeResults.Count > 0;

    private LfFilterOptions CurrentFilterOptions() => new(
        SettleSamples: _labSettleSamples,
        MedianWindow: _labMedianWindow,
        DcBlock: _labDcBlock,
        SpikeClip: _labSpikeClip,
        HysteresisPercent: _labHysteresis,
        MinPulseSamples: _labMinPulse,
        ThresholdOverride: _labAutoThreshold ? null : _labManualThreshold);

    private void OnCaptureLoaded()
    {
        if (!HasCapture) _labProbeResults = [];
        _filtered = null;
        RaiseLabDisplay();
        _labSelectionStart = _labSelectionEnd = -1;
        _labAnalyzeSelection = false;
        _labRestoreConsensus = false;
        _labViewStart = 0;
        LabViewPadding = 0;
        this.RaisePropertyChanged(nameof(LabSelectionStart));
        this.RaisePropertyChanged(nameof(LabSelectionEnd));
        this.RaisePropertyChanged(nameof(LabAnalyzeSelection));
        this.RaisePropertyChanged(nameof(LabSelectionText));
        this.RaisePropertyChanged(nameof(HasLabSelection));
        this.RaisePropertyChanged(nameof(LabViewStart));
        this.RaisePropertyChanged(nameof(LabProbeResults));
        this.RaisePropertyChanged(nameof(HasLabProbeResults));
        ScheduleLabAnalysis(probe: true);
    }

    private void RefilterAndDecode() => ScheduleLabAnalysis();

    private void ClampManualPhase()
    {
        this.RaisePropertyChanged(nameof(LabMaxPhase));
        if (_labManualPhase > LabMaxPhase)
        {
            _labManualPhase = LabMaxPhase;
            this.RaisePropertyChanged(nameof(LabManualPhase));
        }
    }

    private void RunAutoProbeAndApplyBest()
    {
        if (IsLabAnalyzing) CancelLabAnalysis();
        else ScheduleLabAnalysis(probe: true);
    }

    private void BuildProbeItems(IReadOnlyList<LfLabPresetMatch> probes)
    {
        _labProbeResults = probes.Take(6).Select(p =>
        {
            var demodLabel = LabDemodulators.First(d => d.Value == p.Kind).Label;
            var title = p.Result.Matches.Count > 0
                ? string.Join(" · ", p.Result.Matches.Select(m => $"{m.Protocol}: {m.Summary}"))
                : demodLabel;
            var detail = string.Format(Strings.Tools_LabPresetSummary, demodLabel, p.ClockDivisor,
                Math.Max(0, p.Phase), p.Result.Errors) + (p.Result.UsesEdgeTiming ? " · " + Strings.Tools_LabEdgeTiming : "");
            return new LfProbeResultItem(title, detail, p.Result.Matches.Count > 0, p)
            {
                ApplyCommand = ReactiveCommand.Create(() => ApplyPreset(p, runRedecode: true)),
            };
        }).ToList();
        this.RaisePropertyChanged(nameof(LabProbeResults));
        this.RaisePropertyChanged(nameof(HasLabProbeResults));
    }

    // Update the existing tiles in place so focus and scrolling survive a preset change.
    private void UpdateLabPresetSelection()
    {
        var filters = CurrentFilterOptions();
        foreach (var item in _labProbeResults)
        {
            var preset = item.Preset;
            item.IsSelected = preset.Kind == _labDemodulator && preset.ClockDivisor == _clockDivisor
                && preset.Invert == _invert && preset.Filters == filters
                && (preset.Result.UsesEdgeTiming || preset.Phase == _labManualPhase);
        }
    }

    private void ApplyPreset(LfLabPresetMatch preset, bool runRedecode)
    {
        _applyingLabSettings = true;
        try
        {
            _labDemodulator = preset.Kind;
            _clockDivisor = preset.ClockDivisor;
            _invert = preset.Invert;
            _labAutoPhase = true;
            _labManualPhase = Math.Clamp(preset.Phase, 0, Math.Max(0, _clockDivisor - 1));

            _labSettleSamples = preset.Filters.SettleSamples;
            _labMedianWindow = preset.Filters.MedianWindow;
            _labDcBlock = preset.Filters.DcBlock;
            _labSpikeClip = preset.Filters.SpikeClip;
            _labHysteresis = preset.Filters.HysteresisPercent;
            _labMinPulse = preset.Filters.MinPulseSamples;
            _labAutoThreshold = preset.Filters.ThresholdOverride is null;
            if (preset.Filters.ThresholdOverride is { } th) _labManualThreshold = th;

            foreach (var property in new[] { nameof(LabSettleOptions), nameof(LabMedianOptions), nameof(LabHysteresisOptions), nameof(LabMinPulseOptions), nameof(ClockDivisors) })
                this.RaisePropertyChanged(property);
            this.RaisePropertyChanged(nameof(SelectedLabDemodulator));
            this.RaisePropertyChanged(nameof(ClockDivisor));
            this.RaisePropertyChanged(nameof(Invert));
            this.RaisePropertyChanged(nameof(LabAutoPhase));
            this.RaisePropertyChanged(nameof(LabManualPhase));
            this.RaisePropertyChanged(nameof(LabMaxPhase));
            this.RaisePropertyChanged(nameof(LabSettleSamples));
            this.RaisePropertyChanged(nameof(SelectedLabMedian));
            this.RaisePropertyChanged(nameof(LabDcBlock));
            this.RaisePropertyChanged(nameof(LabSpikeClip));
            this.RaisePropertyChanged(nameof(SelectedLabHysteresis));
            this.RaisePropertyChanged(nameof(SelectedLabMinPulse));
            this.RaisePropertyChanged(nameof(LabAutoThreshold));
            this.RaisePropertyChanged(nameof(LabManualThreshold));

            this.RaisePropertyChanged(nameof(LabUsesThreshold));
            this.RaisePropertyChanged(nameof(LabDecisionLabel));
        }
        finally { _applyingLabSettings = false; }
        UpdateLabPresetSelection();
        if (runRedecode) RefilterAndDecode();
    }

    private void ResetLabFilters()
    {
        _applyingLabSettings = true;
        try
        {
            _labSettleSamples = LfSniff.SettleSamples;
            _labMedianWindow = 1;
            _labDcBlock = _labDemodulator is LfDemodulatorKind.Fsk2a or LfDemodulatorKind.Psk1;
            _labSpikeClip = false;
            _labHysteresis = 0;
            _labMinPulse = 0;
            _labAutoThreshold = true;
            _labAutoPhase = true;
            _invert = false;

            this.RaisePropertyChanged(nameof(LabSettleSamples));
            this.RaisePropertyChanged(nameof(SelectedLabMedian));
            this.RaisePropertyChanged(nameof(LabDcBlock));
            this.RaisePropertyChanged(nameof(LabSpikeClip));
            this.RaisePropertyChanged(nameof(SelectedLabHysteresis));
            this.RaisePropertyChanged(nameof(SelectedLabMinPulse));
            this.RaisePropertyChanged(nameof(LabAutoThreshold));
            this.RaisePropertyChanged(nameof(LabAutoPhase));
            this.RaisePropertyChanged(nameof(Invert));
        }
        finally { _applyingLabSettings = false; }
        RefilterAndDecode();
    }

}
