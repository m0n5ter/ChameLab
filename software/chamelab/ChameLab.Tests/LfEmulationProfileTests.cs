using System.Linq;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.Services.Sqlite;
using ChameLab.Sqlite;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

public sealed class LfEmulationProfileTests
{
    [Fact]
    public void JsonDefaultsLegacyCardsAndRoundTripsCustomProfiles()
    {
        var standard = new CardSave
        {
            Name = "Legacy EM410X",
            Tag = TagSpecificType.Em410x,
            Uid = [1, 2, 3, 4, 5],
        };
        var legacyJson = standard.ToJson();
        Assert.Null(legacyJson["lfEmulationProfile"]);
        var legacyCard = CardSave.FromJson(legacyJson);
        Assert.Equal(LfEmulationProfile.Standard, legacyCard.LfEmulationProfile);
        Assert.Equal(standard.ContentHash(), legacyCard.ContentHash());
        Assert.True(CardSave.ContentEquals(standard, legacyCard));

        standard.LfEmulationProfile = LfEmulationProfile.Standard;
        Assert.Null(standard.ToJson()["lfEmulationProfile"]);

        standard.LfEmulationProfile = LfEmulationProfile.KHz134_83;
        var json = standard.ToJson();
        Assert.Equal(nameof(LfEmulationProfile.KHz134_83), (string?)json["lfEmulationProfile"]);
        Assert.Equal(LfEmulationProfile.KHz134_83, CardSave.FromJson(json).LfEmulationProfile);
        Assert.Equal(LfEmulationProfile.KHz134_83, standard.Clone().LfEmulationProfile);

        json["lfEmulationProfile"] = "not-a-profile";
        Assert.Equal(LfEmulationProfile.Standard, CardSave.FromJson(json).LfEmulationProfile);
    }

    [Fact]
    public void ProfilesArePreservedForUnsupportedProtocolsAndAffectContentMatching()
    {
        var standard = Em410xCard();
        var custom = Em410xCard();
        custom.LfEmulationProfile = LfEmulationProfile.KHz120;

        Assert.NotEqual(standard.ContentHash(), custom.ContentHash());
        Assert.False(CardSave.ContentEquals(standard, custom));

        foreach (var tag in new[]
        {
            TagSpecificType.Em410x,
            TagSpecificType.Em410x16,
            TagSpecificType.Em410x32,
            TagSpecificType.Em410x64,
        })
        {
            Assert.True(tag.HasVerifiedCustomLfTiming());
            var card = Em410xCard(tag);
            card.LfEmulationProfile = LfEmulationProfile.KHz128;
            Assert.Equal(LfEmulationProfile.KHz128, CardSave.FromJson(card.ToJson()).LfEmulationProfile);
        }

        foreach (var tag in new[] { TagSpecificType.Em410xElectra, TagSpecificType.HidProx })
        {
            Assert.False(tag.HasVerifiedCustomLfTiming());
            var unsupported = Em410xCard(tag);
            unsupported.LfEmulationProfile = LfEmulationProfile.KHz120;
            Assert.Equal(nameof(LfEmulationProfile.KHz120), (string?)unsupported.ToJson()["lfEmulationProfile"]);
            Assert.Equal(LfEmulationProfile.KHz120, CardSave.FromJson(unsupported.ToJson()).LfEmulationProfile);
            Assert.Equal(LfEmulationProfile.KHz120, unsupported.Clone().LfEmulationProfile);
            Assert.NotEqual(Em410xCard(tag).ContentHash(), unsupported.ContentHash());
            Assert.False(CardSave.ContentEquals(Em410xCard(tag), unsupported));
        }
    }

    [Fact]
    public void SharedEditorPreservesProfilesAndReportsUnsupportedProtocols()
    {
        var vm = new CardEditorViewModel(Em410xCard());
        Assert.True(vm.ShowLfEmulationProfile);
        Assert.Equal(9, CardEditorViewModel.LfEmulationProfileChoices.Count);
        Assert.False(vm.IsDirty);

        vm.LfEmulationProfile = LfEmulationProfile.KHz126;
        Assert.True(vm.IsDirty);
        Assert.Equal(LfEmulationProfile.KHz126, vm.Draft().LfEmulationProfile);
        Assert.Equal(LfEmulationProfile.KHz126, vm.Build().LfEmulationProfile);

        vm.Tag = TagSpecificType.Em410xElectra;
        vm.Uid = "00 00 00 00 00 00 00 00 00 00 00 00 00";
        Assert.True(vm.ShowLfEmulationProfile);
        Assert.False(vm.ProtocolHasVerifiedLfTiming);
        Assert.Equal(LfEmulationProfile.KHz126, vm.LfEmulationProfile);
        Assert.Equal(LfEmulationProfile.KHz126, vm.Draft().LfEmulationProfile);
        Assert.Equal(LfEmulationProfile.KHz126, vm.Build().LfEmulationProfile);

        var electra = Em410xCard(TagSpecificType.Em410xElectra);
        electra.LfEmulationProfile = LfEmulationProfile.KHz120;
        var electraVm = new CardEditorViewModel(electra);
        Assert.False(electraVm.ProtocolHasVerifiedLfTiming);
        Assert.Equal(LfEmulationProfile.KHz120, electraVm.Draft().LfEmulationProfile);
        Assert.Equal(LfEmulationProfile.KHz120, electraVm.Build().LfEmulationProfile);
    }

    [Fact]
    public async Task SqlitePersistsProfilesAndKeepsProfileVariantsDistinct()
    {
        var keyValueStore = new MemoryKeyValueStore();
        await using var store = new LibraryStore(keyValueStore, new NativeSqliteConnectionFactory().Create(keyValueStore));
        await store.OpenAndMigrateAsync();
        Assert.True(store.IsReady, store.ErrorMessage);

        var standard = Em410xCard();
        var custom = Em410xCard();
        custom.Id = "custom-profile";
        custom.Name = "Custom profile";
        custom.LfEmulationProfile = LfEmulationProfile.KHz130;
        var unsupported = Em410xCard(TagSpecificType.Em410xElectra);
        unsupported.Id = "electra-custom-profile";
        unsupported.LfEmulationProfile = LfEmulationProfile.KHz134_83;
        await store.AddCardsAsync([standard, custom, unsupported]);

        var stored = await store.GetAllCardsAsync();
        Assert.Equal(LfEmulationProfile.Standard, stored.Single(c => c.Id == standard.Id).LfEmulationProfile);
        Assert.Equal(LfEmulationProfile.KHz130, stored.Single(c => c.Id == custom.Id).LfEmulationProfile);
        Assert.Equal(LfEmulationProfile.KHz134_83, stored.Single(c => c.Id == unsupported.Id).LfEmulationProfile);

        var matches = await store.FindCardMatchesAsync(custom);
        Assert.Single(matches);
        Assert.Equal(custom.Id, matches[0].Id);
        Assert.Single(await store.FindCardMatchesAsync(unsupported));
    }

    [Fact]
    public async Task SqliteKeepsSameLfIdentifierWithDifferentCustomProfilesAsDistinctCards()
    {
        var keyValueStore = new MemoryKeyValueStore();
        await using var store = new LibraryStore(keyValueStore, new NativeSqliteConnectionFactory().Create(keyValueStore));
        await store.OpenAndMigrateAsync();
        Assert.True(store.IsReady, store.ErrorMessage);

        var profile120 = Em410xCard();
        profile120.Id = "profile-120";
        profile120.LfEmulationProfile = LfEmulationProfile.KHz120;
        var profile130 = Em410xCard();
        profile130.Id = "profile-130";
        profile130.LfEmulationProfile = LfEmulationProfile.KHz130;

        Assert.Equal(profile120.Uid, profile130.Uid);
        Assert.NotEqual(profile120.ContentHash(), profile130.ContentHash());
        Assert.False(CardSave.ContentEquals(profile120, profile130));

        await store.AddCardsAsync([profile120, profile130]);

        var stored = await store.GetAllCardsAsync();
        Assert.Equal(2, stored.Count);
        Assert.Equal(LfEmulationProfile.KHz120, stored.Single(c => c.Id == profile120.Id).LfEmulationProfile);
        Assert.Equal(LfEmulationProfile.KHz130, stored.Single(c => c.Id == profile130.Id).LfEmulationProfile);
        Assert.Single(await store.FindCardMatchesAsync(profile120));
        Assert.Single(await store.FindCardMatchesAsync(profile130));
    }

    private static CardSave Em410xCard(TagSpecificType tag = TagSpecificType.Em410x) => new()
    {
        Name = "Test EM410X",
        Tag = tag,
        Uid = tag == TagSpecificType.Em410xElectra ? new byte[13] : new byte[] { 1, 2, 3, 4, 5 },
    };
}
