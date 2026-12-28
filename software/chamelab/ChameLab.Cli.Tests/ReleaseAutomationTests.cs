using ChameLab.Tools;
using Xunit;

namespace ChameLab.Cli.Tests;

public class ReleaseAutomationTests
{
    [Theory]
    [InlineData("v2.1.97", "v2.1.98")]
    [InlineData("v2.1.9", "v2.1.10")]
    [InlineData("v1.0", "v1.0.1")]
    [InlineData(null, "v0.1.0")]
    public void ComputesNextPatchTag(string? latest, string expected) =>
        Assert.Equal(expected, ReleaseAutomation.ComputeNextTag(latest));

    [Theory]
    [InlineData("2.1.98", "v2.1.98")]
    [InlineData("v2.2.0", "v2.2.0")]
    [InlineData("v2.2", "v2.2.0")]
    public void NormalizesReleaseTags(string input, string expected) =>
        Assert.Equal(expected, ReleaseAutomation.NormalizeTag(input));

    [Theory]
    [InlineData("2.6.60-cl", "2.6.61-cl", false)]
    [InlineData("2.6.60-cl.dev.1", "2.6.61-cl", true)]
    [InlineData("2.6.60-cl-dev.3", "2.6.61-cl", true)]
    [InlineData("2.6.60", "2.6.61", false)]
    public void BumpsFirmwareVersionAndDetectsDevSuffix(string current, string bumped, bool isDev)
    {
        Assert.Equal(isDev, ReleaseAutomation.IsDevFirmwareVersion(current));
        Assert.Equal(bumped, ReleaseAutomation.ComputeBumpedFirmwareVersion(current));
    }

    [Fact]
    public void InsertsReleaseSectionClearsUnreleasedAndParsesWithReleaseAnnouncer()
    {
        var original = string.Join("\r\n",
        [
            "# Change Log",
            "",
            "## [unreleased][unreleased]",
            "",
            "- ChameLab: Fixed EM4305 LOGIN reply capture.",
            "",
            "## [v2.1.97][2026-12-28] · firmware v2.6.60-cl",
            "",
            "### Summary",
            "",
            " - ChameLab: **Old** - old item.",
        ]);

        var badDash = (char)0x2014;
        var updated = ChangelogGenerator.InsertReleaseSection(
            original,
            "v2.1.98",
            "2026-12-29",
            "2.6.61-cl",
            isRussian: false,
            summary: [$"ChameLab: **EM4305 fix** {badDash} fixed early LOGIN reply capture."],
            details: ["ChameLab: Fixed early EM4305 LOGIN reply capture and added `--trace`."]);

        Assert.Contains("\r\n", updated);
        Assert.False(ChangelogGenerator.HasTypographicDash(updated));
        Assert.DoesNotContain(badDash, updated);

        var lines = updated.Replace("\r\n", "\n").Split('\n');
        Assert.Empty(ChangelogGenerator.ExtractUnreleasedBullets(lines));

        var parsed = ReleaseAnnouncer.Section(lines, "v2.1.98")!.Value;
        Assert.Equal("v2.6.61-cl", parsed.Firmware);
        Assert.Equal(["ChameLab: **EM4305 fix** - fixed early LOGIN reply capture."], parsed.Bullets);

        // Re-inserting the same tag replaces it instead of duplicating.
        var replaced = ChangelogGenerator.InsertReleaseSection(
            updated,
            "v2.1.98",
            "2026-12-29",
            "2.6.61-cl",
            isRussian: false,
            summary: ["ChameLab: **Updated** - second pass."],
            details: ["ChameLab: Second pass detail."]);
        Assert.Equal(1, replaced.Split("## [v2.1.98]").Length - 1);
    }

    [Fact]
    public void ParsesFencedLlmJsonAndSanitizesDashes()
    {
        var dash1 = (char)0x2014;
        var dash2 = (char)0x2013;
        var raw = $$"""
            Here is the changelog JSON:
            ```json
            {
              "en_summary": ["- ChameLab: **Fast fixes** {{dash1}} improved stability."],
              "en_details": ["ChameLab: Improved stability across readers."],
              "ru_summary": ["• ChameLab: **Быстрые правки** {{dash2}} улучшена стабильность."],
              "ru_details": ["ChameLab: Улучшена стабильность работы с ридерами."]
            }
            ```
            """;

        var draft = ChangelogGenerator.ParseLlmDraft(raw);
        Assert.Equal(["ChameLab: **Fast fixes** - improved stability."], draft.EnSummary);
        Assert.Equal(["ChameLab: Improved stability across readers."], draft.EnDetails);
        Assert.Equal(["ChameLab: **Быстрые правки** - улучшена стабильность."], draft.RuSummary);
        Assert.Equal(["ChameLab: Улучшена стабильность работы с ридерами."], draft.RuDetails);
    }

    [Fact]
    public void ParsesAgyStreamJsonStructuredOutput()
    {
        var ndjson = """
            {"event":"init","conversation_id":"abc"}
            {"event":"step_update","step_update":{"state":"DONE","step_type":"agent_response"}}
            {"event":"result","result":{"status":"SUCCESS","response":"{}","structured_output":{"en_summary":["ChameLab: **Title** - summary."],"en_details":["ChameLab: Detail."],"ru_summary":["ChameLab: **Заголовок** - кратко."],"ru_details":["ChameLab: Подробно."]}}}
            """;

        var extracted = ChangelogGenerator.ParseAgyStreamOutput(ndjson);
        var draft = ChangelogGenerator.ParseLlmDraft(extracted);
        Assert.Equal(["ChameLab: **Title** - summary."], draft.EnSummary);
        Assert.Equal(["ChameLab: **Заголовок** - кратко."], draft.RuSummary);
    }

    [Fact]
    public void ParsesAndCleansCommitMessageJson()
    {
        var dash = (char)0x2014;
        var raw = $$"""{"commit_message": "Fix timing race {{dash}} BleDfuTests."}""";
        Assert.Equal("Fix timing race - BleDfuTests", ChangelogGenerator.ParseCommitMessage(raw));
    }
}
