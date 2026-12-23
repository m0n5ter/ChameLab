using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

[Collection(AppSettingsCollection.Name)]
public class KeyRecoveryPanelTests
{
    [Fact]
    public void Mfkey32IsAvailableForConnectedClassicCardWithoutLoadedSlot()
    {
        var store = new MemoryKeyValueStore();
        var library = new CardLibrary(store);
        var card = new CardSave { Name = "Source", Tag = TagSpecificType.Mifare1024, Uid = [1, 2, 3, 4], Sak = 8, Atqa = [4, 0] };
        library.Add(card);
        var vm = new CardsViewModel(new DeviceService([]), library, new DictionaryLibrary(store));
        vm.OpenCard(card.Id);
        Assert.False(vm.CanRunMfkey32);
        typeof(CardsViewModel).GetProperty(nameof(CardsViewModel.IsConnected))!.SetValue(vm, true);
        Assert.Empty(vm.SlotTargets);
        Assert.True(vm.CanRunMfkey32);
        Assert.True(vm.Mfkey32Command.CanExecute(null));
        Assert.False(vm.Mfkey32.IsOpen);
        typeof(PageViewModelBase).GetProperty(nameof(CardsViewModel.IsBusy))!.SetValue(vm, true);
        Assert.False(vm.CanRunMfkey32);
        Assert.False(vm.Mfkey32Command.CanExecute(null));
    }

    [Fact]
    public void KeySearchPreferencesPersistAllChoicesAndShareAcrossReadAndWritePanels()
    {
        var original = AppSettings.Get(MifareKeySearchSettingsViewModel.SettingsKey);
        try
        {
            AppSettings.Set(MifareKeySearchSettingsViewModel.SettingsKey, null);
            var settings = new MifareKeySearchSettingsViewModel { AllSectors = true, FromBeginning = true, Sequential = true };
            settings.OneSector = true;
            settings.FromSelected = true;
            settings.Random = true;
            settings.OneSector = false; // Radio unchecking must not reset a selection.
            var reloaded = new MifareKeySearchSettingsViewModel();
            Assert.Equal(new MifareKeySearchOptions(MifareKeySearchMethod.OneSector,
                MifareKeySearchStart.Selected, MifareKeySearchOrder.Random, 7), reloaded.CreateOptions(7));
            var saved = System.Text.Json.Nodes.JsonNode.Parse(AppServices.Store.Read("settings")!)!;
            Assert.Equal("OneSector", saved[MifareKeySearchSettingsViewModel.SettingsKey]!["method"]!.GetValue<string>());
            Assert.Equal("Selected", saved[MifareKeySearchSettingsViewModel.SettingsKey]!["start"]!.GetValue<string>());
            Assert.Equal("Random", saved[MifareKeySearchSettingsViewModel.SettingsKey]!["sectorOrder"]!.GetValue<string>());
            var store = new MemoryKeyValueStore();
            var cards = new CardsViewModel(new DeviceService([]), new CardLibrary(store), new DictionaryLibrary(store));
            Assert.Same(cards.KeySearchSettings, cards.WriteRecovery.KeySearchSettings);
        }
        finally { AppSettings.Set(MifareKeySearchSettingsViewModel.SettingsKey, original); }
    }

    [Fact]
    public void KeySearchOldDefaultsMigrateOnlyOnce()
    {
        var original = AppSettings.Get(MifareKeySearchSettingsViewModel.SettingsKey);
        try
        {
            AppSettings.Set(MifareKeySearchSettingsViewModel.SettingsKey,
                System.Text.Json.Nodes.JsonNode.Parse("{\"method\":\"AllSectors\",\"start\":\"Beginning\",\"sectorOrder\":\"Sequential\"}"));
            var settings = new MifareKeySearchSettingsViewModel();
            Assert.Equal(new MifareKeySearchOptions(MifareKeySearchMethod.OneSector,
                MifareKeySearchStart.Selected, MifareKeySearchOrder.Random, 7), settings.CreateOptions(7));
            var saved = System.Text.Json.Nodes.JsonNode.Parse(AppServices.Store.Read("settings")!)!;
            Assert.True(saved[MifareKeySearchSettingsViewModel.SettingsKey]!["oneSectorDefaultsMigrated"]!.GetValue<bool>());

            settings.AllSectors = true;
            settings.FromBeginning = true;
            settings.Sequential = true;
            Assert.Equal(new MifareKeySearchOptions(), new MifareKeySearchSettingsViewModel().CreateOptions(0));
        }
        finally { AppSettings.Set(MifareKeySearchSettingsViewModel.SettingsKey, original); }
    }

    [Theory]
    [InlineData(MifareKeySearchMethod.SingleKey, MifareKeySearchStart.Beginning, MifareKeySearchOrder.Sequential)]
    [InlineData(MifareKeySearchMethod.OneSector, MifareKeySearchStart.Beginning, MifareKeySearchOrder.Sequential)]
    [InlineData(MifareKeySearchMethod.AllSectors, MifareKeySearchStart.Selected, MifareKeySearchOrder.Sequential)]
    [InlineData(MifareKeySearchMethod.AllSectors, MifareKeySearchStart.Beginning, MifareKeySearchOrder.Random)]
    public void KeySearchMigrationPreservesCustomChoices(MifareKeySearchMethod method,
        MifareKeySearchStart start, MifareKeySearchOrder order)
    {
        var original = AppSettings.Get(MifareKeySearchSettingsViewModel.SettingsKey);
        try
        {
            AppSettings.Set(MifareKeySearchSettingsViewModel.SettingsKey, new System.Text.Json.Nodes.JsonObject
            {
                ["method"] = method.ToString(), ["start"] = start.ToString(), ["sectorOrder"] = order.ToString(),
            });
            var expected = new MifareKeySearchOptions(method, start, order, 7);
            Assert.Equal(expected, new MifareKeySearchSettingsViewModel().CreateOptions(7));
            Assert.True(AppSettings.Get(MifareKeySearchSettingsViewModel.SettingsKey)!["oneSectorDefaultsMigrated"]!.GetValue<bool>());
            Assert.Equal(expected, new MifareKeySearchSettingsViewModel().CreateOptions(7));
        }
        finally { AppSettings.Set(MifareKeySearchSettingsViewModel.SettingsKey, original); }
    }

    [Fact]
    public void KeySearchPreferencesRecoverDefaultsFromInvalidSavedValues()
    {
        var original = AppSettings.Get(MifareKeySearchSettingsViewModel.SettingsKey);
        try
        {
            AppSettings.Set(MifareKeySearchSettingsViewModel.SettingsKey,
                System.Text.Json.Nodes.JsonNode.Parse("{\"method\":\"99\",\"start\":true,\"sectorOrder\":\"invalid\"}"));
            Assert.Equal(new MifareKeySearchOptions(MifareKeySearchMethod.OneSector,
                MifareKeySearchStart.Selected, MifareKeySearchOrder.Random),
                new MifareKeySearchSettingsViewModel().CreateOptions(0));
        }
        finally { AppSettings.Set(MifareKeySearchSettingsViewModel.SettingsKey, original); }
    }

    [Theory]
    [InlineData(true, "Проверка ключа 3/10")]
    [InlineData(false, "Сектор 39A · ключ 3 из 10")]
    public void KeySearchDetailDistinguishesBatchFromSectorProgress(bool batch, string expected)
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
        try
        {
            var store = new MemoryKeyValueStore();
            var cards = new CardLibrary(store);
            var card = new CardSave { Name = "Source", Tag = TagSpecificType.Mifare4096, Uid = [1, 2, 3, 4], Sak = 0x18, Atqa = [2, 0] };
            cards.Add(card);
            var vm = new CardsViewModel(new DeviceService([]), cards, new DictionaryLibrary(store));
            vm.OpenCard(card.Id);
            var progress = new MifareKeyProgress(39, MfKeyType.A, MifareKeyPhase.Searching, 2, 10, null) { IsBatch = batch };

            typeof(CardsViewModel).GetMethod("OnDumpKey", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [progress]);
            Assert.Equal(expected, vm.DumpProgressDetail);
            Assert.Equal(KeyCellState.Searching, vm.DumpSectors[39].KeyAState);

            vm.WriteRecovery.PreviewWrite(card.Tag);
            vm.WriteRecovery.ApplyKey(progress);
            Assert.Equal(expected, vm.WriteRecovery.DumpProgressDetail);
            Assert.Equal(KeyCellState.Searching, vm.WriteRecovery.DumpSectors[39].KeyAState);
        }
        finally { CultureInfo.CurrentUICulture = previousCulture; }
    }

    [Fact]
    public void DictionaryChangesMergeAcrossWindowsAndPreserveUnavailableDictionaries()
    {
        const string setting = "dumpUncheckedDictionaries";
        var original = AppSettings.Get(setting);
        try
        {
            var store = new MemoryKeyValueStore();
            var dictionaries = new DictionaryLibrary(store);
            var first = new KeyDictionary { Name = "First" };
            var second = new KeyDictionary { Name = "Second" };
            dictionaries.AddRange([first, second]);
            CardsViewModel Window(DictionaryLibrary library) =>
                new(new DeviceService([]), new CardLibrary(store), library);
            var window = Window(dictionaries);
            var otherWindow = Window(dictionaries);

            window.DumpKeySources.Single(s => s.Id == first.Id).IsSelected = false;
            otherWindow.DumpKeySources.Single(s => s.Id == second.Id).IsSelected = false;
            // A temporarily empty library must not prune either saved choice.
            var emptyWindow = Window(new DictionaryLibrary(new MemoryKeyValueStore()));
            var builtIn = emptyWindow.DumpKeySources.Single(s => s.Id == DumpKeySourceViewModel.BuiltInId);
            builtIn.IsSelected = !builtIn.IsSelected;

            var reloaded = Window(new DictionaryLibrary(store));
            Assert.False(reloaded.DumpKeySources.Single(s => s.Id == first.Id).IsSelected);
            Assert.False(reloaded.DumpKeySources.Single(s => s.Id == second.Id).IsSelected);
            var saved = System.Text.Json.Nodes.JsonNode.Parse(AppServices.Store.Read("settings")!)!;
            var ids = saved[setting]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
            Assert.Contains(first.Id, ids);
            Assert.Contains(second.Id, ids);
        }
        finally { AppSettings.Set(setting, original); }
    }

    [Fact]
    public void KnownKeySelectionIsSharedAndSurvivesResetAndRecreation()
    {
        const string setting = "dumpUncheckedDictionaries";
        var original = AppSettings.Get(setting);
        try
        {
            var store = new MemoryKeyValueStore();
            var library = new DictionaryLibrary(store);
            CardsViewModel Window() => new(new DeviceService([]), new CardLibrary(store), library);
            var vm = Window();
            vm.DumpKeySources.Single(s => s.IsKnownCardKeys).IsSelected = true;
            vm.WriteRecovery.DumpKeySources.Single(s => s.IsKnownCardKeys).IsSelected = false;
            Assert.False(vm.DumpKeySources.Single(s => s.IsKnownCardKeys).IsSelected);
            vm.WriteRecovery.Reset();
            Assert.False(vm.WriteRecovery.DumpKeySources.Single(s => s.IsKnownCardKeys).IsSelected);
            var reloaded = Window();
            Assert.False(reloaded.DumpKeySources.Single(s => s.IsKnownCardKeys).IsSelected);
            Assert.False(reloaded.WriteRecovery.DumpKeySources.Single(s => s.IsKnownCardKeys).IsSelected);
            vm.DumpKeySources.Single(s => s.IsKnownCardKeys).IsSelected = true;
            Assert.True(vm.WriteRecovery.DumpKeySources.Single(s => s.IsKnownCardKeys).IsSelected);
        }
        finally { AppSettings.Set(setting, original); }
    }

    [Fact]
    public void DetachedSourcesCannotOverwriteSelectionAfterListRebuild()
    {
        const string setting = "dumpUncheckedDictionaries";
        var original = AppSettings.Get(setting);
        try
        {
            var store = new MemoryKeyValueStore();
            var library = new DictionaryLibrary(store);
            var dictionary = new KeyDictionary { Name = "Test" };
            library.Add(dictionary);
            var vm = new CardsViewModel(new DeviceService([]), new CardLibrary(store), library);
            var old = vm.DumpKeySources.Single(s => s.Id == dictionary.Id);
            old.IsSelected = false;
            // Rebuild synchronously, just as opening a different card does.
            typeof(CardsViewModel).GetMethod("RebuildKeySources",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, null);
            old.IsSelected = true;
            var reloaded = new CardsViewModel(new DeviceService([]), new CardLibrary(store), library);
            Assert.False(reloaded.DumpKeySources.Single(s => s.Id == dictionary.Id).IsSelected);
        }
        finally { AppSettings.Set(setting, original); }
    }

    [Fact]
    public void ActiveSectorDoesNotSwitchToPartialBetweenEveryBlock()
    {
        var row = new DumpSectorRow(0);
        row.BeginWrite([0, 1]);
        row.ApplyWrite(new MifareBlockProgress(0, 1, MifareBlockState.Reading));
        row.ApplyWrite(new MifareBlockProgress(0, 1, MifareBlockState.Read));
        Assert.Equal(SectorWriteState.Writing, row.WriteState);
        Assert.Equal(0.5, row.WriteProgress);
        row.ApplyWrite(new MifareBlockProgress(1, 1, MifareBlockState.Reading));
        Assert.Equal(SectorWriteState.Writing, row.WriteState);
        row.ApplyWrite(new MifareBlockProgress(1, 1, MifareBlockState.Read));
        Assert.Equal(SectorWriteState.Written, row.WriteState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Gen2WriteRequiresBothTargetKeysInEverySector(bool writeBlock0)
    {
        var originalGeneration = AppSettings.Get("cardsWriteGeneration");
        var originalBlock0 = AppSettings.Get("cardsWriteGen2Block0");
        try
        {
            var store = new MemoryKeyValueStore();
            var cards = new CardLibrary(store);
            var source = new CardSave
            {
                Name = "Source", Tag = TagSpecificType.MifareMini, Uid = [9, 8, 7, 6], Sak = 9, Atqa = [4, 0],
                Data = Enumerable.Range(0, 20).Select(MifareClassic.BlankBlock).ToList(),
            };
            cards.Add(source);
            var vm = new CardsViewModel(new DeviceService([]), cards, new DictionaryLibrary(store));
            vm.OpenCard(source.Id);
            vm.SelectedGeneration = MagicGeneration.Gen2;
            vm.WriteGen2Block0 = writeBlock0;
            typeof(CardsViewModel).GetProperty(nameof(CardsViewModel.IsConnected))!.SetValue(vm, true);
            vm.WriteCommand.Execute(null);
            Assert.False(vm.HasRequiredWriteKeys);
            Assert.False(vm.WriteNowCommand.CanExecute(null));
            Assert.True(vm.WriteRecovery.ShowRecoveryTools);
            Assert.True(vm.WriteRecovery.ShowDumpActions);
            Assert.True(vm.ShowMfkey32);
            Assert.False(vm.WriteRecovery.ShowMfkey32);
            Assert.False(vm.WriteRecovery.Mfkey32Command.CanExecute(null));

            var target = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
            typeof(MifareKeyRecoveryViewModel).GetProperty(nameof(MifareKeyRecoveryViewModel.Target))!
                .SetValue(vm.WriteRecovery, target);
            var key = Convert.FromHexString("112233445566");
            for (var sector = 0; sector < target.SectorCount; sector++)
            {
                target.KeyA[sector] = key;
                vm.WriteRecovery.ApplyKey(new MifareKeyProgress(sector, MfKeyType.A, MifareKeyPhase.Found, 1, 1, key));
            }
            Assert.False(vm.HasRequiredWriteKeys);
            for (var sector = 0; sector < target.SectorCount - 1; sector++)
            {
                target.KeyB[sector] = key;
                vm.WriteRecovery.ApplyKey(new MifareKeyProgress(sector, MfKeyType.B, MifareKeyPhase.Found, 1, 1, key));
            }
            Assert.False(vm.WriteNowCommand.CanExecute(null));
            Assert.NotNull(vm.WriteKeyHint);

            target.KeyB[^1] = key;
            vm.WriteRecovery.ApplyKey(new MifareKeyProgress(target.SectorCount - 1, MfKeyType.B,
                MifareKeyPhase.Found, 1, 1, key));
            Assert.True(vm.WriteRecovery.AllTargetKeysRecovered);
            Assert.True(vm.WriteNowCommand.CanExecute(null));
            Assert.Null(vm.WriteKeyHint);
            Assert.False(vm.WriteRecovery.ShowDumpActions);
            Assert.False(vm.WriteRecovery.ShowRecoveryTools);

            vm.WriteRecovery.PrepareWrite(source.Tag, source.ToMifareDump(), writeBlock0);
            Assert.True(vm.WriteRecovery.ShowRecoveryTools);
            Assert.False(vm.WriteRecovery.ShowDumpActions);
            vm.WriteRecovery.ApplyWriteProgress(new MifareBlockProgress(1, 1, MifareBlockState.Read));
            vm.WriteRecovery.ApplyWriteProgress(new MifareBlockProgress(2, 1, MifareBlockState.Reading));
            vm.WriteRecovery.FinishWrite();
            Assert.Equal(SectorWriteState.Partial, vm.WriteRecovery.DumpSectors[0].WriteState);
            Assert.True(vm.WriteNowCommand.CanExecute(null));
            Assert.True(vm.WriteRecovery.AllTargetKeysRecovered);
            Assert.False(vm.WriteRecovery.ShowRecoveryTools);
            Assert.False(vm.WriteRecovery.ShowDumpActions);
            vm.WriteRecovery.PrepareWrite(source.Tag, source.ToMifareDump(), writeBlock0, resume: true);
            Assert.Equal(1.0 / (writeBlock0 ? 4 : 3), vm.WriteRecovery.DumpSectors[0].WriteProgress);
            vm.WriteRecovery.ApplyWriteProgress(new MifareBlockProgress(0, 20, MifareBlockState.Read));
            vm.WriteRecovery.FinishWrite();
            Assert.All(vm.WriteRecovery.DumpSectors, sector => Assert.Equal(SectorWriteState.Written, sector.WriteState));
            Assert.True(vm.WriteNowCommand.CanExecute(null));
            Assert.False(vm.WriteRecovery.ShowRecoveryTools);
            Assert.False(vm.WriteRecovery.ShowDumpActions);
            Assert.Null(vm.WriteKeyHint);
            typeof(CardsViewModel).GetProperty(nameof(CardsViewModel.IsWriteSuccessful))!.SetValue(vm, true);
            Assert.False(vm.WriteNowCommand.CanExecute(null));
            Assert.True(vm.WriteAnotherCommand.CanExecute(null));
            Assert.Equal("Close", vm.CancelWriteLabel);
            vm.WriteAnotherCommand.Execute(null);
            Assert.False(vm.IsWriteSuccessful);
            Assert.False(vm.WriteNowCommand.CanExecute(null));
            Assert.True(vm.WriteRecovery.ShowRecoveryTools);
            Assert.True(vm.WriteRecovery.ShowDumpActions);
            Assert.NotNull(vm.WriteKeyHint);
        }
        finally
        {
            AppSettings.Set("cardsWriteGeneration", originalGeneration);
            AppSettings.Set("cardsWriteGen2Block0", originalBlock0);
        }
    }

    [Theory]
    [InlineData(MagicGeneration.Gen1a)]
    [InlineData(MagicGeneration.Gen3)]
    public void OtherGenerationsDoNotRequireRecoveredTargetKeys(MagicGeneration generation)
    {
        var original = AppSettings.Get("cardsWriteGeneration");
        try
        {
            var store = new MemoryKeyValueStore();
            var cards = new CardLibrary(store);
            var source = new CardSave { Name = "Source", Tag = TagSpecificType.Mifare1024, Uid = [1, 2, 3, 4], Sak = 8, Atqa = [4, 0] };
            cards.Add(source);
            var vm = new CardsViewModel(new DeviceService([]), cards, new DictionaryLibrary(store));
            vm.OpenCard(source.Id);
            vm.SelectedGeneration = generation;
            typeof(CardsViewModel).GetProperty(nameof(CardsViewModel.IsConnected))!.SetValue(vm, true);
            Assert.True(vm.HasRequiredWriteKeys);
            Assert.True(vm.WriteNowCommand.CanExecute(null));
        }
        finally { AppSettings.Set("cardsWriteGeneration", original); }
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 4)]
    public void SectorProgressExcludesBlock0WhenItIsSkipped(bool enabled, int count)
    {
        var session = new MifareKeyRecoveryViewModel(() => null,
            new DictionaryLibrary(new MemoryKeyValueStore()), () => [], () => [], work => work());
        session.PrepareWrite(TagSpecificType.Mifare1024, writeBlock0: enabled);
        for (var block = 1; block <= 3; block++)
            session.ApplyWriteProgress(new MifareBlockProgress(block, 1, MifareBlockState.Read));

        Assert.Equal(enabled ? SectorWriteState.Partial : SectorWriteState.Written, session.DumpSectors[0].WriteState);
        Assert.Contains($"3/{count} blocks written", session.DumpSectors[0].WriteText);
    }

    [Fact]
    public void Gen2Block0OptionDefaultsOffAndPersistsInSettings()
    {
        const string setting = "cardsWriteGen2Block0";
        var original = AppSettings.Get(setting);
        CardsViewModel Create() => new(new DeviceService([]), new CardLibrary(new MemoryKeyValueStore()),
            new DictionaryLibrary(new MemoryKeyValueStore()));
        try
        {
            AppSettings.Set(setting, null);
            var vm = Create();
            Assert.False(vm.WriteGen2Block0);
            vm.WriteGen2Block0 = true;
            Assert.True(AppSettings.Get(setting)!.GetValue<bool>());
            Assert.True(Create().WriteGen2Block0);
            vm.WriteGen2Block0 = false;
            Assert.False(Create().WriteGen2Block0);
        }
        finally { AppSettings.Set(setting, original); }
    }

    [Fact]
    public void LargeSectorWriteProgressCountsOnlySelectedBlocksAndRetainsErrors()
    {
        var row = new DumpSectorRow(32);
        row.BeginWrite([128, 143]);
        Assert.Equal(SectorWriteState.Pending, row.WriteState);
        row.ApplyWrite(new MifareBlockProgress(128, 1, MifareBlockState.Read));
        Assert.Equal(SectorWriteState.Partial, row.WriteState);
        Assert.Equal(0.5, row.WriteProgress);
        row.ApplyWrite(new MifareBlockProgress(143, 1, MifareBlockState.Reading));
        Assert.Equal(SectorWriteState.Writing, row.WriteState);
        row.ApplyWrite(new MifareBlockProgress(143, 1, MifareBlockState.ReadError));
        Assert.Equal(SectorWriteState.Error, row.WriteState);
        Assert.Contains("1 failed", row.WriteText);
        row.StopWrite();
        Assert.Equal(SectorWriteState.Error, row.WriteState);
        Assert.Equal(0.5, row.WriteProgress);
        Assert.Equal(KeyCellState.Unknown, row.KeyAState);
        Assert.Equal(KeyCellState.Unknown, row.KeyBState);
    }

    [Fact]
    public void StoppingWriteDoesNotCountUnconfirmedBlockAsWritten()
    {
        var row = new DumpSectorRow(0);
        row.BeginWrite([0, 1, 2, 3]);
        row.ApplyWrite(new MifareBlockProgress(0, 1, MifareBlockState.Read));
        row.ApplyWrite(new MifareBlockProgress(1, 1, MifareBlockState.Reading));
        row.StopWrite();
        Assert.Equal(SectorWriteState.Partial, row.WriteState);
        Assert.Equal(0.25, row.WriteProgress);
        Assert.Contains("1/4 blocks written", row.WriteText);
    }

    [Theory]
    [InlineData(MagicGeneration.Gen1a, TagSpecificType.MifareMini, MifareClassicType.Mini, 5)]
    [InlineData(MagicGeneration.Gen2, TagSpecificType.MifareMini, MifareClassicType.Mini, 5)]
    [InlineData(MagicGeneration.Gen3, TagSpecificType.MifareMini, MifareClassicType.Mini, 5)]
    [InlineData(MagicGeneration.Gen1a, TagSpecificType.Mifare1024, MifareClassicType.Classic1K, 16)]
    [InlineData(MagicGeneration.Gen2, TagSpecificType.Mifare1024, MifareClassicType.Classic1K, 16)]
    [InlineData(MagicGeneration.Gen3, TagSpecificType.Mifare1024, MifareClassicType.Classic1K, 16)]
    [InlineData(MagicGeneration.Gen1a, TagSpecificType.Mifare2048, MifareClassicType.Classic2K, 32)]
    [InlineData(MagicGeneration.Gen2, TagSpecificType.Mifare2048, MifareClassicType.Classic2K, 32)]
    [InlineData(MagicGeneration.Gen3, TagSpecificType.Mifare2048, MifareClassicType.Classic2K, 32)]
    [InlineData(MagicGeneration.Gen1a, TagSpecificType.Mifare4096, MifareClassicType.Classic4K, 40)]
    [InlineData(MagicGeneration.Gen2, TagSpecificType.Mifare4096, MifareClassicType.Classic4K, 40)]
    [InlineData(MagicGeneration.Gen3, TagSpecificType.Mifare4096, MifareClassicType.Classic4K, 40)]
    public void AllMagicGenerationsPreviewSectorsAndKeepSparseWriteResults(
        MagicGeneration generation, TagSpecificType tag, MifareClassicType type, int sectors)
    {
        var session = new MifareKeyRecoveryViewModel(() => null,
            new DictionaryLibrary(new MemoryKeyValueStore()), () => [], () => [], work => work());
        session.SetGeneration(generation);
        var source = new MifareDump(type);
        source.SetBlock(0, new byte[16]);
        source.SetBlock(3, new byte[16]);
        session.PreviewWrite(tag, source);
        Assert.Equal(sectors, session.DumpSectors.Count);
        Assert.False(session.IsDumpRunning);
        Assert.Equal(generation != MagicGeneration.Gen1a, session.ShowRecoveryTools);
        Assert.Equal(generation == MagicGeneration.Gen1a, session.ShowWriteProgress);
        session.PrepareWrite(tag, source);
        Assert.True(session.ShowWriteProgress);
        Assert.Equal(sectors, session.DumpSectors.Count);
        session.ApplyWriteProgress(new MifareBlockProgress(0, 1, MifareBlockState.Read));
        session.ApplyWriteProgress(new MifareBlockProgress(3, 1, MifareBlockState.Read));
        session.FinishWrite();
        Assert.True(session.ShowWriteProgress);
        Assert.Equal(SectorWriteState.Written, session.DumpSectors[0].WriteState);
        Assert.Equal(1, session.DumpSectors[0].WriteProgress);
        Assert.All(session.DumpSectors.Skip(1), row => Assert.Equal(SectorWriteState.None, row.WriteState));
        session.PrepareWrite(tag, source);
        Assert.Equal(SectorWriteState.Pending, session.DumpSectors[0].WriteState);
    }

    [Fact]
    public void ReadingAndWritingShareDictionarySelectionButKeepSectorStateSeparate()
    {
        var store = new MemoryKeyValueStore();
        var cards = new CardLibrary(store);
        var dictionaries = new DictionaryLibrary(store);
        var card = new CardSave { Name = "Source", Tag = TagSpecificType.Mifare1024, Uid = [1, 2, 3, 4], Sak = 8, Atqa = [4, 0] };
        cards.Add(card);
        var vm = new CardsViewModel(new DeviceService([]), cards, dictionaries);
        vm.OpenCard(card.Id);
        var sourceData = vm.Form!.Build().Data.Select(Convert.ToHexString).ToArray();
        Assert.IsAssignableFrom<IKeyRecoveryContext>(vm);
        Assert.IsAssignableFrom<IKeyRecoveryContext>(vm.WriteRecovery);

        var readSource = vm.DumpKeySources.Single(s => s.Id == DumpKeySourceViewModel.BuiltInId);
        var writeSource = vm.WriteRecovery.DumpKeySources.Single(s => s.Id == DumpKeySourceViewModel.BuiltInId);
        Assert.Same(readSource, writeSource);
        var initialSelection = readSource.IsSelected;
        writeSource.IsSelected = !initialSelection;
        Assert.Equal(!initialSelection, readSource.IsSelected);
        writeSource.IsSelected = initialSelection;

        vm.WriteRecovery.PreviewWrite(card.Tag);
        vm.WriteRecovery.ApplyKey(new MifareKeyProgress(0, MfKeyType.A, MifareKeyPhase.Found, 1, 1,
            Convert.FromHexString("112233445566")));
        Assert.Equal(KeyCellState.Found, vm.WriteRecovery.DumpSectors[0].KeyAState);
        Assert.Equal(KeyCellState.Unknown, vm.DumpSectors[0].KeyAState);
        Assert.Equal(sourceData, vm.Form!.Build().Data.Select(Convert.ToHexString));
        vm.WriteRecovery.Reset();
        Assert.Empty(vm.WriteRecovery.DumpSectors);
        Assert.Equal(16, vm.DumpSectors.Count);
    }

    [Fact]
    public void SharedStopActionCancelsWritingAndClearsInterruptedSearchWhenFinished()
    {
        var stopped = 0;
        var session = new MifareKeyRecoveryViewModel(() => null,
            new DictionaryLibrary(new MemoryKeyValueStore()), () => [], () => [], work => work(),
            cancelWrite: () => stopped++);
        session.SetAvailability(true, false);
        session.PrepareWrite(TagSpecificType.Mifare4096);
        Assert.Equal(40, session.DumpSectors.Count);
        Assert.True(session.IsDumpRunning);
        Assert.False(session.CanOperate);
        session.ApplyKey(new MifareKeyProgress(32, MfKeyType.B, MifareKeyPhase.Searching, 2, 10, null));

        session.CancelDumpCommand.Execute(null);
        Assert.Equal(1, stopped);
        session.FinishWrite();

        Assert.False(session.IsDumpRunning);
        Assert.False(session.CanOperate);
        Assert.False(session.ShowDumpActions);
        Assert.False(session.ShowRecoveryTools);
        Assert.Null(session.Target);
        Assert.False(session.HasDumpKeyProgress);
        Assert.Equal(KeyCellState.Unknown, session.DumpSectors[32].KeyBState);
        Assert.False(session.ShowSkipSector);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SkipSectorActionIsSharedByReadAndWriteRecoveryAndPreservesFoundKeys(bool write)
    {
        var store = new MemoryKeyValueStore();
        var cards = new CardsViewModel(new DeviceService([]), new CardLibrary(store), new DictionaryLibrary(store));
        IKeyRecoveryContext panel = write ? cards.WriteRecovery : cards;
        Assert.False(panel.ShowSkipSector);
        Assert.False(panel.CanSkipSector);
        using var stop = new System.Threading.CancellationTokenSource();
        var control = new MifareSectorControl();
        var type = panel.GetType();
        type.GetField(write ? "_cts" : "_dumpCts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(panel, stop);
        type.GetField(write ? "_sectorControl" : "_dumpSectorControl", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(panel, control);
        panel.DumpSectors.Add(new DumpSectorRow(0));
        panel.DumpSectors.Add(new DumpSectorRow(1));
        panel.DumpSectors[0].ApplyKey(new(0, MfKeyType.A, MifareKeyPhase.Found, 1, 10, new byte[6]));
        panel.DumpSectors[0].ApplyKey(new(0, MfKeyType.B, MifareKeyPhase.Searching, 1, 10, null));
        using var pass = control.EnterPass([0, 1]);
        var scope0 = control.Watch(0);
        var refresh = type.GetMethod(write ? "Refresh" : "RaiseDumpToolbar", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        refresh.Invoke(panel, null);
        Assert.True(panel.ShowSkipSector);
        Assert.True(panel.CanSkipSector);
        Assert.True(panel.SkipSectorCommand.CanExecute(null));
        panel.SkipSectorCommand.Execute(null);
        Assert.True(control.IsDeferred(0));
        Assert.False(stop.IsCancellationRequested);
        Assert.True(panel.ShowSkipSector);
        Assert.False(panel.CanSkipSector);
        Assert.Equal(KeyCellState.Found, panel.DumpSectors[0].KeyAState);
        Assert.Equal(KeyCellState.Unknown, panel.DumpSectors[0].KeyBState);
        scope0.Dispose();

        pass.Complete(1);
        using var lastScope = control.Watch(0);
        refresh.Invoke(panel, null);
        Assert.False(control.IsDeferred(0));
        Assert.True(panel.ShowSkipSector);
        Assert.False(panel.CanSkipSector);
        Assert.False(panel.SkipSectorCommand.CanExecute(null));

        panel.CancelDumpCommand.Execute(null);
        Assert.True(stop.IsCancellationRequested);
    }

    [Fact]
    public void Block0WarningTracksTargetUidLengthAndGen2Block0Toggle()
    {
        var originalGen = AppSettings.Get("cardsWriteGeneration");
        var originalBlock0 = AppSettings.Get("cardsWriteGen2Block0");
        try
        {
            var store = new MemoryKeyValueStore();
            var cards = new CardLibrary(store);
            var source7B = new CardSave
            {
                Name = "7B UID",
                Tag = TagSpecificType.Mifare1024,
                Uid = Convert.FromHexString("04A1B2C3D4E5F6"),
                Sak = 0x08,
                Atqa = [0x44, 0x00],
            };
            cards.Add(source7B);
            var vm = new CardsViewModel(new DeviceService([]), cards, new DictionaryLibrary(store));
            vm.OpenCard(source7B.Id);
            vm.SelectedGeneration = MagicGeneration.Gen2;
            vm.WriteGen2Block0 = true;

            Assert.Null(vm.Block0Warning);
            Assert.False(vm.HasCriticalBlock0Warning);

            var target4B = new MifareDump(MifareClassicType.Classic1K, [1, 2, 3, 4], [0x04, 0x00], 0x08);
            typeof(MifareKeyRecoveryViewModel).GetProperty(nameof(MifareKeyRecoveryViewModel.Target))!
                .SetValue(vm.WriteRecovery, target4B);

            Assert.NotNull(vm.Block0Warning);
            Assert.True(vm.HasCriticalBlock0Warning);

            vm.WriteGen2Block0 = false;
            Assert.Null(vm.Block0Warning);
            Assert.False(vm.HasCriticalBlock0Warning);

            vm.SelectedGeneration = MagicGeneration.Gen1a;
            typeof(MifareKeyRecoveryViewModel).GetProperty(nameof(MifareKeyRecoveryViewModel.Target))!
                .SetValue(vm.WriteRecovery, target4B);
            Assert.NotNull(vm.Block0Warning);
            Assert.True(vm.HasCriticalBlock0Warning);
        }
        finally
        {
            AppSettings.Set("cardsWriteGeneration", originalGen);
            AppSettings.Set("cardsWriteGen2Block0", originalBlock0);
        }
    }
}
