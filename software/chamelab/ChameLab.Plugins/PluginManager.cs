using System.Text;
using System.Text.Json;
using ChameLab.Models;
using ChameLab.Services;
using System.Text.Json.Serialization;

namespace ChameLab.Plugins;

public sealed record PluginInfo(PluginManifest Manifest, string Sha256, bool Enabled, bool CanRollback)
{
    [JsonIgnore]
    public byte[]? IconData { get; init; }
}

internal sealed class PluginRegistry
{
    public int Version { get; set; } = 1;
    public Dictionary<string, PluginInstallation> Plugins { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class PluginInstallation
{
    public required string Archive { get; set; }
    public string? PreviousArchive { get; set; }
    public bool Enabled { get; set; }
    public Dictionary<string, string> Data { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Package and consent storage shared by the terminal and app. Only this class accesses the host store.
/// Each mutation writes a complete replacement before publishing it, including package updates and rollback.
/// </summary>
public sealed class PluginManager(IKeyValueStore store)
{
    private const string StoreKey = "plugins";
    private const int MaxRegistryBytes = 4 * 1024 * 1024;
    private readonly object _sync = new();
    private static readonly SemaphoreSlim RunGate = new(1, 1);
    private CancellationTokenSource? _active;
    private string? _activeId;
    public static PluginManager Shared { get; } = new(AppServices.Store);
    public event Action? PluginsChanged;

    public IReadOnlyList<PluginInfo> List()
    {
        lock (_sync)
            return Load().Plugins.Values.Select(Info).OrderBy(i => i.Manifest.Id, StringComparer.Ordinal).ToArray();
    }

    public PluginInfo Get(string id)
    {
        lock (_sync) return Info(Find(Load(), id));
    }

    public PluginPackage GetPackage(string id)
    {
        lock (_sync) return PluginPackage.Read(Convert.FromBase64String(Find(Load(), id).Archive));
    }

    /// <summary>Rejects stale editor saves or a new draft that would replace an installed tool.</summary>
    public PluginInfo SaveEdited(PluginPackage package, string? expectedSha256)
    {
        lock (_sync)
        {
            var registry = Load();
            registry.Plugins.TryGetValue(package.Manifest.Id, out var installation);
            if (expectedSha256 is null ? installation is not null
                : installation is null || Info(installation).Sha256 != expectedSha256)
                throw new InvalidOperationException("The installed tool changed. Reopen the editor before saving, or choose a different ID for a new tool.");
            return Install(package);
        }
    }

    public PluginInfo Install(PluginPackage package)
    {
        PluginInfo installed;
        lock (_sync)
        {
            var registry = Load();
            var id = package.Manifest.Id;
            registry.Plugins.TryGetValue(id, out var old);
            EnsureIdle(id);
            var archive = package.ToBase64();
            // Reimporting identical bytes preserves consent and the existing rollback slot.
            if (old?.Archive == archive) return Info(old);
            var installation = new PluginInstallation
            {
                Archive = archive,
                PreviousArchive = old?.Archive,
                Data = old?.Data ?? new(StringComparer.Ordinal),
            };
            registry.Plugins[id] = installation;
            Save(registry);
            installed = Info(installation);
        }
        PluginsChanged?.Invoke();
        return installed;
    }

    /// <summary>Consent is bound to the exact archive fingerprint and complete declared permission set.</summary>
    public void Enable(string id, string sha256, IEnumerable<string> grants)
    {
        lock (_sync)
        {
            var registry = Load();
            var installation = Find(registry, id);
            var info = Info(installation);
            if (!string.Equals(info.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Plugin fingerprint changed. Inspect plugin info before enabling it.");
            if (!new HashSet<string>(grants, StringComparer.Ordinal).SetEquals(info.Manifest.Permissions))
                throw new ArgumentException("Grant exactly the permissions declared by the plugin.");
            installation.Enabled = true;
            Save(registry);
        }
        PluginsChanged?.Invoke();
    }

    public void Disable(string id)
    {
        lock (_sync)
        {
            var registry = Load();
            Find(registry, id).Enabled = false;
            Save(registry);
            if (_activeId == id) _active?.Cancel();
        }
        PluginsChanged?.Invoke();
    }

    public void Remove(string id)
    {
        lock (_sync)
        {
            var registry = Load();
            Find(registry, id);
            EnsureIdle(id);
            registry.Plugins.Remove(id);
            Save(registry);
        }
        PluginsChanged?.Invoke();
    }

    public PluginInfo Rollback(string id)
    {
        PluginInfo rolled;
        lock (_sync)
        {
            var registry = Load();
            var installation = Find(registry, id);
            EnsureIdle(id);
            if (installation.PreviousArchive is not { } previous) throw new InvalidOperationException("No previous plugin version is available.");
            (installation.Archive, installation.PreviousArchive) = (previous, installation.Archive);
            installation.Enabled = false;
            Save(registry);
            rolled = Info(installation);
        }
        PluginsChanged?.Invoke();
        return rolled;
    }

    public bool HasEnabledParsers()
    {
        lock (_sync)
        {
            foreach (var installation in Load().Plugins.Values)
            {
                if (!installation.Enabled) continue;
                var package = PluginPackage.Read(Convert.FromBase64String(installation.Archive));
                if (package.Manifest.CardParser is not null) return true;
            }
            return false;
        }
    }

    public string EnabledParsersFingerprint()
    {
        lock (_sync)
        {
            var parts = new List<string>();
            foreach (var (id, installation) in Load().Plugins.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!installation.Enabled) continue;
                var package = PluginPackage.Read(Convert.FromBase64String(installation.Archive));
                if (package.Manifest.CardParser is not null) parts.Add($"{id}:{package.Sha256}");
            }
            return string.Join('|', parts);
        }
    }

    /// <summary>
    /// Runs all enabled card parser plugins against <paramref name="card"/> in a pure read-only sandbox.
    /// Does not acquire <see cref="RunGate"/> or any device connection.
    /// </summary>
    public async Task<IReadOnlyList<CardParserMatch>> ParseCardAsync(
        CardSave card, string? language = null, string? pluginId = null, CancellationToken ct = default)
    {
        List<PluginPackage> parsers = [];
        lock (_sync)
        {
            var registry = Load();
            foreach (var (id, installation) in registry.Plugins.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!installation.Enabled) continue;
                if (pluginId is not null && !string.Equals(id, pluginId, StringComparison.Ordinal)) continue;
                var package = PluginPackage.Read(Convert.FromBase64String(installation.Archive));
                if (package.Manifest.CardParser is { } parser && parser.Accepts(card.Tag))
                    parsers.Add(package);
            }
        }
        if (parsers.Count == 0) return [];

        var lang = string.IsNullOrWhiteSpace(language) ? "en" : language;
        var matches = new List<CardParserMatch>();
        var host = new PluginHost(() => null, TextWriter.Null);
        foreach (var package in parsers)
        {
            ct.ThrowIfCancellationRequested();
            var parser = package.Manifest.CardParser!;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var limits = new PluginRunLimits
            {
                TimeLimit = TimeSpan.FromMilliseconds(parser.TimeoutMs),
                Instructions = 2_000_000,
                OutputCharacters = 16_384,
            };
            var runner = new PluginRunner(package, host, new(StringComparer.Ordinal), limits, lifetime);
            try
            {
                var result = await runner.RunCardParserAsync(card, lang, parser.TimeoutMs, lifetime.Token).ConfigureAwait(false);
                if (result is not null)
                    matches.Add(new CardParserMatch(package.Manifest.Id, package.Manifest.Name, package.ReadIcon(), result));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                matches.Add(new CardParserMatch(package.Manifest.Id, package.Manifest.Name, package.ReadIcon(), null,
                    "Parser timed out or exceeded its instruction limit."));
            }
            catch (Exception ex)
            {
                matches.Add(new CardParserMatch(package.Manifest.Id, package.Manifest.Name, package.ReadIcon(), null, ex.Message));
            }
        }
        return matches;
    }

    public async Task<string> RunAsync(string id, string actionId, string arguments, PluginHost host,
        PluginRunLimits? limits = null, CancellationToken ct = default)
    {
        limits?.Validate();
        await RunGate.WaitAsync(ct).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var succeeded = false;
        try
        {
            PluginPackage package;
            Dictionary<string, string> data;
            lock (_sync)
            {
                var installation = Find(Load(), id);
                if (!installation.Enabled) throw new InvalidOperationException("Plugin is disabled. Review and enable its exact fingerprint first.");
                package = PluginPackage.Read(Convert.FromBase64String(installation.Archive));
                data = new(installation.Data, StringComparer.Ordinal);
                _active = lifetime;
                _activeId = id;
            }
            var action = package.Manifest.Actions.FirstOrDefault(a => a.Id == actionId)
                ?? throw new ArgumentException("Unknown plugin action: " + actionId);
            var runLimits = limits ?? new PluginRunLimits { TimeLimit = TimeSpan.FromSeconds(action.TimeoutSeconds) };
            runLimits.Validate();
            lifetime.CancelAfter(runLimits.TimeLimit);
            var inputs = action.ParseArguments(arguments);
            if (package.Manifest.Permissions.Contains(PluginPermissions.LibraryWrite, StringComparer.Ordinal)
                && host.PrepareLibraryWrite is { } prepareLibrary)
                await prepareLibrary(lifetime.Token).ConfigureAwait(false);
            if (package.Manifest.Permissions.Contains(PluginPermissions.Mfkey32, StringComparer.Ordinal) && host.KeyRecovery is null)
                throw new NotSupportedException("Key recovery is unavailable in this host.");
            if (package.Manifest.Permissions.Contains(PluginPermissions.KnownKeysWrite, StringComparer.Ordinal))
            {
                if (host.PrepareKnownKeys is null || host.RememberMifareKeys is null)
                    throw new NotSupportedException("Known-key storage is unavailable in this host.");
                // Fail before touching a slot if the database cannot be opened or migrated.
                await host.PrepareKnownKeys(lifetime.Token).ConfigureAwait(false);
            }
            var runner = new PluginRunner(package, host, data, runLimits, lifetime);
            string? result = null;
            async Task Execute() => result = await runner.RunAsync(actionId, inputs, lifetime.Token).ConfigureAwait(false);
            // Resolve the host link once. A run never silently moves to a replacement connection.
            if (package.Manifest.Permissions.Any(p => p is PluginPermissions.DeviceRead or PluginPermissions.DeviceWrite))
            {
                var connection = host.Connection() ?? throw new InvalidOperationException("Connect to a Chameleon before running this plugin.");
                runner.Connection = connection;
                void OnDisconnected(Exception? _) => lifetime.Cancel();
                connection.Disconnected += OnDisconnected;
                try { await connection.RunExclusiveAsync(Execute, lifetime.Token).ConfigureAwait(false); }
                finally { connection.Disconnected -= OnDisconnected; }
            }
            else await Execute().ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            lock (_sync)
            {
                var registry = Load();
                var installation = Find(registry, id);
                if (!installation.Enabled) throw new OperationCanceledException(lifetime.Token);
                if (package.Manifest.Permissions.Contains(PluginPermissions.Storage, StringComparer.Ordinal))
                {
                    installation.Data = data;
                    Save(registry);
                }
            }
            succeeded = true;
            return result!;
        }
        catch (PluginDialogCancelledException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Plugin stopped: its execution limit was reached, it was disabled, or the device disconnected.");
        }
        finally
        {
            lock (_sync) { _active = null; _activeId = null; }
            try { host.Dialogs?.CompleteInvocation(succeeded); }
            finally { RunGate.Release(); }
        }
    }

    private void EnsureIdle(string id)
    {
        if (_activeId == id) throw new InvalidOperationException("Stop the plugin before replacing or removing it.");
    }

    private static PluginInstallation Find(PluginRegistry registry, string id) => registry.Plugins.TryGetValue(id, out var installation)
        ? installation : throw new ArgumentException("Plugin is not installed: " + id);
    private static PluginInfo Info(PluginInstallation installation)
    {
        var package = PluginPackage.Read(Convert.FromBase64String(installation.Archive));
        return new(package.Manifest, package.Sha256, installation.Enabled, installation.PreviousArchive is not null)
        {
            IconData = package.ReadIcon(),
        };
    }

    private PluginRegistry Load()
    {
        var text = store.Read(StoreKey);
        if (text is null) return new();
        if (Encoding.UTF8.GetByteCount(text) > MaxRegistryBytes) throw new InvalidDataException("Plugin registry size limit exceeded.");
        var registry = JsonSerializer.Deserialize(text, PluginJsonContext.Default.PluginRegistry)
            ?? throw new InvalidDataException("Invalid plugin registry.");
        if (registry.Version != 1 || registry.Plugins is null || registry.Plugins.Count > 32
            || registry.Plugins.Any(p => !PluginManifest.IsIdentifier(p.Key) || p.Value is null || p.Value.Data is null))
            throw new InvalidDataException("Unsupported or invalid plugin registry.");
        return registry;
    }

    private void Save(PluginRegistry registry)
    {
        if (registry.Plugins.Count > 32) throw new InvalidOperationException("At most 32 plugins may be installed.");
        var text = JsonSerializer.Serialize(registry, PluginJsonContext.Default.PluginRegistry);
        if (Encoding.UTF8.GetByteCount(text) > MaxRegistryBytes) throw new InvalidOperationException("Plugin storage limit of 4 MiB exceeded. Remove an unused plugin first.");
        store.Write(StoreKey, text);
    }
}

public sealed record PluginRunLimits
{
    public TimeSpan TimeLimit { get; init; } = TimeSpan.FromSeconds(30);
    public long Instructions { get; init; } = 5_000_000;
    public int OutputCharacters { get; init; } = 100_000;
    internal void Validate()
    {
        if (TimeLimit <= TimeSpan.Zero || TimeLimit > TimeSpan.FromMinutes(30)
            || Instructions is < 1000 or > 50_000_000 || OutputCharacters is < 1 or > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(PluginRunLimits));
    }
}
