using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChameLab.Tools;

internal static class CiMonitor
{
    private sealed record WorkflowRunInfo(
        long Id,
        string Status,
        string Conclusion,
        string HeadSha,
        string HeadBranch,
        string Event,
        string DisplayTitle,
        string HtmlUrl,
        int RunAttempt,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DiscoveryPollInterval = TimeSpan.FromSeconds(5);

    public static async Task VerifyGhAuthAsync(string root)
    {
        try
        {
            await Program.Run("gh", ["auth", "status"], root);
        }
        catch (Exception ex)
        {
            throw new IOException("GitHub CLI (gh) is not authenticated or unavailable. Run 'gh auth login' first.\n" + ex.Message);
        }
    }

    public static async Task<string> ResolveRepositoryAsync(string root)
    {
        try
        {
            var name = (await Program.Run("gh", ["repo", "view", "--json", "nameWithOwner", "--jq", ".nameWithOwner"], root)).Trim();
            if (name.Contains('/', StringComparison.Ordinal)) return name;
        }
        catch
        {
            // Fallback to parsing git remote URL.
        }

        var url = (await Program.Run("git", ["remote", "get-url", "origin"], root)).Trim();
        var match = Regex.Match(url, @"github\.com[:/](?<repo>[^/]+/[^/.]+?)(?:\.git)?$", RegexOptions.IgnoreCase);
        if (!match.Success)
            throw new InvalidDataException("Could not determine GitHub repository from origin remote: " + url);
        return match.Groups["repo"].Value;
    }

    public static async Task WatchPublicationAsync(
        string root,
        string sha,
        string target,
        bool isTag,
        int maxAppleReruns)
    {
        var repo = await ResolveRepositoryAsync(root);
        var expectedBranch = isTag ? target : "main";
        var shortSha = sha.Length >= 8 ? sha[..8] : sha;

        Log($"Tracking CI for {repo} ({(isTag ? "release " + target : "dev build on main")}, commit {shortSha})...");

        // 1. Wait for on_push.yml
        Log($"Waiting for Push handler (on_push.yml) on ref '{expectedBranch}'...");
        var pushRun = await WaitForRunAsync(
            root, repo, "on_push.yml",
            timeout: TimeSpan.FromMinutes(4),
            predicate: r =>
                string.Equals(r.HeadSha, sha, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.HeadBranch, expectedBranch, StringComparison.Ordinal) &&
                string.Equals(r.Event, "push", StringComparison.OrdinalIgnoreCase));

        Log($"Found Push handler run #{pushRun.Id}: {pushRun.HtmlUrl}");
        pushRun = await WaitForRunCompletionAsync(root, repo, pushRun.Id, "Push handler");
        if (!string.Equals(pushRun.Conclusion, "success", StringComparison.OrdinalIgnoreCase))
        {
            await PrintFailedLogsAsync(root, repo, pushRun.Id);
            throw new IOException($"Push handler run #{pushRun.Id} finished with conclusion '{pushRun.Conclusion}'.");
        }
        Log($"Push handler succeeded: {pushRun.HtmlUrl}");

        // 2. Verify non-Apple release metadata and wait for first deploy_site.yml
        var appVersion = await TryReadPublishedAppVersionAsync(root, repo, isTag ? target : "dev");
        if (!string.IsNullOrEmpty(appVersion))
            Log($"Published version: {appVersion}");

        var publishJobStartedAt = await TryGetJobStartedAtAsync(root, repo, pushRun.Id, "Publish release artifacts") ?? pushRun.CreatedAt;

        Log("Waiting for initial website deployment (deploy_site.yml)...");
        var firstSiteRun = await WaitForRunAsync(
            root, repo, "deploy_site.yml",
            timeout: TimeSpan.FromMinutes(4),
            predicate: r =>
                string.Equals(r.Event, "workflow_dispatch", StringComparison.OrdinalIgnoreCase) &&
                r.CreatedAt >= publishJobStartedAt.AddSeconds(-5));

        Log($"Found initial Pages deploy run #{firstSiteRun.Id}: {firstSiteRun.HtmlUrl}");
        firstSiteRun = await WaitForRunCompletionAsync(root, repo, firstSiteRun.Id, "Pages deploy (initial)");
        if (!string.IsNullOrWhiteSpace(firstSiteRun.Conclusion) &&
            !string.Equals(firstSiteRun.Conclusion, "success", StringComparison.OrdinalIgnoreCase))
        {
            await PrintFailedLogsAsync(root, repo, firstSiteRun.Id);
            throw new IOException($"Initial Pages deployment run #{firstSiteRun.Id} failed ({firstSiteRun.Conclusion}).");
        }
        Log($"Initial Pages deployment succeeded: {firstSiteRun.HtmlUrl}");

        // 3. Track build_apple.yml (with automatic retry_apple.yml wait and optional manual reruns)
        var targetSuffix = $"({target})";
        Log($"Waiting for Apple build (build_apple.yml) matching {targetSuffix}...");
        var appleRun = await WaitForRunAsync(
            root, repo, "build_apple.yml",
            timeout: TimeSpan.FromMinutes(5),
            predicate: r =>
                string.Equals(r.Event, "workflow_dispatch", StringComparison.OrdinalIgnoreCase) &&
                r.CreatedAt >= firstSiteRun.CreatedAt.AddSeconds(-10) &&
                r.DisplayTitle.Contains(targetSuffix, StringComparison.Ordinal) &&
                (string.IsNullOrEmpty(appVersion) || r.DisplayTitle.Contains(appVersion, StringComparison.Ordinal)));

        Log($"Found Apple build run #{appleRun.Id} ({appleRun.DisplayTitle}): {appleRun.HtmlUrl}");
        appleRun = await WaitForAppleWithRetriesAsync(root, repo, appleRun, maxAppleReruns);
        Log($"Apple build succeeded (attempt {appleRun.RunAttempt}): {appleRun.HtmlUrl}");

        // 4. Wait for final deploy_site.yml triggered by build_apple.yml
        var applePublishStartedAt = await TryGetJobStartedAtAsync(root, repo, appleRun.Id, "Verify and publish Apple packages") ?? appleRun.CreatedAt;
        Log("Waiting for final Pages & AltStore refresh (deploy_site.yml)...");
        var finalSiteRun = await WaitForRunAsync(
            root, repo, "deploy_site.yml",
            timeout: TimeSpan.FromMinutes(4),
            predicate: r =>
                string.Equals(r.Event, "workflow_dispatch", StringComparison.OrdinalIgnoreCase) &&
                r.Id > firstSiteRun.Id &&
                r.CreatedAt >= applePublishStartedAt.AddSeconds(-5));

        Log($"Found final Pages deploy run #{finalSiteRun.Id}: {finalSiteRun.HtmlUrl}");
        finalSiteRun = await WaitForRunCompletionAsync(root, repo, finalSiteRun.Id, "Pages deploy (final)");
        if (!string.Equals(finalSiteRun.Conclusion, "success", StringComparison.OrdinalIgnoreCase))
        {
            await PrintFailedLogsAsync(root, repo, finalSiteRun.Id);
            throw new IOException($"Final Pages deployment run #{finalSiteRun.Id} failed ({finalSiteRun.Conclusion}).");
        }
        Log($"Final Pages & AltStore deployment succeeded: {finalSiteRun.HtmlUrl}");

        // 5. Verify GitHub release assets
        if (isTag)
            await VerifyReleaseAssetsAsync(root, repo, target, sha, strictCommitMatch: true);
        await VerifyReleaseAssetsAsync(root, repo, "dev", sha, strictCommitMatch: false);

        Console.WriteLine();
        Console.WriteLine("============================================================");
        Console.WriteLine(isTag
            ? $"Release {target} is live and verified (including macOS, iOS, Pages, and AltStore)."
            : $"Dev build for {shortSha} is live and verified (including macOS, iOS, Pages, and AltStore).");
        if (isTag)
            Console.WriteLine($"  Release:  https://github.com/{repo}/releases/tag/{target}");
        Console.WriteLine($"  Dev:      https://github.com/{repo}/releases/tag/dev");
        Console.WriteLine("  Download: https://chamelab.net/download/");
        Console.WriteLine("============================================================");
    }

    private static async Task<WorkflowRunInfo> WaitForAppleWithRetriesAsync(
        string root,
        string repo,
        WorkflowRunInfo appleRun,
        int maxManualReruns)
    {
        var manualRerunsUsed = 0;
        while (true)
        {
            appleRun = await WaitForRunCompletionAsync(root, repo, appleRun.Id, $"Apple build (attempt {appleRun.RunAttempt})");
            if (string.Equals(appleRun.Conclusion, "success", StringComparison.OrdinalIgnoreCase))
                return appleRun;

            if (string.Equals(appleRun.Conclusion, "cancelled", StringComparison.OrdinalIgnoreCase))
                throw new IOException($"Apple build run #{appleRun.Id} was cancelled.");

            // build_apple.yml dispatches retry_apple.yml automatically when run_attempt < 3.
            if (appleRun.RunAttempt < 3)
            {
                Log($"Apple build attempt {appleRun.RunAttempt} failed; waiting up to 2 min for automatic retry_apple.yml...");
                var retried = await WaitForAttemptIncreaseAsync(root, repo, appleRun.Id, appleRun.RunAttempt, TimeSpan.FromMinutes(2));
                if (retried is not null)
                {
                    appleRun = retried;
                    Log($"Automatic retry started (attempt {appleRun.RunAttempt}).");
                    continue;
                }
            }

            if (manualRerunsUsed < maxManualReruns)
            {
                manualRerunsUsed++;
                var previousAttempt = appleRun.RunAttempt;
                Log($"Triggering manual rerun ({manualRerunsUsed}/{maxManualReruns}): gh run rerun {appleRun.Id} --failed");
                await Program.Run("gh", ["run", "rerun", appleRun.Id.ToString(CultureInfo.InvariantCulture), "--failed", "--repo", repo], root);

                var restarted = await WaitForAttemptIncreaseAsync(root, repo, appleRun.Id, previousAttempt, TimeSpan.FromMinutes(2));
                appleRun = restarted ?? await GetRunAsync(root, repo, appleRun.Id);
                continue;
            }

            await PrintFailedLogsAsync(root, repo, appleRun.Id);
            throw new IOException($"Apple build run #{appleRun.Id} failed after attempt {appleRun.RunAttempt} (manual reruns: {manualRerunsUsed}).");
        }
    }

    private static async Task<WorkflowRunInfo?> WaitForAttemptIncreaseAsync(
        string root,
        string repo,
        long runId,
        int previousAttempt,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(DiscoveryPollInterval);
            var current = await GetRunAsync(root, repo, runId);
            if (current.RunAttempt > previousAttempt || !string.Equals(current.Status, "completed", StringComparison.OrdinalIgnoreCase))
                return current;
        }
        return null;
    }

    private static async Task<WorkflowRunInfo> WaitForRunAsync(
        string root,
        string repo,
        string workflowFile,
        TimeSpan timeout,
        Func<WorkflowRunInfo, bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var runs = await ListWorkflowRunsAsync(root, repo, workflowFile);
            var match = runs.FirstOrDefault(predicate);
            if (match is not null) return match;

            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException($"Timed out waiting for workflow '{workflowFile}' to start.");
            await Task.Delay(DiscoveryPollInterval);
        }
    }

    private static async Task<WorkflowRunInfo> WaitForRunCompletionAsync(
        string root,
        string repo,
        long runId,
        string label)
    {
        var lastJobState = new Dictionary<string, string>(StringComparer.Ordinal);
        var lastSummaryLine = "";

        while (true)
        {
            var run = await GetRunAsync(root, repo, runId);
            var jobs = await ListRunJobsAsync(root, repo, runId);

            foreach (var (name, status, conclusion) in jobs)
            {
                var state = string.IsNullOrEmpty(conclusion) ? status : $"{status} ({conclusion})";
                if (!lastJobState.TryGetValue(name, out var prev) || prev != state)
                {
                    lastJobState[name] = state;
                    Log($"  [{label}] {name}: {state}");
                }
            }

            if (string.Equals(run.Status, "completed", StringComparison.OrdinalIgnoreCase))
                return run;

            var summary = $"{label}: {run.Status} ({jobs.Count(j => j.Status == "completed")}/{jobs.Count} jobs done)";
            if (summary != lastSummaryLine && jobs.Count == 0)
            {
                lastSummaryLine = summary;
                Log($"  {summary}");
            }

            await Task.Delay(PollInterval);
        }
    }

    private static async Task<List<WorkflowRunInfo>> ListWorkflowRunsAsync(string root, string repo, string workflowFile)
    {
        var json = await Program.Run("gh", ["api", $"repos/{repo}/actions/workflows/{workflowFile}/runs?per_page=15"], root);
        using var doc = JsonDocument.Parse(json);
        var list = new List<WorkflowRunInfo>();
        if (!doc.RootElement.TryGetProperty("workflow_runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var el in runs.EnumerateArray())
            list.Add(ParseRun(el));
        return list;
    }

    private static async Task<WorkflowRunInfo> GetRunAsync(string root, string repo, long runId)
    {
        var json = await Program.Run("gh", ["api", $"repos/{repo}/actions/runs/{runId}"], root);
        using var doc = JsonDocument.Parse(json);
        return ParseRun(doc.RootElement);
    }

    private static async Task<List<(string Name, string Status, string Conclusion)>> ListRunJobsAsync(string root, string repo, long runId)
    {
        var json = await Program.Run("gh", ["api", $"repos/{repo}/actions/runs/{runId}/jobs?per_page=100"], root);
        using var doc = JsonDocument.Parse(json);
        var list = new List<(string, string, string)>();
        if (!doc.RootElement.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var el in jobs.EnumerateArray())
        {
            list.Add((
                GetString(el, "name"),
                GetString(el, "status"),
                GetString(el, "conclusion")));
        }
        return list;
    }

    private static async Task<DateTimeOffset?> TryGetJobStartedAtAsync(string root, string repo, long runId, string jobName)
    {
        try
        {
            var json = await Program.Run("gh", ["api", $"repos/{repo}/actions/runs/{runId}/jobs?per_page=100"], root);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var el in jobs.EnumerateArray())
            {
                if (string.Equals(GetString(el, "name"), jobName, StringComparison.OrdinalIgnoreCase))
                {
                    var started = ParseDate(GetString(el, "started_at"));
                    if (started > DateTimeOffset.MinValue) return started;
                }
            }
        }
        catch
        {
            // Fallback to run creation timestamp.
        }
        return null;
    }

    private static async Task<string?> TryReadPublishedAppVersionAsync(string root, string repo, string tag)
    {
        try
        {
            var json = await Program.Run("gh", ["api", $"repos/{repo}/releases/tags/{tag}"], root);
            using var doc = JsonDocument.Parse(json);
            var body = GetString(doc.RootElement, "body");
            var match = Regex.Match(body, @"^ChameLab v([0-9]+\.[0-9]+\.[0-9]+(?:-dev\.[0-9]+)?)\b", RegexOptions.Multiline);
            return match.Success ? match.Groups[1].Value : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task VerifyReleaseAssetsAsync(string root, string repo, string tag, string sha, bool strictCommitMatch)
    {
        var json = await Program.Run("gh", ["api", $"repos/{repo}/releases/tags/{tag}"], root);
        using var doc = JsonDocument.Parse(json);
        var body = GetString(doc.RootElement, "body");
        var assets = new List<string>();
        if (doc.RootElement.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in arr.EnumerateArray())
            {
                if (GetString(asset, "state") == "uploaded")
                    assets.Add(GetString(asset, "name"));
            }
        }

        var expectedCommitLine = "Built from commit " + sha;
        if (!body.Contains(expectedCommitLine, StringComparison.Ordinal))
        {
            if (strictCommitMatch)
                throw new InvalidDataException($"Release '{tag}' does not match expected commit {sha}.");
            Log($"Note: '{tag}' release was superseded by a newer commit; skipping strict SHA check for '{tag}'.");
            return;
        }

        if (body.Contains("<!-- apple-pending -->", StringComparison.Ordinal))
            throw new InvalidDataException($"Release '{tag}' still contains <!-- apple-pending --> marker.");

        var requiredPatterns = new (string Label, string Pattern)[]
        {
            ("Ultra firmware", @"^ultra-dfu-app-.*\.zip$"),
            ("Lite firmware", @"^lite-dfu-app-.*\.zip$"),
            ("Windows installer", @"^chamelab-.*-win-x64\.exe$"),
            ("Linux AppImage/run", @"^chamelab-.*-linux-x64\.run$"),
            ("Linux deb", @"^chamelab-.*-linux-x64\.deb$"),
            ("Linux rpm", @"^chamelab-.*-linux-x64\.rpm$"),
            ("macOS arm64 dmg", @"^chamelab-.*-osx-arm64\.dmg$"),
            ("macOS arm64 pkg", @"^chamelab-.*-osx-arm64\.pkg$"),
            ("macOS x64 dmg", @"^chamelab-.*-osx-x64\.dmg$"),
            ("macOS x64 pkg", @"^chamelab-.*-osx-x64\.pkg$"),
            ("Android arm64 apk", @"^chamelab-.*-android-arm64\.apk$"),
            ("Android arm apk", @"^chamelab-.*-android-arm\.apk$"),
            ("iOS ipa", @"^chamelab-.*-ios\.ipa$"),
            ("Web app zip", @"^chamelab-.*-web\.zip$"),
            ("macOS CLI zip", @"^client-.*-macos\.zip$"),
        };

        var missing = new List<string>();
        foreach (var (label, pattern) in requiredPatterns)
        {
            if (!assets.Any(a => Regex.IsMatch(a, pattern, RegexOptions.IgnoreCase)))
                missing.Add(label);
        }

        if (missing.Count > 0)
            throw new InvalidDataException($"Release '{tag}' is missing expected asset(s): {string.Join(", ", missing)}");

        Log($"Verified release '{tag}': {assets.Count} uploaded assets, Apple packages present.");
    }

    private static async Task PrintFailedLogsAsync(string root, string repo, long runId)
    {
        try
        {
            var logs = await Program.Run("gh", ["run", "view", runId.ToString(CultureInfo.InvariantCulture), "--repo", repo, "--log-failed"], root);
            var lines = logs.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var tail = lines.Length > 60 ? lines[^60..] : lines;
            Console.Error.WriteLine("--- Failed job log tail ---");
            Console.Error.WriteLine(string.Join('\n', tail));
            Console.Error.WriteLine("--- End of log tail ---");
        }
        catch
        {
            // Ignore log fetch errors; caller prints run URL and failure reason.
        }
    }

    private static WorkflowRunInfo ParseRun(JsonElement el) => new(
        Id: el.GetProperty("id").GetInt64(),
        Status: GetString(el, "status"),
        Conclusion: GetString(el, "conclusion"),
        HeadSha: GetString(el, "head_sha"),
        HeadBranch: GetString(el, "head_branch"),
        Event: GetString(el, "event"),
        DisplayTitle: GetString(el, "display_title"),
        HtmlUrl: GetString(el, "html_url"),
        RunAttempt: el.TryGetProperty("run_attempt", out var att) && att.ValueKind == JsonValueKind.Number ? att.GetInt32() : 1,
        CreatedAt: ParseDate(GetString(el, "created_at")),
        UpdatedAt: ParseDate(GetString(el, "updated_at")));

    private static string GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;

    private static void Log(string message) =>
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
}
