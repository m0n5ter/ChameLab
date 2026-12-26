using System.Linq;
using ChameLab.Models;
using ChameLab.Services;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

[Collection(AppSettingsCollection.Name)]
public class NestedFolderTests
{
    [Fact]
    public void PathsAreCleanedUpAndNamesNeverHoldTheSeparator()
    {
        Assert.Equal("Work/Doors", FolderPath.Normalize(" Work / Doors "));
        Assert.Equal("Work/Doors", FolderPath.Normalize("/Work//Doors/"));
        Assert.Equal(string.Empty, FolderPath.Normalize(" / "));
        Assert.Equal("In-Out", FolderPath.NormalizeName(" In/Out "));
        Assert.Equal(new string('x', FolderPath.MaxNameLength), FolderPath.NormalizeName(new string('x', 80)));
        Assert.True(FolderPath.IsWithin("Work/Doors", "work"));
        Assert.False(FolderPath.IsWithin("Workshop", "Work"));
        Assert.Equal("Home/Doors/Back", FolderPath.Rebase("Work/Doors/Back", "Work", "Home"));
    }

    [Fact]
    public void FoldersNestAndListInTreeOrder()
    {
        var library = new CardLibrary(new MemoryKeyValueStore());
        library.AddFolder("Folder 10");
        library.AddFolder("Work/Doors/Back");
        library.AddFolder("Folder 2/Inside");
        library.AddFolder("work/Gates");

        Assert.Equal(["Folder 2", "Folder 2/Inside", "Folder 10", "Work", "Work/Doors", "Work/Doors/Back", "Work/Gates"],
            library.Folders);
        Assert.Null(library.AddFolder("WORK/doors"));
    }

    [Fact]
    public void OlderNamesWithTheSeparatorLoadAsNestedFolders()
    {
        var store = new MemoryKeyValueStore();
        store.Write("cards", """[{"id":"c1","uid":"01 02 03 04","name":"Office","folder":"Work / Doors"}]""");
        store.Write("cardFolders", """["Work / Doors","Empty"]""");

        var library = new CardLibrary(store);

        Assert.Equal(["Empty", "Work", "Work/Doors"], library.Folders);
        Assert.Equal("Work/Doors", library.Cards[0].Folder);
    }

    [Fact]
    public void RenamingAndMovingRefileWhatIsInside()
    {
        var store = new MemoryKeyValueStore();
        var library = new CardLibrary(store);
        library.Add(new CardSave { Name = "Back door", Folder = "Work/Doors/Back" });
        library.Add(new CardSave { Name = "Front door", Folder = "Work/Doors" });
        library.AddFolder("Home/Doors");

        Assert.Equal("Work/Entrances", library.RenameFolder("Work/Doors", "Entrances"));
        Assert.Equal(["Home", "Home/Doors", "Work", "Work/Entrances", "Work/Entrances/Back"], library.Folders);
        Assert.Equal(["Work/Entrances/Back", "Work/Entrances"], library.Cards.Select(c => c.Folder));

        // A folder beside it has the name; only the spelling of its own may change.
        Assert.Null(library.RenameFolder("Work", "home"));
        Assert.Equal("Work/entrances", library.RenameFolder("Work/Entrances", "entrances"));

        // Not into itself or a folder of its own; not where a folder has its name.
        Assert.Null(library.MoveFolder("Work", "Work/entrances/Back"));
        library.AddFolder("Home/Back");
        Assert.Null(library.MoveFolder("Work/entrances/Back", "Home"));
        library.RemoveFolder("Home/Back");
        Assert.Equal("Home/entrances", library.MoveFolder("Work/entrances", "Home"));
        Assert.Equal(["Home", "Home/Doors", "Home/entrances", "Home/entrances/Back", "Work"], library.Folders);
        Assert.Equal(["Home/entrances/Back", "Home/entrances"], library.Cards.Select(c => c.Folder));
        Assert.Equal("Back", library.MoveFolder("Home/entrances/Back", string.Empty));

        // Saved: a reload sees the same.
        var reloaded = new CardLibrary(store);
        Assert.Equal(library.Folders, reloaded.Folders);
        Assert.Equal(["Back", "Home/entrances"], reloaded.Cards.Select(c => c.Folder));
    }

    [Fact]
    public void DeletingAFolderMovesItsCardsUpALevel()
    {
        var library = new CardLibrary(new MemoryKeyValueStore());
        library.Add(new CardSave { Name = "Back door", Folder = "Work/Doors/Back" });
        library.Add(new CardSave { Name = "Front door", Folder = "Work/Doors" });
        library.Add(new CardSave { Name = "Badge", Folder = "Work" });

        library.RemoveFolder("Work/Doors");

        Assert.Equal(["Work"], library.Folders);
        Assert.All(library.Cards, c => Assert.Equal("Work", c.Folder));
    }

    [Fact]
    public void DictionariesKeepTheirFoldersAndEmptyFolders()
    {
        var store = new MemoryKeyValueStore();
        var library = new DictionaryLibrary(store);
        library.Add(new KeyDictionary { Name = "Hotel", Folder = "Travel/Hotels", Keys = [[1, 2, 3, 4, 5, 6]] });
        library.AddFolder("Empty");

        var reloaded = new DictionaryLibrary(store);

        Assert.Equal(["Empty", "Travel", "Travel/Hotels"], reloaded.Folders);
        Assert.Equal("Travel/Hotels", reloaded.Dictionaries[0].Folder);
        Assert.Equal("Travel/Hotels", KeyDictionary.FromJson(reloaded.Dictionaries[0].ToJson()).Folder);

        reloaded.RemoveFolder("Travel");
        Assert.Equal(["Empty"], reloaded.Folders);
        Assert.Equal(string.Empty, reloaded.Dictionaries[0].Folder);
    }

    [Fact]
    public void BackupsKeepEmptyFolders()
    {
        var cards = new CardLibrary(new MemoryKeyValueStore());
        var dicts = new DictionaryLibrary(new MemoryKeyValueStore());
        cards.AddFolder("Work/Doors");
        dicts.AddFolder("Travel");
        var backup = BackupService.Export(cards, dicts);

        var cardsBack = new CardLibrary(new MemoryKeyValueStore());
        var dictsBack = new DictionaryLibrary(new MemoryKeyValueStore());
        BackupService.Import(backup, cardsBack, dictsBack);

        Assert.Equal(["Work", "Work/Doors"], cardsBack.Folders);
        Assert.Equal(["Travel"], dictsBack.Folders);
    }

    [Fact]
    public void DictionariesPageListsTheFolderShownAndFilesNewOnesThere()
    {
        var store = new MemoryKeyValueStore();
        var library = new DictionaryLibrary(store);
        library.Add(new KeyDictionary { Name = "Loose", Keys = [[1, 2, 3, 4, 5, 6]] });
        library.Add(new KeyDictionary { Name = "Hotel", Folder = "Travel/Hotels", Keys = [[1, 2, 3, 4, 5, 7]] });
        var vm = new DictionariesViewModel(library, new CardLibrary(store));

        Assert.Equal(["Loose"], vm.Dictionaries.Select(d => d.Name));
        Assert.Equal(["Travel"], vm.FolderTree.Subfolders.Select(f => f.Name));
        Assert.Equal(1, vm.FolderTree.Subfolders[0].Count);

        vm.ShowFolder(vm.FolderTree.Subfolders[0]);
        Assert.Empty(vm.Dictionaries);
        Assert.Equal(["Hotels"], vm.FolderTree.Subfolders.Select(f => f.Name));
        Assert.False(vm.IsFolderEmpty);

        vm.ShowFolder(vm.FolderTree.Subfolders[0]);
        Assert.Equal("Hotels", vm.FolderTree.Title);
        Assert.Equal(["Hotel"], vm.Dictionaries.Select(d => d.Name));
        // The pane lists the folder shown, the folders it is in expanded.
        Assert.Contains(vm.FolderTree.NavFolders, f => f.Path == "Travel/Hotels");

        vm.NewCommand.Execute(null);
        vm.Form!.Name = "Spa";
        vm.Form.Keys.Write(0, [9, 9, 9, 9, 9, 9]);
        vm.SaveCommand.Execute(null);
        Assert.Equal("Travel/Hotels", library.Dictionaries.Single(d => d.Name == "Spa").Folder);

        vm.FolderTree.ShowParentCommand.Execute(null);
        Assert.Equal("Travel", vm.FolderTree.Current);
    }

    [Fact]
    public void CurrentFolderStaysMarkedAcrossOtherPages()
    {
        var store = new MemoryKeyValueStore();
        var cards = new CardLibrary(store);
        cards.AddFolder("Work/Doors");
        var dicts = new DictionaryLibrary(store);
        dicts.AddFolder("Hotel");

        var device = new DeviceService([]);
        var main = new MainViewModel(device, cards, dicts, new FirmwareUpdateService(device, [], new WakeLockService()));
        // At startup the active page is Connect while both library roots are the current folders.
        Assert.True(main.Cards.IsRootCurrent);
        Assert.True(main.Dictionaries.IsRootCurrent);
        Assert.Null(main.SelectedNavLibraryItem);

        main.Cards.FolderTree.Show("Work/Doors");
        main.Dictionaries.FolderTree.Show("Hotel");

        var work = main.Cards.FolderTree.Folders.Single(f => f.Path == "Work");
        var doors = main.Cards.FolderTree.Folders.Single(f => f.Path == "Work/Doors");
        var hotel = main.Dictionaries.FolderTree.Folders.Single(f => f.Path == "Hotel");

        Assert.False(main.Cards.IsRootCurrent);
        Assert.False(main.Dictionaries.IsRootCurrent);
        Assert.False(work.IsCurrent);
        Assert.True(doors.IsCurrent);
        Assert.True(hotel.IsCurrent);

        main.NavigateCommand.Execute(main.Cards);
        Assert.Same(doors, main.SelectedNavLibraryItem);

        main.NavigateCommand.Execute(main.Slots);
        Assert.Null(main.SelectedNavLibraryItem);
        Assert.True(doors.IsCurrent);
        Assert.True(hotel.IsCurrent);

        main.Cards.FolderTree.Show(null);
        Assert.True(main.Cards.IsRootCurrent);
        Assert.False(doors.IsCurrent);
        Assert.True(hotel.IsCurrent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LibraryMenusReturnFromEditorAndNavigateFolders(bool dictionaries)
    {
        var store = new MemoryKeyValueStore();
        var cards = new CardLibrary(store);
        var dicts = new DictionaryLibrary(store);
        cards.Add(new CardSave { Name = "Card", Folder = "Work/Doors" });
        dicts.Add(new KeyDictionary { Name = "Dictionary", Folder = "Work/Doors", Keys = [[1, 2, 3, 4, 5, 6]] });
        var device = new DeviceService([]);
        var main = new MainViewModel(device, cards, dicts, new FirmwareUpdateService(device, [], new WakeLockService()));
        PageViewModelBase page = dictionaries ? main.Dictionaries : main.Cards;
        var tree = dictionaries ? main.Dictionaries.FolderTree : main.Cards.FolderTree;
        var doors = tree.Folders.Single(f => f.Path == "Work/Doors");

        main.OpenLibraryFolderCommand.Execute(doors);
        Assert.Same(page, main.CurrentPage);
        Assert.Same(doors, main.SelectedNavLibraryItem);

        if (dictionaries)
        {
            main.Dictionaries.Selected = Assert.Single(main.Dictionaries.Dictionaries);
            var form = main.Dictionaries.Form!;
            form.Name = "Edited dictionary";
            main.OpenTabCommand.Execute(page);
            Assert.True(main.Dictionaries.IsConfirmingLeave);
            main.Dictionaries.StayCommand.Execute(null);
            Assert.Same(form, main.Dictionaries.Form);
            form.Name = "Dictionary";
        }
        else
        {
            main.Cards.Selected = Assert.Single(main.Cards.Cards);
            var form = main.Cards.Form!;
            form.Name = "Edited card";
            main.OpenTabCommand.Execute(page);
            Assert.True(main.Cards.IsConfirmingLeave);
            main.Cards.StayCommand.Execute(null);
            Assert.Same(form, main.Cards.Form);
            form.Name = "Card";
        }

        main.OpenTabCommand.Execute(page);
        Assert.False(dictionaries ? main.Dictionaries.HasPane : main.Cards.HasPane);
        Assert.Equal("Work/Doors", tree.Location);
        main.OpenTabCommand.Execute(page);
        Assert.Equal("Work", tree.Location);
        main.OpenTabCommand.Execute(page);
        Assert.Equal(string.Empty, tree.Location);
        main.OpenTabCommand.Execute(page);
        Assert.Equal(string.Empty, tree.Location);

        main.OpenLibraryFolderCommand.Execute(doors);
        if (dictionaries) main.Dictionaries.Selected = Assert.Single(main.Dictionaries.Dictionaries);
        else main.Cards.Selected = Assert.Single(main.Cards.Cards);
        main.OpenLibraryFolderCommand.Execute(doors);
        Assert.False(dictionaries ? main.Dictionaries.HasPane : main.Cards.HasPane);
        Assert.Equal("Work/Doors", tree.Location);

        main.NavigateCommand.Execute(main.Connect);
        main.OpenLibraryFolderCommand.Execute(page);
        Assert.Same(page, main.CurrentPage);
        Assert.Equal(string.Empty, tree.Location);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LibraryMenusKeepEditedItemInSplitLayout(bool dictionaries)
    {
        var store = new MemoryKeyValueStore();
        var cards = new CardLibrary(store);
        var dicts = new DictionaryLibrary(store);
        cards.Add(new CardSave { Name = "Card", Folder = "Work/Doors" });
        dicts.Add(new KeyDictionary { Name = "Dictionary", Folder = "Work/Doors", Keys = [[1, 2, 3, 4, 5, 6]] });
        var device = new DeviceService([]);
        var main = new MainViewModel(device, cards, dicts, new FirmwareUpdateService(device, [], new WakeLockService()));
        main.Cards.IsSinglePane = main.Dictionaries.IsSinglePane = false;
        PageViewModelBase page = dictionaries ? main.Dictionaries : main.Cards;
        var tree = dictionaries ? main.Dictionaries.FolderTree : main.Cards.FolderTree;
        var doors = tree.Folders.Single(f => f.Path == "Work/Doors");
        main.OpenLibraryFolderCommand.Execute(doors);

        if (dictionaries)
        {
            main.Dictionaries.Selected = Assert.Single(main.Dictionaries.Dictionaries);
            main.Dictionaries.Form!.Name = "Edited dictionary";
        }
        else
        {
            main.Cards.Selected = Assert.Single(main.Cards.Cards);
            main.Cards.Form!.Name = "Edited card";
        }
        object? form = dictionaries ? main.Dictionaries.Form : main.Cards.Form;

        main.OpenLibraryFolderCommand.Execute(page);
        Assert.Equal(string.Empty, tree.Location);
        main.OpenLibraryFolderCommand.Execute(doors);
        Assert.Equal("Work/Doors", tree.Location);
        main.OpenTabCommand.Execute(page);
        Assert.Equal("Work", tree.Location);
        Assert.Same(form, dictionaries ? (object?)main.Dictionaries.Form : main.Cards.Form);
        Assert.True(dictionaries ? main.Dictionaries.IsDirty : main.Cards.Form!.IsDirty);
        Assert.False(dictionaries ? main.Dictionaries.IsConfirmingLeave : main.Cards.IsConfirmingLeave);
    }

    [Fact]
    public void ImportingCardsSavesIntoCurrentFolder()
    {
        var store = new MemoryKeyValueStore();
        var cards = new CardLibrary(store);
        cards.AddFolder("Work/Doors");
        var dicts = new DictionaryLibrary(store);
        var vm = new CardsViewModel(new DeviceService([]), cards, dicts);
        vm.FolderTree.Show("Work/Doors");

        // Single card JSON carrying a stale folder still saves into the folder currently open.
        var single = new CardSave
        {
            Name = "Imported",
            Tag = Protocol.TagSpecificType.Mifare1024,
            Uid = [1, 2, 3, 4],
            Sak = 8,
            Atqa = [4, 0],
            Folder = "OldFolder",
        };
        vm.AddCommand.Execute(null);
        vm.ApplyImportedCards("card.json", [single]);
        vm.SaveCommand.Execute(null);
        Assert.Equal("Work/Doors", cards.Cards.Single(c => c.Name == "Imported").Folder);

        // Switching folder while reviewing saves into the folder open at Save time.
        vm.FolderTree.Show("Work");
        var shifted = new CardSave
        {
            Name = "Shifted",
            Tag = Protocol.TagSpecificType.Mifare1024,
            Uid = [5, 6, 7, 8],
            Sak = 8,
            Atqa = [4, 0],
        };
        vm.FolderTree.Show("Work/Doors");
        vm.AddCommand.Execute(null);
        vm.ApplyImportedCards("shifted.json", [shifted]);
        vm.FolderTree.Show("Work");
        vm.SaveCommand.Execute(null);
        Assert.Equal("Work", cards.Cards.Single(c => c.Name == "Shifted").Folder);

        // Multi-card import nests under the current folder.
        vm.ApplyImportedCards("batch.json",
        [
            new CardSave { Name = "LooseInWork", Tag = Protocol.TagSpecificType.Mifare1024, Uid = [9, 10, 11, 12] },
            new CardSave { Name = "NestedInWork", Tag = Protocol.TagSpecificType.Mifare1024, Uid = [13, 14, 15, 16], Folder = "Sub" },
        ]);
        Assert.Equal("Work", cards.Cards.Single(c => c.Name == "LooseInWork").Folder);
        Assert.Equal("Work/Sub", cards.Cards.Single(c => c.Name == "NestedInWork").Folder);

        // ChameleonUltraGUI library/folder import also nests under the current folder.
        var gui = new ChameleonGuiLibrary(
        [
            new CardSave { Name = "GuiLoose", Tag = Protocol.TagSpecificType.Mifare1024, Uid = [17, 18, 19, 20] },
            new CardSave { Name = "GuiDoors", Tag = Protocol.TagSpecificType.Mifare1024, Uid = [21, 22, 23, 24], Folder = "Doors" },
        ],
        ["Doors", "EmptyGui"],
        []);
        vm.ApplyImportedGuiLibrary(gui);
        Assert.Equal("Work", cards.Cards.Single(c => c.Name == "GuiLoose").Folder);
        Assert.Equal("Work/Doors", cards.Cards.Single(c => c.Name == "GuiDoors").Folder);
        Assert.Contains("Work/EmptyGui", cards.Folders);
    }

    [Fact]
    public void ImportingDictionariesSavesIntoCurrentFolder()
    {
        var store = new MemoryKeyValueStore();
        var dicts = new DictionaryLibrary(store);
        dicts.AddFolder("Travel/Hotels");
        var vm = new DictionariesViewModel(dicts, new CardLibrary(store));
        vm.FolderTree.Show("Travel/Hotels");

        // Single JSON dictionary with a stale folder saves into the current folder.
        var json = """{"name":"RoomKeys","folder":"StaleFolder","keyLength":12,"keys":[[1,2,3,4,5,6]]}""";
        var parsedSingle = DictionariesViewModel.ParseImportedDictionaries("room.json", System.Text.Encoding.UTF8.GetBytes(json));
        vm.ApplyImportedDictionaries("room.json", parsedSingle);
        vm.SaveCommand.Execute(null);
        Assert.Equal("Travel/Hotels", dicts.Dictionaries.Single(d => d.Name == "RoomKeys").Folder);

        // Importing on root then moving to another folder before Save files it into the open folder.
        vm.FolderTree.Show(null);
        var dicBytes = System.Text.Encoding.UTF8.GetBytes("FFFFFFFFFFFF\nA0A1A2A3A4A5\n");
        var parsedDic = DictionariesViewModel.ParseImportedDictionaries("hotel.dic", dicBytes);
        vm.ApplyImportedDictionaries("hotel.dic", parsedDic);
        vm.FolderTree.Show("Travel");
        vm.SaveCommand.Execute(null);
        Assert.Equal("Travel", dicts.Dictionaries.Single(d => d.Name == "hotel").Folder);

        // Multi-dictionary JSON array nests under the current folder.
        var batchJson = """
        [
          {"name":"BatchLoose","keyLength":12,"keys":[[1,1,1,1,1,1]]},
          {"name":"BatchNested","folder":"Sub","keyLength":12,"keys":[[2,2,2,2,2,2]]}
        ]
        """;
        var parsedBatch = DictionariesViewModel.ParseImportedDictionaries("batch.json", System.Text.Encoding.UTF8.GetBytes(batchJson));
        vm.ApplyImportedDictionaries("batch.json", parsedBatch);
        Assert.Equal("Travel", dicts.Dictionaries.Single(d => d.Name == "BatchLoose").Folder);
        Assert.Equal("Travel/Sub", dicts.Dictionaries.Single(d => d.Name == "BatchNested").Folder);
    }

    [Fact]
    public void DeepNestingScalesIndentStepSoTotalShiftNeverExceeds60()
    {
        var library = new CardLibrary(new MemoryKeyValueStore());
        library.AddFolder("L0/L1/L2/L3"); // max Depth = 3
        var browser = new FolderBrowser(library, "testExp", () => "Cards", _ => "", (_, _, _) => "", _ => { }, _ => { });
        browser.Rebuild();

        var f3 = browser.Folders.Single(f => f.Name == "L3");
        Assert.Equal(16, f3.IndentStep);
        Assert.Equal(14 + 48, f3.NavIndent.Left);

        library.AddFolder("L0/L1/L2/L3/L4"); // max Depth = 4 -> 60 / 4 = 15
        browser.Rebuild();
        Assert.Equal(15, f3.IndentStep);
        var f4 = browser.Folders.Single(f => f.Name == "L4");
        Assert.Equal(14 + 60, f4.NavIndent.Left);
        Assert.Equal(60, browser.Options.Single(o => o.Path == f4.Path).Indent.Left);

        library.AddFolder("L0/L1/L2/L3/L4/L5"); // max Depth = 5 -> 60 / 5 = 12
        browser.Rebuild();
        var f5 = browser.Folders.Single(f => f.Name == "L5");
        Assert.Equal(12, f5.IndentStep);
        Assert.Equal(14 + 60, f5.NavIndent.Left);
        Assert.Equal(14 + 12, browser.Folders.Single(f => f.Name == "L1").NavIndent.Left);
        Assert.Equal(60, browser.Options.Single(o => o.Path == f5.Path).Indent.Left);
    }

    [Fact]
    public void CardFoldersExpandInlineAndAutoExpandOnSearch()
    {
        var store = new MemoryKeyValueStore();
        var cards = new CardLibrary(store);
        var dicts = new DictionaryLibrary(store);
        cards.Add(new CardSave { Name = "Home Key", Tag = Protocol.TagSpecificType.Mifare1024, Uid = [1, 2, 3, 4] });
        cards.Add(new CardSave { Name = "Office Badge", Folder = "Work", Tag = Protocol.TagSpecificType.Em410x, Uid = [0x11, 0x22, 0x33, 0x44, 0x55] });
        cards.Add(new CardSave { Name = "Server Room", Folder = "Work/Doors", Tag = Protocol.TagSpecificType.Mifare1024, Uid = [0xAA, 0xBB, 0xCC, 0xDD] });
        cards.AddFolder("Travel/Hotels");

        var vm = new CardsViewModel(new DeviceService([]), cards, dicts);
        Assert.Equal(["Home Key"], vm.Cards.Select(c => c.Name));
        Assert.Equal(["Travel", "Work"], vm.FolderNodes.Select(f => f.Name));

        var work = vm.FolderNodes.Single(f => f.Name == "Work");
        Assert.False(work.IsExpanded);
        Assert.Empty(work.Items);
        Assert.Equal(2, work.DisplayCount);

        // Clicking a folder expands it inline and loads its direct cards and child folders.
        work.ToggleExpandCommand.Execute(null);
        Assert.True(work.IsExpanded);
        Assert.Equal(["Office Badge"], work.Items.Select(c => c.Name));
        var doors = Assert.Single(work.Subfolders);
        Assert.Equal("Doors", doors.Name);
        Assert.False(doors.IsExpanded);

        // Expanding the nested folder reveals its card and allows selecting it directly.
        doors.ToggleExpandCommand.Execute(null);
        Assert.True(doors.IsExpanded);
        var serverCard = Assert.Single(doors.Items);
        Assert.Equal("Server Room", serverCard.Name);
        doors.SelectedItem = serverCard;
        Assert.Same(serverCard, vm.Selected);
        Assert.Null(vm.SelectedInRoot);
        Assert.Same(serverCard, doors.SelectedItem);

        // Collapse Work before searching; search must auto-expand matching branches without altering saved state.
        work.ToggleExpandCommand.Execute(null);
        Assert.False(work.IsExpanded);

        vm.Filter = "Server";
        Assert.Empty(vm.Cards);
        Assert.False(vm.NoMatches);
        var matchedWork = Assert.Single(vm.FolderNodes);
        Assert.Equal("Work", matchedWork.Name);
        Assert.True(matchedWork.IsExpanded);
        Assert.Equal(1, matchedWork.DisplayCount);
        Assert.Empty(matchedWork.Items);
        var matchedDoors = Assert.Single(matchedWork.Subfolders);
        Assert.True(matchedDoors.IsExpanded);
        Assert.Equal(["Server Room"], matchedDoors.Items.Select(c => c.Name));

        // Searching by folder name shows the folder (with ancestors auto-expanded), expandable inline.
        vm.Filter = "Hotels";
        var matchedTravel = Assert.Single(vm.FolderNodes);
        Assert.Equal("Travel", matchedTravel.Name);
        Assert.True(matchedTravel.IsExpanded);
        var matchedHotels = Assert.Single(matchedTravel.Subfolders);
        Assert.Equal("Hotels", matchedHotels.Name);
        Assert.False(matchedHotels.IsExpanded);

        // Band filter searches inside folders too.
        vm.Filter = null;
        vm.Band = CardBand.Lf;
        Assert.Empty(vm.Cards);
        var lfWork = Assert.Single(vm.FolderNodes);
        Assert.True(lfWork.IsExpanded);
        Assert.Equal(["Office Badge"], lfWork.Items.Select(c => c.Name));
        Assert.Empty(lfWork.Subfolders);

        // Clearing filters restores the user's pre-search collapsed state.
        vm.ResetFiltersCommand.Execute(null);
        Assert.Equal(["Home Key"], vm.Cards.Select(c => c.Name));
        Assert.False(vm.FolderNodes.Single(f => f.Name == "Work").IsExpanded);
    }

    [Fact]
    public void DictionaryFoldersExpandInlineAndAutoExpandOnSearch()
    {
        var store = new MemoryKeyValueStore();
        var dicts = new DictionaryLibrary(store);
        dicts.Add(KeyDictionary.FromText("Loose", "112233445566"));
        dicts.Add(new KeyDictionary { Name = "Hotel Keys", Folder = "Travel/Hotels", Keys = [System.Convert.FromHexString("A0A1A2A3A4A5")] });
        dicts.Add(new KeyDictionary { Name = "Short Keys", Folder = "Work", Keys = [System.Convert.FromHexString("11223344")] });

        var vm = new DictionariesViewModel(dicts, new CardLibrary(store));
        Assert.Equal(["Loose"], vm.Dictionaries.Select(d => d.Name));
        Assert.Equal(["Travel", "Work"], vm.FolderNodes.Select(f => f.Name));

        // Searching by key hex finds a dictionary inside nested folders and expands them automatically.
        vm.Filter = "A0A1";
        Assert.Empty(vm.Dictionaries);
        Assert.False(vm.NoMatches);
        var travel = Assert.Single(vm.FolderNodes);
        Assert.Equal("Travel", travel.Name);
        Assert.True(travel.IsExpanded);
        var hotels = Assert.Single(travel.Subfolders);
        Assert.Equal("Hotels", hotels.Name);
        Assert.True(hotels.IsExpanded);
        Assert.Equal(["Hotel Keys"], hotels.Items.Select(d => d.Name));

        // Selecting a dictionary inside an expanded folder opens it in the editor.
        hotels.SelectedItem = hotels.Items[0];
        Assert.Equal("Hotel Keys", vm.Selected!.Name);
        Assert.Null(vm.SelectedInRoot);

        // Searching by folder name shows the matching folder and expands its contents on click.
        vm.Filter = "Work";
        var work = Assert.Single(vm.FolderNodes);
        Assert.Equal("Work", work.Name);
        Assert.False(work.IsExpanded);
        work.ToggleExpandCommand.Execute(null);
        Assert.True(work.IsExpanded);
        Assert.Equal(["Short Keys"], work.Items.Select(d => d.Name));

        // Clearing search returns to collapsed folders.
        vm.ResetFiltersCommand.Execute(null);
        Assert.Equal(["Loose"], vm.Dictionaries.Select(d => d.Name));
        Assert.All(vm.FolderNodes, n => Assert.False(n.IsExpanded));
    }
}
