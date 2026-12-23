using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;

namespace ChameLab.Plugins;

public sealed record PluginHost(Func<ChameleonConnection?> Connection, TextWriter Output)
{
    public Func<CancellationToken, Task<IReadOnlyList<CardSummary>>>? ListCards { get; init; }
    public Func<string, CancellationToken, Task<CardSave?>>? GetCard { get; init; }
    public Func<CancellationToken, Task<IReadOnlyList<DictionarySummary>>>? ListDictionaries { get; init; }
    public Func<CancellationToken, Task<IReadOnlyList<string>>>? ListCardFolders { get; init; }
    public Func<CancellationToken, Task<IReadOnlyList<string>>>? ListDictionaryFolders { get; init; }
    public Func<string, CancellationToken, Task<KeyDictionary?>>? GetDictionary { get; init; }
    public Func<KeyDictionary, CancellationToken, Task>? SaveDictionary { get; init; }
    public Func<CancellationToken, Task<DictionaryLibrary>>? OpenDictionaryLibrary { get; init; }
    public Func<CancellationToken, Task>? PrepareLibraryWrite { get; init; }
    public Func<CardSave, CancellationToken, Task>? SaveCard { get; init; }
    public Func<string, string>? GetSetting { get; init; }
    public Func<string, string, CancellationToken, Task>? SetSetting { get; init; }
    public IKeyRecoveryEngine? KeyRecovery { get; init; }
    public IPluginDialogs? Dialogs { get; init; }
    public bool PreserveDeviceStateSubscription { get; init; }
    public Func<CancellationToken, Task>? PrepareKnownKeys { get; init; }
    public Func<byte[], IReadOnlyList<KnownMifareKey>, CancellationToken, Task>? RememberMifareKeys { get; init; }
    public Func<byte[], CancellationToken, Task<IReadOnlyList<byte[]>>>? GetKnownMifareKeys { get; init; }
    public Func<byte[], CancellationToken, Task<IReadOnlyList<KnownMifareKey>>>? GetKnownMifarePositions { get; init; }
    public Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<byte[]>>>? GetMifareDictionaryKeys { get; init; }

    /// <summary>Platform-neutral adapters for the app's live services, including the browser recovery worker.</summary>
    public static PluginHost Application(Func<ChameleonConnection?> connection, TextWriter output) => new(connection, output)
    {
        KeyRecovery = AppServices.KeyRecovery,
        GetCard = async (id, ct) =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!AppServices.Cards.IsReady) throw new InvalidOperationException(AppServices.Cards.LoadError ?? "Card library is not ready.");
            return await AppServices.Cards.GetCardAsync(id, ct).ConfigureAwait(false);
        },
        ListCardFolders = async ct =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!AppServices.Cards.IsReady) throw new InvalidOperationException(AppServices.Cards.LoadError ?? "Card library is not ready.");
            return await AppServices.Cards.GetFoldersAsync(ct).ConfigureAwait(false);
        },
        ListDictionaryFolders = async ct =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!AppServices.Dictionaries.IsReady) throw new InvalidOperationException(AppServices.Dictionaries.LoadError ?? "Dictionary library is not ready.");
            return await AppServices.Dictionaries.GetFoldersAsync(ct).ConfigureAwait(false);
        },
        PrepareLibraryWrite = async ct =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!AppServices.Cards.IsReady || !AppServices.Dictionaries.IsReady)
                throw new InvalidOperationException(AppServices.Cards.LoadError ?? AppServices.Dictionaries.LoadError ?? "Library is not ready.");
        },
        SaveCard = async (card, ct) =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            card.Name = await AppServices.Cards.FreeNameAsync(card.Name, ct).ConfigureAwait(false);
            await AppServices.Cards.AddAsync(card, ct).ConfigureAwait(false);
        },
        ListDictionaries = async ct =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            return await AppServices.Dictionaries.GetAllSummariesAsync(ct: ct).ConfigureAwait(false);
        },
        GetDictionary = async (id, ct) =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            var summary = await AppServices.Dictionaries.GetSummaryAsync(id, ct).ConfigureAwait(false);
            if (summary is { KeyCount: > 4096 }) throw new InvalidOperationException("Plugin dictionary reads are limited to 4096 keys.");
            return await AppServices.Dictionaries.GetDictionaryAsync(id, ct).ConfigureAwait(false);
        },
        SaveDictionary = async (dictionary, ct) =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            dictionary.Name = await AppServices.Dictionaries.FreeNameAsync(dictionary.Name, ct).ConfigureAwait(false);
            await AppServices.Dictionaries.AddAsync(dictionary, ct).ConfigureAwait(false);
        },
        OpenDictionaryLibrary = async ct =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!AppServices.Dictionaries.IsReady)
                throw new InvalidOperationException(AppServices.Dictionaries.LoadError ?? "Dictionary library is not ready.");
            return AppServices.Dictionaries;
        },
        GetSetting = key => key == "language" ? LocalizationService.LoadLanguage() : AppSettings.GetString("theme") ?? "Dark",
        SetSetting = (key, value, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            AppSettings.Set(key, value);
            return Task.CompletedTask;
        },
        ListCards = async ct =>
        {
            ct.ThrowIfCancellationRequested();
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            return await AppServices.Cards.GetAllSummariesAsync(ct).ConfigureAwait(false);
        },
        PrepareKnownKeys = async ct =>
        {
            ct.ThrowIfCancellationRequested();
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!AppServices.Dictionaries.KnownKeys.IsReady)
                throw new InvalidOperationException(AppServices.Dictionaries.KnownKeys.LoadError ?? "Known card keys are not ready.");
        },
        RememberMifareKeys = (uid, keys, ct) => AppServices.Dictionaries.KnownKeys.RememberPositionsAsync(
            uid, keys, TagSpecificType.Mifare1024, ct),
        GetKnownMifareKeys = async (uid, ct) =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return await AppServices.Dictionaries.KnownKeys.ForUidAsync(uid, ct).ConfigureAwait(false);
        },
        GetKnownMifarePositions = async (uid, ct) =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return await AppServices.Dictionaries.KnownKeys.PositionsForUidAsync(uid, ct).ConfigureAwait(false);
        },
        GetMifareDictionaryKeys = async (ids, ct) =>
        {
            await AppServices.LoadLibrariesAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return ids.Count == 0 ? [] : await AppServices.Dictionaries.GetKeysFromDictionariesAsync(ids, 6, ct).ConfigureAwait(false);
        },
    };
}
