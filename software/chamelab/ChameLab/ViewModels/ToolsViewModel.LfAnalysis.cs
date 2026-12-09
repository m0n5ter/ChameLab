using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

public sealed record LfMatchItem(string Protocol, string Summary, string Hex, string Evidence,
    bool CanSave, ICommand LocateCommand, ICommand SaveCommand)
{
    public string Detail => $"{Summary} · {Evidence}";
}

public sealed partial class ToolsViewModel
{
    private CardLibrary _lfCards = null!;
    private CancellationTokenSource? _labAnalysisCts;
    private bool _isLabAnalyzing;
    private bool _labSelecting;
    private bool _labAnalyzeSelection;
    private int _labSelectionStart = -1, _labSelectionEnd = -1;
    private double _labViewStart;
    private double _labViewPadding;
    private double _labPlotPixelWidth;
    private IReadOnlyList<LfMatchItem> _labMatches = [];
    private byte[]? _labDecisionSamples;
    private string _labConsensusText = "";
    private string _labBitsHexText = "";
    private int _labRepeatBits = 64;
    private bool _labRestoreConsensus;

    public event Action? LabFrameLocated;

    public ICommand SaveLabSessionCommand { get; private set; } = null!;
    public ICommand RecoverLabRepeatsCommand { get; private set; } = null!;
    public ICommand CancelLabAnalysisCommand { get; private set; } = null!;
    public ICommand ClearLabSelectionCommand { get; private set; } = null!;
    public bool IsLabAnalyzing
    {
        get => _isLabAnalyzing;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isLabAnalyzing, value);
            this.RaisePropertyChanged(nameof(HasActivity));
            this.RaisePropertyChanged(nameof(LabAutoProbeLabel));
            this.RaisePropertyChanged(nameof(LabStatusText));
            this.RaisePropertyChanged(nameof(LabCaptureText));
        }
    }
    public string LabAutoProbeLabel => IsLabAnalyzing ? Strings.Common_Cancel : Strings.Tools_LabAutoProbe;
    public string LabStatusText => IsLabAnalyzing ? Strings.Tools_LabAnalyzing : DecodeText;
    public string LabCaptureText => string.Join(" · ", new[] { SamplesText, LabStatusText, Source }.Where(s => !string.IsNullOrEmpty(s)));
    public double LabMaximumZoom => _samples is { Length: > 0 } samples && _labPlotPixelWidth > 0
        ? Math.Clamp(samples.Length * Controls.LfWaveform.MaxPixelsPerSample / _labPlotPixelWidth, 1, Controls.LfWaveform.MaxZoom)
        : Controls.LfWaveform.MaxZoom;
    public double LabMaxZoomLevel => Math.Log2(LabMaximumZoom);
    public Controls.HexBuffer? LabBitsBuffer { get; private set; }
    public override bool HasActivity => base.HasActivity || IsLabAnalyzing || IsClassicEnrollmentActive;
    public bool LabUsesThreshold => _labDemodulator is not (LfDemodulatorKind.Fsk2a or LfDemodulatorKind.Psk1);
    public string LabDecisionLabel => _labDemodulator switch
    {
        LfDemodulatorKind.Fsk2a => Strings.Tools_LabFskBalance,
        LfDemodulatorKind.Psk1 => Strings.Tools_LabPskCorrelation,
        _ => Strings.Tools_LabLevels,
    };
    public string LabTimingText => _labResult?.UsesEdgeTiming == true ? Strings.Tools_LabEdgeTiming : Strings.Tools_LabGridTiming;
    public byte[]? LabDecisionSamples => _labDecisionSamples;
    public IReadOnlyList<LfBitSpan> LabSymbols => _labResult?.Symbols ?? [];
    public IReadOnlyList<LfBitSpan> LabFrames => _labResult?.Matches.SelectMany(m => m.Occurrences).ToList() ?? [];
    public string LabConsensusText => _labConsensusText;
    public IReadOnlyList<int> LabRepeatOptions => new[] { 64, 96, 128, _labRepeatBits }.Distinct().Order().ToArray();
    public int LabRepeatBits { get => _labRepeatBits; set => this.RaiseAndSetIfChanged(ref _labRepeatBits, value); }
    public bool LabSelecting { get => _labSelecting; set => this.RaiseAndSetIfChanged(ref _labSelecting, value); }
    public double LabPlotPixelWidth
    {
        get => _labPlotPixelWidth;
        set
        {
            this.RaiseAndSetIfChanged(ref _labPlotPixelWidth, value);
            this.RaisePropertyChanged(nameof(LabMaxZoomLevel));
            Zoom = Zoom;
        }
    }

    public void NavigateLabBit(int bit)
    {
        if (LabSymbols.Count == 0) return;
        NavigateLabSample(LabSymbols[Math.Clamp(bit, 0, LabSymbols.Count - 1)].Start);
    }

    public void NavigateLabSample(long sample)
    {
        if (_samples is not { Length: > 0 }) return;
        CursorIndex = (int)Math.Clamp(sample, 0, _samples.Length - 1L);
        var visible = _samples.Length / Zoom;
        if (CursorIndex < LabViewStart || CursorIndex >= LabViewStart + visible)
            LabViewStart = Math.Clamp(CursorIndex - visible / 2, 0, Math.Max(0, _samples.Length - visible));
    }

    private void BuildLabBitsBuffer()
    {
        if (_labResult is not { Bits.Count: > 0 } result) { LabBitsBuffer = null; _labBitsHexText = ""; return; }
        var count = (result.Bits.Count + 7) / 8;
        var bytes = new byte[count];
        var masks = new byte[count];
        for (var b = 0; b < count; b++)
        {
            var mask = 3;
            for (var j = 0; j < 8; j++)
            {
                var index = b * 8 + j;
                if (index >= result.Bits.Count || result.Bits[index] > 1) mask &= j < 4 ? 1 : 2;
                else bytes[b] |= (byte)(result.Bits[index] << (7 - j));
            }
            masks[b] = (byte)mask;
        }
        _labBitsHexText = string.Concat(Enumerable.Range(0, count).Select(i =>
            string.Concat((masks[i] & 2) != 0 ? "0123456789ABCDEF"[bytes[i] >> 4] : '?',
                (masks[i] & 1) != 0 ? "0123456789ABCDEF"[bytes[i] & 15] : '?')));
        LabBitsBuffer = SampleRows(bytes);
        LabBitsBuffer.KnownNibbles = offset => offset < masks.Length ? masks[(int)offset] : (byte)0;
    }
    public double LabViewPadding { get => _labViewPadding; set => this.RaiseAndSetIfChanged(ref _labViewPadding, value); }
    public double LabViewStart { get => _labViewStart; set => this.RaiseAndSetIfChanged(ref _labViewStart, value); }
    public bool HasLabSelection => _samples is { } s && _labSelectionStart >= 0 && _labSelectionEnd > _labSelectionStart && _labSelectionEnd <= s.Length;
    public int LabSelectionStart
    {
        get => _labSelectionStart;
        set { if (value == _labSelectionStart) return; this.RaiseAndSetIfChanged(ref _labSelectionStart, value); SelectionChanged(); }
    }
    public int LabSelectionEnd
    {
        get => _labSelectionEnd;
        set { if (value == _labSelectionEnd) return; this.RaiseAndSetIfChanged(ref _labSelectionEnd, value); SelectionChanged(); }
    }
    public bool LabAnalyzeSelection
    {
        get => _labAnalyzeSelection;
        set { if (value == _labAnalyzeSelection) return; this.RaiseAndSetIfChanged(ref _labAnalyzeSelection, value); ScheduleLabAnalysis(); }
    }
    public string LabSelectionText => HasLabSelection
        ? string.Format(Strings.Tools_LabSelectionRange, _labSelectionStart, _labSelectionEnd,
            (_labSelectionEnd - _labSelectionStart) * LfSniff.SampleUs / 1000.0)
        : Strings.Tools_LabSelectionHint;

    private void SelectionChanged()
    {
        this.RaisePropertyChanged(nameof(HasLabSelection));
        this.RaisePropertyChanged(nameof(LabSelectionText));
        if (_labAnalyzeSelection) ScheduleLabAnalysis();
    }

    private void CancelLabAnalysis()
    {
        _labAnalysisCts?.Cancel();
        IsLabAnalyzing = false;
    }

    private void ScheduleLabAnalysis(bool probe = false) => _ = AnalyzeLabAsync(probe);

    private async Task AnalyzeLabAsync(bool probe)
    {
        _labAnalysisCts?.Cancel();
        var owner = new CancellationTokenSource();
        _labAnalysisCts = owner;
        var ct = owner.Token;
        var samples = _samples;
        var options = CurrentFilterOptions();
        var kind = _labDemodulator;
        var clock = _clockDivisor;
        int? phase = _labAutoPhase ? null : _labManualPhase;
        var invert = _invert;
        var start = _labAnalyzeSelection && HasLabSelection ? _labSelectionStart : 0;
        var count = _labAnalyzeSelection && HasLabSelection ? _labSelectionEnd - start : samples?.Length ?? 0;
        if (samples is not { Length: > 0 })
        {
            _labResult = null;
            _labTopPhases = [];
            _labMatches = [];
            _labDecisionSamples = null;
            _labConsensusText = "";
            RaiseLabResults();
            _filtered = null;
            RaiseLabDisplay();
            IsLabAnalyzing = false;
            _labAnalysisCts = null;
            owner.Dispose();
            return;
        }
        IsLabAnalyzing = true;
        try
        {
            if (!probe) await Task.Delay(120, ct);
            var work = await Task.Run(() =>
            {
                var raw = samples.AsSpan(start, count).ToArray();
                var effective = options with { SettleSamples = Math.Max(0, options.SettleSamples - start) };
                var probes = probe ? LfSniffLab.AutoProbe(raw, effective.SettleSamples, ct) : [];
                var preset = probes.FirstOrDefault(p => p.Result.Matches.Any(m => m.Confidence >= LfMatchConfidence.Validated))
                    ?? probes.FirstOrDefault(p => p.Result.Matches.Count > 0);
                var filters = preset?.Filters ?? effective;
                var filtered = LfSniffLab.ApplyFilters(raw, filters, ct);
                var result = preset?.Result ?? LfSniffLab.Demodulate(filtered, kind, clock, phase, invert, filters, ct);
                if (preset is null && phase is not null)
                {
                    // Keep the complete phase chooser when a chip or the manual slider selects a phase.
                    var ranked = LfSniffLab.Demodulate(filtered, kind, clock, phase: null, invert, filters, ct);
                    result = result with { PhaseRanking = ranked.PhaseRanking };
                }
                var display = samples.ToArray();
                filtered.Samples.CopyTo(display, start);
                var decisions = Enumerable.Repeat((byte)128, samples.Length).ToArray();
                result.DecisionSamples.CopyTo(decisions, start);
                var rebased = result with
                {
                    Symbols = result.Symbols.Select(b => b with { Start = b.Start + start, End = b.End + start }).ToList(),
                    Matches = result.Matches.Select(m => m with
                    {
                        Occurrences = m.Occurrences.Select(b => b with { Start = b.Start + start, End = b.End + start }).ToList(),
                    }).ToList(),
                };
                return (Filtered: filtered with { Samples = display }, Result: rebased, Decisions: decisions, Probes: probes, Preset: preset);
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_labAnalysisCts, owner)) return;
            if (work.Preset is { } preset) ApplyPreset(preset with { Filters = preset.Filters with { SettleSamples = options.SettleSamples } }, false);
            if (probe) BuildProbeItems(work.Probes.Select(p => p with { Filters = p.Filters with { SettleSamples = options.SettleSamples } }).ToList());
            _labConsensusText = "";
            _filtered = work.Filtered;
            _labResult = work.Result;
            _labDecisionSamples = work.Decisions;
            if (_labAutoThreshold) _labManualThreshold = _filtered.Threshold;
            if (_labAutoPhase && !_labResult.UsesEdgeTiming) _labManualPhase = _labResult.Phase;
            _labTopPhases = _labResult.PhaseRanking.Select(p => new LfPhaseChip(p.Phase,
                string.Format(Strings.Tools_LabPhaseSummary, p.Phase, p.Errors),
                !_labResult.UsesEdgeTiming && p.Phase == _labResult.Phase, p.MatchCount > 0)
            {
                SelectCommand = ReactiveCommand.Create(() => { _labAutoPhase = false; _labManualPhase = p.Phase;
                    this.RaisePropertyChanged(nameof(LabAutoPhase)); this.RaisePropertyChanged(nameof(LabManualPhase)); Redecode(); }),
            }).ToList();
            _labMatches = _labResult.Matches.Select(MakeLabMatch).ToList();
            RaiseLabDisplay();
            RaiseLabResults();
            if (_labRestoreConsensus) { _labRestoreConsensus = false; RecoverLabRepeats(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (ReferenceEquals(_labAnalysisCts, owner)) ReportError(ex.Message); }
        finally
        {
            if (ReferenceEquals(_labAnalysisCts, owner)) { _labAnalysisCts = null; IsLabAnalyzing = false; }
            owner.Dispose();
        }
    }

    private void RaiseLabDisplay()
    {
        foreach (var name in new[] { nameof(DisplaySamples), nameof(DisplayThreshold), nameof(DisplayGapThreshold),
            nameof(DisplayThresholdLegend), nameof(DisplayGapLegend), nameof(HysteresisRangeText), nameof(LabManualThreshold), nameof(CursorText) })
            this.RaisePropertyChanged(name);
    }

    private void RaiseLabResults()
    {
        UpdateLabPresetSelection();
        BuildLabBitsBuffer();
        this.RaisePropertyChanged(nameof(LabBitsBuffer));
        this.RaisePropertyChanged(nameof(LabCaptureText));
        foreach (var name in new[] { nameof(HasBits), nameof(DecodeText), nameof(Bits), nameof(BitsHex), nameof(BitsPlain),
            nameof(LabTopPhases), nameof(HasLabTopPhases), nameof(LabMatches), nameof(HasLabMatches), nameof(NoLabMatches),
            nameof(ModulationText), nameof(ClockText), nameof(LabManualPhase), nameof(LabTimingText), nameof(LabDecisionSamples), nameof(LabSymbols), nameof(LabFrames), nameof(LabConsensusText) })
            this.RaisePropertyChanged(name);
    }

    private LfMatchItem MakeLabMatch(LfProtocolMatch match)
    {
        var status = match.Confidence switch { LfMatchConfidence.Confirmed => Strings.Tools_LabConfirmed,
            LfMatchConfidence.Validated => Strings.Tools_LabValidated, _ => Strings.Tools_LabHypothesis };
        var evidence = string.Format(Strings.Tools_LabEvidence, status, match.RepeatCount,
            match.HasChecksum ? Strings.Tools_LabChecksPassed : Strings.Tools_LabNoChecksum);
        var card = ToLabCard(match);
        return new LfMatchItem(match.Protocol, match.Summary, match.Hex, evidence, card is not null,
            ReactiveCommand.Create(() =>
            {
                if (match.Occurrences.FirstOrDefault() is not { } frame) return;
                LabSelectionStart = frame.Start; LabSelectionEnd = frame.End;
                LabViewPadding = 0.1;
                Zoom = (_samples?.Length ?? 1) * 0.8 / Math.Max(1, frame.End - frame.Start);
                var visible = (_samples?.Length ?? 1) / Zoom;
                LabViewStart = Math.Clamp((frame.Start + frame.End) / 2.0 - visible / 2,
                    -visible * 0.1, Math.Max(0, (_samples?.Length ?? 1) - visible) + visible * 0.1);
                CursorIndex = frame.Start;
                LabRepeatBits = match.FrameBitCount;
                LabFrameLocated?.Invoke();
            }), ReactiveCommand.Create(() =>
            {
                if (card is null) return;
                try { card.Name = _lfCards.FreeName($"{match.Protocol} {match.Hex}"); _lfCards.Add(card.Clone()); Notify(Strings.Tools_LabCardSaved); }
                catch (Exception ex) { ReportError(ex.Message); }
            }));
    }

    private CardSave? ToLabCard(LfProtocolMatch match)
    {
        if (match.Confidence != LfMatchConfidence.Confirmed) return null;
        var tag = match.Protocol switch
        {
            "EM410x" => _clockDivisor switch { 16 => TagSpecificType.Em410x16, 32 => TagSpecificType.Em410x32, 64 => TagSpecificType.Em410x64, _ => TagSpecificType.Undefined },
            "EM410x Electra" => TagSpecificType.Em410xElectra, "Viking" => TagSpecificType.Viking,
            "Jablotron" => TagSpecificType.Jablotron, "PAC / Stanley" => TagSpecificType.Pac,
            "Pyramid" => TagSpecificType.FarpointePyramid, "IDTECK" => TagSpecificType.Idteck,
            "ioProx" => TagSpecificType.IoProx,
            "HID Prox" when match.Summary.StartsWith("H10301", StringComparison.Ordinal) => TagSpecificType.HidProx,
            _ => TagSpecificType.Undefined,
        };
        if (tag == TagSpecificType.Undefined) return null;
        var uid = Convert.FromHexString(match.Hex.PadLeft((match.Hex.Length + 1) / 2 * 2, '0'));
        if (tag == TagSpecificType.IoProx)
        {
            var raw = ulong.Parse(match.Hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            uid = new byte[16];
            uid[0] = (byte)(raw >> 29); uid[1] = (byte)(raw >> 38);
            uid[2] = (byte)(raw >> 20); uid[3] = (byte)(raw >> 11);
            Convert.FromHexString(match.Hex).CopyTo(uid, 4);
        }
        if (tag == TagSpecificType.HidProx)
        {
            var raw = ulong.Parse(match.Hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            uid = new byte[13]; uid[0] = 1; uid[4] = (byte)(raw >> 17);
            uid[8] = (byte)(raw >> 9); uid[9] = (byte)(raw >> 1);
        }
        return new CardSave { Tag = tag, Uid = uid };
    }

    private void RecoverLabRepeats()
    {
        var recovered = _labResult is { } result ? LfSniffLab.RecoverRepeats(result, _labRepeatBits) : null;
        _labConsensusText = recovered is null ? Strings.Tools_LabNeedRepeats :
            string.Format(Strings.Tools_LabConsensus, recovered.Periods, recovered.Bits,
                string.Join(" · ", recovered.Matches.Select(m => $"{m.Protocol}: {m.Summary}")));
        this.RaisePropertyChanged(nameof(LabConsensusText));
    }

    private Task SaveLabSessionAsync() => RunAsync(async () =>
    {
        if (_samples is not { } samples) return;
        var session = new LfLabSession
        {
            Samples = samples, Source = Source, Filters = CurrentFilterOptions(), Demodulator = _labDemodulator,
            ClockDivisor = _clockDivisor, Phase = _labAutoPhase ? null : _labManualPhase, Invert = _invert,
            SelectionStart = HasLabSelection ? _labSelectionStart : -1, SelectionEnd = HasLabSelection ? _labSelectionEnd : -1,
            AnalyzeSelection = _labAnalyzeSelection && HasLabSelection, Bits = BitsPlain,
            RepeatBits = _labRepeatBits, RecoverRepeats = _labConsensusText.Length > 0,
            Matches = (_labResult?.Matches ?? []).Select(m => new LfSavedMatch(m.Protocol, m.Hex, m.Confidence, m.RepeatCount,
                m.Occurrences.FirstOrDefault()?.Start ?? -1, m.Occurrences.FirstOrDefault()?.End ?? -1)).ToArray(),
        };
        var data = await Task.Run(session.Encode);
        await StorageService.SaveAsync(Strings.Tools_LabSaveSession, $"lf-{DateTime.Now:yyyyMMdd-HHmmss}.lflab", data, "lflab");
    });

    private void RestoreLabSession(LfLabSession session, string name)
    {
        Samples = session.Samples;
        Source = session.Source ?? name;
        var placeholder = new LfDemodulationResult(session.Demodulator, session.ClockDivisor, session.Phase ?? 0, session.Invert, [], 0, 0, [], []);
        ApplyPreset(new LfLabPresetMatch(session.Demodulator, session.ClockDivisor, session.Phase ?? 0, session.Invert, session.Filters, placeholder), false);
        _labAutoPhase = session.Phase is null;
        _labSelectionStart = session.SelectionStart; _labSelectionEnd = session.SelectionEnd;
        _labAnalyzeSelection = session.AnalyzeSelection;
        _labRepeatBits = session.RepeatBits;
        _labRestoreConsensus = session.RecoverRepeats;
        this.RaisePropertyChanged(nameof(LabRepeatOptions));
        this.RaisePropertyChanged(nameof(LabRepeatBits));
        foreach (var property in new[] { nameof(LabAutoPhase), nameof(LabSelectionStart), nameof(LabSelectionEnd), nameof(LabAnalyzeSelection) })
            this.RaisePropertyChanged(property);
        SelectionChanged();
        ScheduleLabAnalysis();
    }
}
