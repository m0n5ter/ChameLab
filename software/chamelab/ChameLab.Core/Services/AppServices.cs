using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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
    private static CardLibrary? _cards;
    private static DictionaryLibrary? _dictionaries;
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

    public static CardLibrary Cards => _cards ??= new CardLibrary(Store);

    public static DictionaryLibrary Dictionaries => _dictionaries ??= new DictionaryLibrary(Store);

    /// <summary>Device sync of the libraries (set <see cref="Sync.SyncService.Ui"/> before the first use).</summary>
    public static Sync.SyncService Sync => field ??= new Sync.SyncService(Store, Cards, Dictionaries, reconcileOnCurrentThread: true);

    /// <summary>Loads the libraries and reconciles saved sync state before the GUI opens them.</summary>
    public static async Task<Sync.SyncService> LoadLibrariesAsync()
    {
        if (!OperatingSystem.IsBrowser())
            return await Task.Run(() => Sync).ConfigureAwait(false);

        // Browser storage belongs to the page thread. Build the libraries in batches before
        // publishing them, giving the dispatcher a turn even for a single large dictionary.
        var pause = new LibraryLoadYield();
        var store = Store;
        await pause.NextTurnAsync();
        var cards = _cards ?? await CardLibrary.LoadInBrowserAsync(store, pause);
        await pause.NextTurnAsync();
        var dictionaries = _dictionaries ?? await DictionaryLibrary.LoadInBrowserAsync(store, pause);
        await pause.NextTurnAsync();
        _cards = cards;
        _dictionaries = dictionaries;
        return Sync;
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
        if (store is not null) _store = store;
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
