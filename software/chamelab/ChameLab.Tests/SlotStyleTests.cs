using System.Globalization;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Services;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

[Collection(AppSettingsCollection.Name)]
public sealed class SlotStyleTests
{
    [Fact]
    public async Task SelectionPersistsAndIsAppliedWhenReturningToSlots()
    {
        var originalStore = AppServices.Store;
        var store = new MemoryKeyValueStore();
        AppServices.Register([], store);
        AppSettings.Reload();
        try
        {
            var cards = new CardLibrary(store);
            var dictionaries = new DictionaryLibrary(store);
            var settings = new SettingsViewModel(cards, dictionaries, new AppUpdateViewModel());
            var slots = new SlotsViewModel(new DeviceService([]), cards, dictionaries);

            Assert.False(settings.SlotStyle.IsList);
            Assert.False(slots.UseListSlotStyle);

            settings.SlotStyle = new SlotStyleOption(true, "List");
            AppSettings.Reload();
            Assert.True(settings.SlotStyle.IsList);
            Assert.True(new SettingsViewModel(cards, dictionaries, new AppUpdateViewModel()).SlotStyle.IsList);

            var changes = 0;
            slots.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SlotsViewModel.UseListSlotStyle)) changes++;
            };
            await slots.OnActivatedAsync();
            Assert.True(slots.UseListSlotStyle);
            Assert.Equal(1, changes);

            settings.SlotStyle = new SlotStyleOption(false, "Two columns");
            await slots.OnActivatedAsync();
            Assert.False(slots.UseListSlotStyle);
            Assert.Equal(2, changes);
            AppSettings.Reload();
            Assert.False(settings.SlotStyle.IsList);
            await slots.OnDeactivatedAsync();
        }
        finally
        {
            AppServices.Register([], originalStore);
            AppSettings.Reload();
        }
    }

    [Fact]
    public void UnknownSavedStyleUsesTwoColumns()
    {
        var originalStore = AppServices.Store;
        AppServices.Register([], new MemoryKeyValueStore());
        AppSettings.Reload();
        try
        {
            AppSettings.Set("slotListStyle", "unknown");
            Assert.False(AppearanceService.LoadListSlotStyle());
        }
        finally
        {
            AppServices.Register([], originalStore);
            AppSettings.Reload();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("fr")]
    [InlineData("it")]
    [InlineData("ja")]
    [InlineData("ko")]
    [InlineData("pt")]
    [InlineData("ru")]
    [InlineData("zh-Hans")]
    public void SlotStyleLabelsAreTranslated(string language)
    {
        var resources = Strings.ResourceManager.GetResourceSet(
            CultureInfo.GetCultureInfo(language), createIfNotExists: true, tryParents: false);
        Assert.NotNull(resources);
        foreach (var key in new[] { "Settings_SlotStyle", "Settings_SlotStyleCaption", "Settings_SlotStyleTwoColumns", "Settings_SlotStyleList" })
            Assert.False(string.IsNullOrWhiteSpace(resources.GetString(key)));
    }
}
