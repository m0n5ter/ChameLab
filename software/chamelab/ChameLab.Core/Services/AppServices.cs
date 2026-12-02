using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ChameLab.Services.Sqlite;
using ChameLab.Transport;

namespace ChameLab.Services;

/// <summary>
/// Minimal composition root. Each platform head registers its transport
/// scanners (serial on desktop, BLE on mobile) before the Avalonia app starts;
/// the TCP scanner and the relay (shared devices) are always available.
/// </summary>
public static class AppServices
{
    private static DeviceService? _device;
    private static IKeyValueStore? _store;
    private static LibraryStore? _libraryStore;
    private static CardLibrary? _cards;
    private static DictionaryLibrary? _dictionaries;
    private static Sync.SyncService? _sync;
    private static IReadOnlyList<IDfuLocator> _dfu = Array.Empty<IDfuLocator>();
    private static IFeedbackPlayer? _feedback;
    public static IHardnestedEngine Hardnested { get; private set; } = new UnavailableHardnestedEngine();
    public static IKeyRecoveryEngine KeyRecovery { get; private set; } = new ManagedKeyRecoveryEngine();
    public static WakeLockService WakeLock { get; private set; } = new();

    /// <summary>The camera QR scanner of the platform; null where QR codes are read from images only.</summary>
    public static IQrCamera? QrCamera { get; private set; }

    public static DeviceService Device =>
        _device ??= Build(Enumerable.Empty<ITransportScanner>());

    /// <summary>Persistent app data; files under LocalApplicationData unless a head overrides it.</summary>
    public static IKeyValueStore Store => _store ??= new FileKeyValueStore();

    /// <summary>Platform SQLite driver factory (Native Microsoft.Data.Sqlite or Browser OPFS worker).</summary>
    public static ISqliteConnectionFactory? SqliteFactory { get; set; }

    /// <summary>Optional streaming JSON source override (Browser localStorage chunked reader).</summary>
    public static IStreamingJsonSource? StreamingJsonSource { get; set; }

    /// <summary>Optional fallback exporter for legacy raw data when Browser storage cannot be opened.</summary>
    public static Func<byte[]>? ExportLegacyBackup { get; set; }

    /// <summary>Raised when <see cref="Sync"/> has finished opening/reconciling after library readiness.</summary>
    public static event Action<Sync.SyncService>? SyncReady;

    public static LibraryStore LibraryStore =>
        _libraryStore ??= new LibraryStore(Store, jsonSource: StreamingJsonSource);

    public static CardLibrary Cards =>
        _cards ??= new CardLibrary(LibraryStore, ensureReadySync: false);

    public static DictionaryLibrary Dictionaries =>
        _dictionaries ??= new DictionaryLibrary(LibraryStore, ensureReadySync: false);

    /// <summary>Device sync of the libraries (set <see cref="Sync.SyncService.Ui"/> before the first use).</summary>
    public static Sync.SyncService Sync =>
        _sync ??= new Sync.SyncService(Store, Cards, Dictionaries, reconcileOnCurrentThread: true);

    /// <summary>
    /// Opens and migrates the SQLite library store (if needed) and reconciles saved sync state
    /// without blocking the UI thread.
    /// </summary>
    public static async Task<Sync.SyncService?> LoadLibrariesAsync()
    {
        await LibraryStore.OpenAndMigrateAsync().ConfigureAwait(false);
        return await EnsureSyncReadyAsync().ConfigureAwait(false);
    }

    /// <summary>Retries opening or migrating the SQLite library store after an error.</summary>
    public static async Task<Sync.SyncService?> RetryLibrariesAsync()
    {
        await LibraryStore.RetryAsync().ConfigureAwait(false);
        return await EnsureSyncReadyAsync().ConfigureAwait(false);
    }

    private static async Task<Sync.SyncService?> EnsureSyncReadyAsync()
    {
        if (!LibraryStore.IsReady) return null;
        if (_sync is null)
        {
            _sync = await global::ChameLab.Sync.SyncService.CreateAndReconcileAsync(Store, Cards, Dictionaries)
                .ConfigureAwait(false);
            SyncReady?.Invoke(_sync);
        }
        return _sync;
    }

    /// <summary>Sharing a local device over the internet through the relay.</summary>
    public static DeviceSharingService Sharing => field ??= new DeviceSharingService(Device, WakeLock);

    public static FirmwareUpdateService Firmware => field ??= new FirmwareUpdateService(Device, _dfu, WakeLock);

    /// <summary>Scan sounds and vibration; the desktop player unless a head registers its own.</summary>
    public static IFeedbackPlayer Feedback => _feedback ??= new DesktopFeedbackPlayer();

    /// <summary>
    /// Called by each platform entry point with its native scanners, the bootloader
    /// locators for the transports firmware can be installed over (USB serial, BLE),
    /// and its sound and vibration player.
    /// </summary>
    public static void Register(IEnumerable<ITransportScanner> platformScanners, IKeyValueStore? store = null,
        IEnumerable<IDfuLocator>? dfu = null, IFeedbackPlayer? feedback = null,
        IHardnestedEngine? hardnested = null, IKeyRecoveryEngine? keyRecovery = null,
        WakeLockService? wakeLock = null, IQrCamera? qrCamera = null)
    {
        _device = Build(platformScanners);
        if (store is not null)
        {
            _store = store;
            _libraryStore = null;
            _cards = null;
            _dictionaries = null;
            _sync = null;
        }
        _dfu = dfu?.ToList() ?? new List<IDfuLocator>();
        if (feedback is not null) _feedback = feedback;
        Hardnested = hardnested ?? new UnavailableHardnestedEngine();
        KeyRecovery = keyRecovery ?? new ManagedKeyRecoveryEngine();
        WakeLock = wakeLock ?? new WakeLockService();
        QrCamera = qrCamera;
    }

    private static DeviceService Build(IEnumerable<ITransportScanner> platformScanners)
    {
        var scanners = new List<ITransportScanner>(platformScanners) { new TcpScanner(), new RelayScanner() };
        return new DeviceService(scanners);
    }
}
