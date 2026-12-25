using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Plugins;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

public sealed class CardParserTripViewModel
{
    public CardParserTripViewModel(CardParseTrip trip)
    {
        Timestamp = trip.Timestamp ?? string.Empty;
        HasTimestamp = Timestamp.Length > 0;
        Fare = trip.Fare ?? string.Empty;
        HasFare = Fare.Length > 0;
        BalanceAfter = trip.BalanceAfter ?? string.Empty;
        HasBalanceAfter = BalanceAfter.Length > 0;
        Note = trip.Note ?? string.Empty;
        HasNote = Note.Length > 0;

        var route = (trip.From, trip.To) switch
        {
            ({ Length: > 0 } from, { Length: > 0 } to) => $"{from} -> {to}",
            ({ Length: > 0 } from, _) => from,
            (_, { Length: > 0 } to) => to,
            _ => string.Empty,
        };
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(trip.Agency)) parts.Add(trip.Agency);
        if (!string.IsNullOrWhiteSpace(trip.Line)) parts.Add(trip.Line);
        if (route.Length > 0) parts.Add(route);
        Summary = parts.Count > 0 ? string.Join(" - ", parts) : (trip.Mode ?? string.Empty);
        HasSummary = Summary.Length > 0;

        ModeBadge = trip.Mode switch
        {
            "metro" => "M",
            "bus" => "B",
            "tram" => "T",
            "train" => "R",
            "ferry" => "F",
            "topup" => "+",
            _ => "*",
        };
    }

    public string Timestamp { get; }
    public bool HasTimestamp { get; }
    public string Summary { get; }
    public bool HasSummary { get; }
    public string Fare { get; }
    public bool HasFare { get; }
    public string BalanceAfter { get; }
    public bool HasBalanceAfter { get; }
    public string Note { get; }
    public bool HasNote { get; }
    public string ModeBadge { get; }
}

public sealed class CardParserSubscriptionViewModel
{
    public CardParserSubscriptionViewModel(CardParseSubscription sub)
    {
        Name = sub.Name;
        var details = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(sub.Agency)) details.Add(sub.Agency);
        if (!string.IsNullOrWhiteSpace(sub.ValidFrom) || !string.IsNullOrWhiteSpace(sub.ValidTo))
            details.Add($"{sub.ValidFrom ?? "?"} - {sub.ValidTo ?? "?"}");
        if (!string.IsNullOrWhiteSpace(sub.Remaining)) details.Add(sub.Remaining);
        if (!string.IsNullOrWhiteSpace(sub.Status)) details.Add(sub.Status);
        Details = string.Join(" · ", details);
        HasDetails = Details.Length > 0;
    }

    public string Name { get; }
    public string Details { get; }
    public bool HasDetails { get; }
}

public sealed class CardParserResultItemViewModel
{
    public CardParserResultItemViewModel(CardParserMatch match)
    {
        Match = match;
        PluginName = match.PluginName;
        Error = match.Error;
        HasError = !string.IsNullOrWhiteSpace(Error);
        HasResult = match.Result is not null;

        if (match.Result is { } r)
        {
            Title = r.Title;
            Subtitle = r.Subtitle ?? string.Empty;
            HasSubtitle = Subtitle.Length > 0;
            CardNumber = r.CardNumber ?? string.Empty;
            HasCardNumber = CardNumber.Length > 0;
            Balances = r.Balances;
            HasBalances = Balances.Length > 0;
            Fields = r.Fields;
            HasFields = Fields.Length > 0;
            Subscriptions = r.Subscriptions.Select(s => new CardParserSubscriptionViewModel(s)).ToArray();
            HasSubscriptions = Subscriptions.Length > 0;
            Trips = r.Trips.Select(t => new CardParserTripViewModel(t)).ToArray();
            HasTrips = Trips.Length > 0;
            Sections = r.Sections;
            HasSections = Sections.Length > 0;
            Warnings = r.Warnings;
            HasWarnings = Warnings.Length > 0;
        }
        else
        {
            Title = match.PluginName;
            Subtitle = string.Empty;
            CardNumber = string.Empty;
        }
    }

    private CardParserMatch Match { get; }

    internal bool SameContent(CardParserResultItemViewModel other)
    {
        if (Match.PluginId != other.Match.PluginId || PluginName != other.PluginName || Error != other.Error) return false;
        var a = Match.Result;
        var b = other.Match.Result;
        if (ReferenceEquals(a, b)) return true;
        return a is not null && b is not null && a.Title == b.Title && a.Subtitle == b.Subtitle
            && a.CardNumber == b.CardNumber && a.Balances.SequenceEqual(b.Balances) && a.Fields.SequenceEqual(b.Fields)
            && a.Subscriptions.SequenceEqual(b.Subscriptions) && a.Trips.SequenceEqual(b.Trips) && a.Warnings.SequenceEqual(b.Warnings)
            && a.Sections.Length == b.Sections.Length && a.Sections.Zip(b.Sections).All(pair =>
                pair.First.Title == pair.Second.Title && pair.First.Items.SequenceEqual(pair.Second.Items));
    }

    public string PluginName { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public bool HasSubtitle { get; }
    public string CardNumber { get; }
    public bool HasCardNumber { get; }
    public string? Error { get; }
    public bool HasError { get; }
    public bool HasResult { get; }
    public CardParseBalance[] Balances { get; } = [];
    public bool HasBalances { get; }
    public CardParseField[] Fields { get; } = [];
    public bool HasFields { get; }
    public CardParserSubscriptionViewModel[] Subscriptions { get; } = [];
    public bool HasSubscriptions { get; }
    public CardParserTripViewModel[] Trips { get; } = [];
    public bool HasTrips { get; }
    public CardParseSection[] Sections { get; } = [];
    public bool HasSections { get; }
    public string[] Warnings { get; } = [];
    public bool HasWarnings { get; }
}

/// <summary>
/// Runs enabled card parser plugins against the currently open card snapshot and publishes
/// all matching results for display in the Card Editor and Slot Editor.
/// </summary>
public sealed class CardParserResultsViewModel : ViewModelBase
{
    private const int ParsingIndicatorDelayMs = 120;
    private readonly string? _expandedSettingKey;
    private bool _isExpanded;
    private CancellationTokenSource? _cts;
    private Task _currentTask = Task.CompletedTask;
    private CardSave? _lastCard;
    private string? _lastHash;
    private string? _lastFingerprint;
    private string? _lastLanguage;

    public CardParserResultsViewModel(string? expandedSettingKey = null)
    {
        _expandedSettingKey = expandedSettingKey;
        _isExpanded = expandedSettingKey is null || AppSettings.GetBool(expandedSettingKey, fallback: true);
        PluginManager.Shared.PluginsChanged += OnPluginsChanged;
    }

    public ObservableCollection<CardParserResultItemViewModel> Results { get; } = [];
    public IEnumerable<CardParserResultItemViewModel> StaticResults => IsCollapsible ? [] : Results;
    public IEnumerable<CardParserResultItemViewModel> CollapsibleResults => IsCollapsible ? Results : [];
    public bool IsCollapsible => _expandedSettingKey is not null;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            this.RaiseAndSetIfChanged(ref _isExpanded, value);
            if (_expandedSettingKey is not null)
                AppSettings.Set(_expandedSettingKey, value);
        }
    }

    public bool HasResults => Results.Count > 0;
    public bool ShowStaticResults => HasResults && !IsCollapsible;
    public bool ShowCollapsibleResults => HasResults && IsCollapsible;
    public bool ShowParsing => IsParsing && !HasResults;
    public bool ShowPanel => HasResults || ShowParsing;

    public bool IsParsing
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowParsing));
            this.RaisePropertyChanged(nameof(ShowPanel));
        }
    }

    public void ScheduleParse(CardSave? card, int debounceMs = 0, bool force = false)
    {
        _ = StartParseAsync(card, debounceMs, showParsingIndicator: true, force, CancellationToken.None);
    }

    internal Task ParseAsync(CardSave? card, CancellationToken ct = default) =>
        StartParseAsync(card, debounceMs: 0, showParsingIndicator: false, force: false, ct);

    private async Task StartParseAsync(CardSave? card, int debounceMs, bool showParsingIndicator, bool force, CancellationToken ct)
    {
        _lastCard = card;
        if (card is null || !CardParserService.Shared.HasEnabledParsers)
        {
            CancelPending();
            _lastHash = null;
            _lastFingerprint = null;
            _lastLanguage = null;
            _currentTask = Task.CompletedTask;
            await RunOnUiAsync(() => ApplyResults([]));
            return;
        }

        var hash = CardParserService.ParseCacheHash(card);
        var fingerprint = PluginManager.Shared.EnabledParsersFingerprint();
        var language = LocalizationService.LoadLanguage();
        if (!force && hash == _lastHash && fingerprint == _lastFingerprint && language == _lastLanguage)
        {
            var running = _currentTask;
            if (!running.IsCompleted)
            {
                try { await running.WaitAsync(ct); }
                catch (OperationCanceledException) { }
            }
            return;
        }

        if (!force && CardParserService.Shared.TryGetCached(card, language, out var cached))
        {
            CancelPending();
            _lastHash = hash;
            _lastFingerprint = fingerprint;
            _lastLanguage = language;
            _currentTask = Task.CompletedTask;
            var items = cached.Select(m => new CardParserResultItemViewModel(m)).ToArray();
            await RunOnUiAsync(() => ApplyResults(items));
            return;
        }

        CancelPending();
        _lastHash = hash;
        _lastFingerprint = fingerprint;
        _lastLanguage = language;
        var cts = ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : new CancellationTokenSource();
        _cts = cts;
        var task = RunAsync(card, language, debounceMs, showParsingIndicator, bypassCache: force, cts);
        _currentTask = task;
        await task;
    }

    private void OnPluginsChanged()
    {
        _lastFingerprint = null;
        if (_lastCard is { } card)
            Post(() => ScheduleParse(card));
        else
            Post(() => ApplyResults([]));
    }

    private void CancelPending()
    {
        if (_cts is null) return;
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
        _cts.Dispose();
        _cts = null;
    }

    private async Task RunAsync(CardSave card, string language, int debounceMs, bool showParsingIndicator, bool bypassCache, CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            if (debounceMs > 0) await Task.Delay(debounceMs, token).ConfigureAwait(false);
            var parseTask = Task.Run(() => CardParserService.Shared.ParseAsync(card, language, token, bypassCache), token);
            if (showParsingIndicator && !parseTask.IsCompleted)
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                var delayTask = Task.Delay(ParsingIndicatorDelayMs, delayCts.Token);
                var completed = await Task.WhenAny(parseTask, delayTask).ConfigureAwait(false);
                if (ReferenceEquals(completed, parseTask))
                {
                    delayCts.Cancel();
                }
                else if (!token.IsCancellationRequested)
                {
                    await RunOnUiAsync(() =>
                    {
                        if (!token.IsCancellationRequested && !parseTask.IsCompleted) IsParsing = true;
                    }).ConfigureAwait(false);
                }
            }
            var matches = await parseTask.ConfigureAwait(false);
            if (token.IsCancellationRequested) return;
            var items = matches.Select(m => new CardParserResultItemViewModel(m)).ToArray();
            await RunOnUiAsync(() =>
            {
                if (token.IsCancellationRequested) return;
                ApplyResults(items);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer card or edit; allow a subsequent parse for the same hash if still current.
            if (ReferenceEquals(_cts, cts)) _lastHash = null;
        }
        catch
        {
            if (ReferenceEquals(_cts, cts)) _lastHash = null;
            await RunOnUiAsync(() =>
            {
                if (!token.IsCancellationRequested) ApplyResults([]);
            }).ConfigureAwait(false);
        }
    }

    private void ApplyResults(CardParserResultItemViewModel[] items)
    {
        if (items.Length == 0 && Results.Count == 0 && !IsParsing) return;
        for (var i = 0; i < Math.Min(Results.Count, items.Length); i++)
            if (!Results[i].SameContent(items[i])) Results[i] = items[i];
        while (Results.Count > items.Length) Results.RemoveAt(Results.Count - 1);
        for (var i = Results.Count; i < items.Length; i++) Results.Add(items[i]);
        IsParsing = false;
        this.RaisePropertyChanged(nameof(HasResults));
        this.RaisePropertyChanged(nameof(ShowStaticResults));
        this.RaisePropertyChanged(nameof(ShowCollapsibleResults));
        this.RaisePropertyChanged(nameof(ShowParsing));
        this.RaisePropertyChanged(nameof(ShowPanel));
    }

    private static Task RunOnUiAsync(Action action)
    {
        if (Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return InvokeOnUiAsync(action);
    }

    private static void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}
