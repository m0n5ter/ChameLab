using ChameLab.Plugins;
using ChameLab.Protocol;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class PluginTrialTests
{
    [Fact]
    public void ThreeAndFiveCandidatesProduceAllFifteenAssignmentsAtTheirOriginalPositions()
    {
        var keys = Enumerable.Range(1, 3).Select(i => Key(1, MfKeyType.A, i))
            .Concat(Enumerable.Range(1, 5).Select(i => Key(2, MfKeyType.B, i))).ToArray();
        var plan = PluginTrialPlan.Build([.. keys, keys[0]]);
        Assert.Equal(15, plan.Count);
        Assert.Equal(15, plan.Select(PluginTrialPlan.Summary).Distinct().Count());
        Assert.All(plan, combination =>
        {
            Assert.Equal(2, combination.Count);
            Assert.Equal((1, MfKeyType.A), (combination[0].Sector, combination[0].KeyType));
            Assert.Equal((2, MfKeyType.B), (combination[1].Sector, combination[1].KeyType));
        });
    }

    [Fact]
    public void ExcessiveProductsAreRejectedInsteadOfSilentlySkippingCandidates()
    {
        var keys = Enumerable.Range(1, 17).Select(i => Key(0, MfKeyType.A, i))
            .Concat(Enumerable.Range(1, 17).Select(i => Key(0, MfKeyType.B, i))).ToArray();
        Assert.Throws<ArgumentException>(() => PluginTrialPlan.Build(keys));
    }

    [Fact]
    public void TapRequiresClearThenFieldThenAStableRelease()
    {
        var tap = new PluginTapTracker();
        Assert.False(tap.Observe(true, 0));
        Assert.False(tap.Observe(false, 100)); // Arms; a field already present at upload is not a tap.
        Assert.False(tap.Observe(false, 2000));
        Assert.False(tap.Observe(true, 2100));
        Assert.False(tap.Observe(true, 8000)); // Holding the reader cannot advance.
        Assert.False(tap.Observe(false, 8100));
        Assert.False(tap.Observe(true, 8200)); // Re-entering cancels a pending advance.
        Assert.False(tap.Observe(false, 8300));
        Assert.False(tap.Observe(false, 9149));
        Assert.True(tap.Observe(false, 9150));
    }

    [Fact]
    public void ShortFieldEventsAreRetainedUntilTheNextUiPoll()
    {
        var tap = new PluginTapTracker();
        tap.Observe(false, 0);
        tap.Observe(true, 10);
        tap.Observe(false, 30);
        Assert.True(tap.Observe(false, 1000));
    }

    private static KnownMifareKey Key(int sector, MfKeyType type, int value) => new(sector, type, [0, 0, 0, 0, 0, (byte)value]);
}
