using System.Security.Cryptography;
using System.Text;
using ChameLab.Models;

namespace ChameLab.Plugins;

/// <summary>
/// Caches read-only card parser plugin outputs by card content hash, enabled parser set, and language.
/// Automatically clears when installed plugins change.
/// </summary>
public sealed class CardParserService
{
    private const int MaxEntries = 32;
    private readonly PluginManager _manager;
    private readonly object _sync = new();
    private readonly Dictionary<(string ContentHash, string ParsersFingerprint, string Language), IReadOnlyList<CardParserMatch>> _cache = [];
    private readonly LinkedList<(string ContentHash, string ParsersFingerprint, string Language)> _order = [];

    public static CardParserService Shared { get; } = new(PluginManager.Shared);

    public CardParserService(PluginManager manager)
    {
        _manager = manager;
        _manager.PluginsChanged += Clear;
    }

    public bool HasEnabledParsers => _manager.HasEnabledParsers();

    public void Clear()
    {
        lock (_sync)
        {
            _cache.Clear();
            _order.Clear();
        }
    }

    public bool TryGetCached(CardSave card, string? language, out IReadOnlyList<CardParserMatch> results)
    {
        if (!_manager.HasEnabledParsers())
        {
            results = [];
            return true;
        }
        var lang = string.IsNullOrWhiteSpace(language) ? "en" : language;
        var key = (ParseCacheHash(card), _manager.EnabledParsersFingerprint(), lang);
        lock (_sync)
        {
            return _cache.TryGetValue(key, out results!);
        }
    }

    public async Task<IReadOnlyList<CardParserMatch>> ParseAsync(
        CardSave card,
        string? language = null,
        CancellationToken ct = default,
        bool bypassCache = false)
    {
        if (!_manager.HasEnabledParsers()) return [];
        var lang = string.IsNullOrWhiteSpace(language) ? "en" : language;
        var key = (ParseCacheHash(card), _manager.EnabledParsersFingerprint(), lang);
        if (!bypassCache)
        {
            lock (_sync)
            {
                if (_cache.TryGetValue(key, out var cached)) return cached;
            }
        }

        var results = await _manager.ParseCardAsync(card, lang, ct: ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        lock (_sync)
        {
            // Do not cache if the parser set changed while we were parsing.
            if (key.Item2 != _manager.EnabledParsersFingerprint()) return results;
            if (!_cache.ContainsKey(key))
            {
                if (_order.Count >= MaxEntries && _order.First is { } oldest)
                {
                    _cache.Remove(oldest.Value);
                    _order.RemoveFirst();
                }
                _order.AddLast(key);
            }
            _cache[key] = results;
        }
        return results;
    }

    public static string ParseCacheHash(CardSave card)
    {
        var baseHash = card.ContentHash();
        if (card.Extra.Desfire is not { } desfire) return baseHash;
        var bytes = Encoding.UTF8.GetBytes(baseHash + "|" + desfire.ToJson().ToJsonString());
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
