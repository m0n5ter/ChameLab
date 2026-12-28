using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ChameLab.Tools;

internal static partial class ReleaseAutomation
{
    [GeneratedRegex(@"^v?(?<major>\d+)\.(?<minor>\d+)(?:\.(?<patch>\d+))?$")]
    private static partial Regex TagVersionPattern();

    [GeneratedRegex(@"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?<suffix>-[A-Za-z0-9]+)?(?:[.-]dev\.\d+)?$")]
    private static partial Regex FirmwareVersionPattern();

    [GeneratedRegex(@"[.-]dev\.\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex FirmwareDevSuffixPattern();

    internal static string NormalizeTag(string input)
    {
        var trimmed = input.Trim();
        var match = TagVersionPattern().Match(trimmed);
        if (!match.Success)
            throw new ArgumentException($"Invalid release version '{input}'. Expected format vX.Y.Z (e.g. v2.1.98).");
        var patch = match.Groups["patch"].Success ? match.Groups["patch"].Value : "0";
        return $"v{match.Groups["major"].Value}.{match.Groups["minor"].Value}.{patch}";
    }

    internal static string ComputeNextTag(string? latestTag)
    {
        if (string.IsNullOrWhiteSpace(latestTag)) return "v0.1.0";
        var match = TagVersionPattern().Match(latestTag.Trim());
        if (!match.Success)
            throw new InvalidDataException($"Could not parse latest release tag '{latestTag}'.");
        var major = int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture);
        var minor = int.Parse(match.Groups["minor"].Value, CultureInfo.InvariantCulture);
        var patch = match.Groups["patch"].Success ? int.Parse(match.Groups["patch"].Value, CultureInfo.InvariantCulture) : 0;
        return $"v{major}.{minor}.{patch + 1}";
    }

    internal static bool IsDevFirmwareVersion(string version) => FirmwareDevSuffixPattern().IsMatch(version.Trim());

    internal static string ComputeBumpedFirmwareVersion(string current)
    {
        var trimmed = current.Trim();
        var match = FirmwareVersionPattern().Match(trimmed);
        if (!match.Success)
            throw new InvalidDataException($"Could not parse firmware/VERSION '{current}'. Expected format like 2.6.60-cl or 2.6.60-cl.dev.1.");
        var major = int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture);
        var minor = int.Parse(match.Groups["minor"].Value, CultureInfo.InvariantCulture);
        var patch = int.Parse(match.Groups["patch"].Value, CultureInfo.InvariantCulture);
        var suffix = match.Groups["suffix"].Success ? match.Groups["suffix"].Value : "";
        return $"{major}.{minor}.{patch + 1}{suffix}";
    }

    public static async Task RunDevPushAsync(string root, string[] args)
    {
        ConfigureConsoleUtf8();
        Environment.CurrentDirectory = root;
        var skipTests = false;
        var skipChecks = false;
        var noWait = false;
        var watchOnly = false;
        string? watchSha = null;
        string? commitMessage = null;
        var maxAppleReruns = 2;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h":
                    PrintDevPushHelp();
                    return;
                case "--skip-tests": skipTests = true; break;
                case "--skip-checks": skipChecks = true; skipTests = true; break;
                case "--no-wait": noWait = true; break;
                case "--watch-only":
                    watchOnly = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-')) watchSha = args[++i];
                    break;
                case "-m" or "--message":
                    if (i + 1 >= args.Length) throw new ArgumentException("Missing commit message after " + args[i]);
                    commitMessage = args[++i];
                    break;
                case "--max-apple-reruns":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out maxAppleReruns) || maxAppleReruns < 0)
                        throw new ArgumentException("Invalid value for --max-apple-reruns.");
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{args[i]}'. Run with --help.");
            }
        }

        if (watchOnly)
        {
            await CiMonitor.VerifyGhAuthAsync(root);
            var targetSha = string.IsNullOrWhiteSpace(watchSha)
                ? (await Program.Run("git", ["rev-parse", "HEAD"], root)).Trim()
                : (await Program.Run("git", ["rev-parse", watchSha], root)).Trim();
            await CiMonitor.WatchPublicationAsync(root, targetSha, "dev", isTag: false, maxAppleReruns);
            return;
        }

        await EnsureOnMainAndSyncedAsync(root, fetchTags: false);
        if (!noWait) await CiMonitor.VerifyGhAuthAsync(root);

        var status = (await Program.Run("git", ["status", "--porcelain"], root)).Trim();
        if (status.Length > 0)
        {
            Console.WriteLine("Uncommitted changes detected:");
            Console.WriteLine(status);
            if (string.IsNullOrWhiteSpace(commitMessage))
            {
                Console.Write("\nEnter commit message to commit all changes (leave empty to abort): ");
                commitMessage = Console.ReadLine()?.Trim();
                if (string.IsNullOrWhiteSpace(commitMessage))
                {
                    Console.WriteLine("Aborted.");
                    return;
                }
            }
        }

        if (!skipChecks)
            await RunLocalChecksAsync(root, runTests: !skipTests);

        if (status.Length > 0 && !string.IsNullOrWhiteSpace(commitMessage))
        {
            await RunStreamingAsync("git", ["add", "-A"], root);
            await RunStreamingAsync("git", ["commit", "-m", commitMessage], root);
        }

        var aheadCount = int.Parse((await Program.Run("git", ["rev-list", "--count", "origin/main..HEAD"], root)).Trim(), CultureInfo.InvariantCulture);
        var headSha = (await Program.Run("git", ["rev-parse", "HEAD"], root)).Trim();

        if (aheadCount == 0)
        {
            Console.WriteLine($"Branch main is already up to date with origin/main ({headSha[..8]}).");
            if (noWait) return;
            Console.Write("Monitor existing CI build for HEAD instead? [Y/n]: ");
            var answer = Console.ReadLine()?.Trim();
            if (!string.IsNullOrEmpty(answer) && !answer.StartsWith('y') && !answer.StartsWith('Y'))
                return;
        }
        else
        {
            Console.WriteLine($"Pushing {aheadCount} commit(s) to origin/main ({headSha[..8]})...");
            await RunStreamingAsync("git", ["push", "origin", "main"], root);
        }

        if (!noWait)
            await CiMonitor.WatchPublicationAsync(root, headSha, "dev", isTag: false, maxAppleReruns);
    }

    public static async Task RunReleaseAsync(string root, string[] args)
    {
        ConfigureConsoleUtf8();
        Environment.CurrentDirectory = root;
        string? requestedVersion = null;
        string? explicitFwVersion = null;
        var skipTests = false;
        var skipChecks = false;
        var skipChangelog = false;
        var noAi = false;
        var autoAccept = false;
        var dryRun = false;
        var noWait = false;
        var watchOnly = false;
        var maxAppleReruns = 2;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h":
                    PrintReleaseHelp();
                    return;
                case "--fw-version":
                    if (i + 1 >= args.Length) throw new ArgumentException("Missing value after --fw-version.");
                    explicitFwVersion = args[++i].Trim();
                    break;
                case "--skip-tests": skipTests = true; break;
                case "--skip-checks": skipChecks = true; skipTests = true; break;
                case "--skip-changelog": skipChangelog = true; break;
                case "--no-ai": noAi = true; break;
                case "--yes" or "-y": autoAccept = true; break;
                case "--dry-run": dryRun = true; break;
                case "--no-wait": noWait = true; break;
                case "--watch-only": watchOnly = true; break;
                case "--max-apple-reruns":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out maxAppleReruns) || maxAppleReruns < 0)
                        throw new ArgumentException("Invalid value for --max-apple-reruns.");
                    break;
                default:
                    if (!args[i].StartsWith('-') && requestedVersion is null)
                        requestedVersion = args[i];
                    else
                        throw new ArgumentException($"Unknown option '{args[i]}'. Run with --help.");
                    break;
            }
        }

        if (watchOnly)
        {
            await CiMonitor.VerifyGhAuthAsync(root);
            var tagToWatch = requestedVersion is not null
                ? NormalizeTag(requestedVersion)
                : await GetLatestReleaseTagAsync(root) ?? throw new InvalidDataException("No v* release tag found.");
            var tagSha = (await Program.Run("git", ["rev-list", "-n", "1", tagToWatch], root)).Trim();
            await CiMonitor.WatchPublicationAsync(root, tagSha, tagToWatch, isTag: true, maxAppleReruns);
            return;
        }

        await EnsureOnMainAndSyncedAsync(root, fetchTags: true);
        if (!noWait && !dryRun) await CiMonitor.VerifyGhAuthAsync(root);

        var prevTag = await GetLatestReleaseTagAsync(root);
        var nextTag = requestedVersion is not null ? NormalizeTag(requestedVersion) : ComputeNextTag(prevTag);

        if (await TagExistsAsync(root, nextTag))
            throw new InvalidOperationException($"Tag '{nextTag}' already exists locally or on origin.");

        Console.WriteLine($"Preparing release {nextTag} (previous: {prevTag ?? "none"})");

        if (!skipChecks && !dryRun)
            await RunLocalChecksAsync(root, runTests: !skipTests);

        var includeDirtyInDryRun = false;
        var initialStatus = (await Program.Run("git", ["status", "--porcelain"], root)).TrimEnd();
        if (initialStatus.Length > 0)
        {
            Console.WriteLine("\nUncommitted working-tree changes:");
            Console.WriteLine(initialStatus);

            var diffStatDirty = await Program.Run("git", ["diff", "HEAD", "--stat"], root);
            var diffBodyDirty = await Program.Run("git", ["diff", "HEAD"], root);
            var recentSubjects = (await Program.Run("git", ["log", "-n", "10", "--format=%s"], root)).Trim();

            string? autoCommitMessage = null;
            if (!noAi)
            {
                var generated = await ChangelogGenerator.GenerateCommitMessageWithLlmAsync(
                    root, initialStatus, diffStatDirty, diffBodyDirty, recentSubjects);
                if (!string.IsNullOrWhiteSpace(generated.Message))
                {
                    autoCommitMessage = generated.Message;
                    Console.WriteLine($"Generated commit message ({generated.Provider}): {autoCommitMessage}");
                }
                else
                {
                    Console.WriteLine($"Could not auto-generate commit message ({generated.Error}).");
                }
            }

            if (dryRun)
            {
                includeDirtyInDryRun = true;
                Console.WriteLine($"[dry-run] Would first commit uncommitted changes as: \"{autoCommitMessage ?? "(manual message)"}\"");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(autoCommitMessage))
                {
                    if (autoAccept)
                        throw new InvalidOperationException("Uncommitted changes present and commit message could not be auto-generated.");
                    Console.Write("Enter commit message for uncommitted changes (leave empty to abort): ");
                    autoCommitMessage = Console.ReadLine()?.Trim();
                    if (string.IsNullOrWhiteSpace(autoCommitMessage)) { Console.WriteLine("Aborted."); return; }
                }

                Console.WriteLine($"Committing uncommitted changes: {autoCommitMessage}");
                await RunStreamingAsync("git", ["add", "-A"], root);
                await RunStreamingAsync("git", ["commit", "-m", autoCommitMessage], root);
            }
        }

        // Determine firmware version
        var fwVersionPath = Path.Combine(root, "firmware", "VERSION");
        var originalFwContent = await File.ReadAllTextAsync(fwVersionPath);
        var currentFw = originalFwContent.Trim();
        var (targetFw, firmwareChanged) = await ResolveTargetFirmwareVersionAsync(
            root, currentFw, explicitFwVersion, includeDirtyInDryRun, autoAccept || dryRun);

        Console.WriteLine($"Firmware version: v{targetFw}{(targetFw != currentFw ? $" (bumped from v{currentFw})" : " (unchanged)")}");

        var enChangelogPath = Path.Combine(root, "CHANGELOG.md");
        var ruChangelogPath = Path.Combine(root, "CHANGELOG.ru.md");
        var originalEnContent = await File.ReadAllTextAsync(enChangelogPath);
        var originalRuContent = await File.ReadAllTextAsync(ruChangelogPath);

        var releaseDate = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var newEnContent = originalEnContent;
        var newRuContent = originalRuContent;
        var editedManually = false;

        if (!skipChangelog)
        {
            var enLines = originalEnContent.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var ruLines = originalRuContent.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var enUnreleased = ChangelogGenerator.ExtractUnreleasedBullets(enLines);
            var ruUnreleased = ChangelogGenerator.ExtractUnreleasedBullets(ruLines);
            var enExample = ChangelogGenerator.ExtractLatestReleaseExample(enLines);
            var ruExample = ChangelogGenerator.ExtractLatestReleaseExample(ruLines);

            var range = prevTag is not null ? $"{prevTag}..HEAD" : "HEAD";
            var gitLog = await Program.Run("git", ["log", range, "--stat", "--no-merges"], root);
            var subjectsRaw = await Program.Run("git", ["log", range, "--format=%s", "--no-merges"], root);
            var subjects = subjectsRaw.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            var diffStat = includeDirtyInDryRun ? await Program.Run("git", ["diff", "--stat"], root) : "";

            string? extraHint = null;
            while (true)
            {
                ChangelogDraft draft;
                if (!noAi)
                {
                    var gen = await ChangelogGenerator.GenerateWithLlmAsync(
                        root, nextTag, releaseDate, targetFw, firmwareChanged,
                        enUnreleased, ruUnreleased, enExample, ruExample, gitLog, diffStat, extraHint);
                    if (gen.Draft is not null)
                    {
                        Console.WriteLine($"Changelog generated using {gen.Provider}.");
                        draft = gen.Draft;
                    }
                    else
                    {
                        Console.WriteLine($"Auto-generation unavailable ({gen.Error}). Using deterministic draft.");
                        draft = ChangelogGenerator.BuildFallbackDraft(enUnreleased, ruUnreleased, subjects);
                    }
                }
                else
                {
                    draft = ChangelogGenerator.BuildFallbackDraft(enUnreleased, ruUnreleased, subjects);
                }

                newEnContent = ChangelogGenerator.InsertReleaseSection(
                    originalEnContent, nextTag, releaseDate, targetFw, isRussian: false, draft.EnSummary, draft.EnDetails);
                newRuContent = ChangelogGenerator.InsertReleaseSection(
                    originalRuContent, nextTag, releaseDate, targetFw, isRussian: true, draft.RuSummary, draft.RuDetails);

                PrintChangelogPreview(nextTag, releaseDate, targetFw, draft);

                if (dryRun)
                {
                    Console.WriteLine("[dry-run] No files modified, no commit/tag created, nothing pushed.");
                    return;
                }

                if (autoAccept) break;

                Console.Write("\n[Y] Accept  [E] Edit in editor  [R] Regenerate  [N] Abort: ");
                var key = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(key) || key is "y" or "yes")
                    break;
                if (key is "n" or "no")
                {
                    Console.WriteLine("Aborted without modifying files.");
                    return;
                }
                if (key is "r" or "regen" or "regenerate")
                {
                    Console.Write("Optional instruction for regeneration (or Enter to retry): ");
                    extraHint = Console.ReadLine()?.Trim();
                    continue;
                }
                if (key is "e" or "edit")
                {
                    await File.WriteAllTextAsync(enChangelogPath, newEnContent, new UTF8Encoding(false));
                    await File.WriteAllTextAsync(ruChangelogPath, newRuContent, new UTF8Encoding(false));
                    OpenInEditor(enChangelogPath, ruChangelogPath);
                    Console.Write("Edit CHANGELOG.md and CHANGELOG.ru.md, save them, then press Enter to continue (or type 'abort'): ");
                    var afterEdit = Console.ReadLine()?.Trim().ToLowerInvariant();
                    if (afterEdit is "abort" or "n" or "no")
                    {
                        await File.WriteAllTextAsync(enChangelogPath, originalEnContent);
                        await File.WriteAllTextAsync(ruChangelogPath, originalRuContent);
                        Console.WriteLine("Restored original changelogs and aborted.");
                        return;
                    }
                    newEnContent = await File.ReadAllTextAsync(enChangelogPath);
                    newRuContent = await File.ReadAllTextAsync(ruChangelogPath);
                    editedManually = true;
                    break;
                }
            }
        }
        else if (dryRun)
        {
            Console.WriteLine($"[dry-run] Would validate existing {nextTag} changelog section, run checks, tag {nextTag}, and push.");
            return;
        }

        // Write updated files (with rollback if validation or tests fail before commit)
        var modifiedOnDisk = false;
        try
        {
            if (targetFw != currentFw)
            {
                var fwNewline = originalFwContent.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n"
                    : originalFwContent.EndsWith('\n') ? "\n" : "";
                await File.WriteAllTextAsync(fwVersionPath, targetFw + fwNewline, new UTF8Encoding(false));
                modifiedOnDisk = true;
            }

            if (!skipChangelog && !editedManually)
            {
                await File.WriteAllTextAsync(enChangelogPath, newEnContent, new UTF8Encoding(false));
                await File.WriteAllTextAsync(ruChangelogPath, newRuContent, new UTF8Encoding(false));
                modifiedOnDisk = true;
            }
            else if (editedManually)
            {
                modifiedOnDisk = true;
            }

            ValidateReleaseChangelogs(enChangelogPath, ruChangelogPath, nextTag, targetFw);

            Console.WriteLine("\n--- Announcement preview (dry-run) ---");
            await ReleaseAnnouncer.Run(nextTag, dryRun: true);

            if (!autoAccept)
            {
                Console.Write($"\nReady to commit, tag {nextTag}, and push to origin. Proceed? [Y/n]: ");
                var confirm = Console.ReadLine()?.Trim();
                if (!string.IsNullOrEmpty(confirm) && !confirm.StartsWith('y') && !confirm.StartsWith('Y'))
                    throw new OperationCanceledException("Cancelled by user before commit.");
            }

            // Commit and tag
            var filesToStage = new List<string> { "CHANGELOG.md", "CHANGELOG.ru.md" };
            if (targetFw != currentFw) filesToStage.Add("firmware/VERSION");
            var addArgs = new List<string> { "add", "--" };
            addArgs.AddRange(filesToStage);
            await RunStreamingAsync("git", addArgs, root);

            var staged = (await Program.Run("git", ["diff", "--cached", "--name-only"], root)).Trim();
            if (staged.Length > 0)
            {
                var commitTitle = BuildReleaseCommitMessage(nextTag, targetFw, firmwareChanged);
                await RunStreamingAsync("git", ["commit", "-m", commitTitle], root);
            }
            modifiedOnDisk = false;

            await RunStreamingAsync("git", ["tag", nextTag], root);
            var releaseSha = (await Program.Run("git", ["rev-parse", "HEAD"], root)).Trim();

            Console.WriteLine($"Pushing main and tag {nextTag} ({releaseSha[..8]}) to origin...");
            await RunStreamingAsync("git", ["push", "origin", "main", nextTag], root);

            if (!noWait)
                await CiMonitor.WatchPublicationAsync(root, releaseSha, nextTag, isTag: true, maxAppleReruns);
        }
        catch
        {
            if (modifiedOnDisk)
            {
                Console.Error.WriteLine("Restoring CHANGELOG.md, CHANGELOG.ru.md, and firmware/VERSION after failure...");
                await File.WriteAllTextAsync(enChangelogPath, originalEnContent);
                await File.WriteAllTextAsync(ruChangelogPath, originalRuContent);
                await File.WriteAllTextAsync(fwVersionPath, originalFwContent);
            }
            throw;
        }
    }

    private static async Task EnsureOnMainAndSyncedAsync(string root, bool fetchTags)
    {
        var branch = (await Program.Run("git", ["rev-parse", "--abbrev-ref", "HEAD"], root)).Trim();
        if (!string.Equals(branch, "main", StringComparison.Ordinal))
            throw new InvalidOperationException($"Expected branch 'main', but current branch is '{branch}'.");

        Console.WriteLine("Fetching origin...");
        var fetchArgs = fetchTags ? new[] { "fetch", "origin", "--tags", "--force" } : new[] { "fetch", "origin" };
        await Program.Run("git", fetchArgs, root);

        var behind = int.Parse((await Program.Run("git", ["rev-list", "--count", "HEAD..origin/main"], root)).Trim(), CultureInfo.InvariantCulture);
        if (behind > 0)
            throw new InvalidOperationException($"Local 'main' is {behind} commit(s) behind 'origin/main'. Pull/rebase first.");
    }

    private static async Task<string?> GetLatestReleaseTagAsync(string root)
    {
        var tags = (await Program.Run("git", ["tag", "--list", "v*", "--sort=-v:refname"], root))
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tags.FirstOrDefault(t => TagVersionPattern().IsMatch(t));
    }

    private static async Task<bool> TagExistsAsync(string root, string tag)
    {
        var local = (await Program.Run("git", ["tag", "--list", tag], root)).Trim();
        if (local.Length > 0) return true;
        var remote = (await Program.Run("git", ["ls-remote", "--tags", "origin", "refs/tags/" + tag], root)).Trim();
        return remote.Length > 0;
    }

    private static async Task<(string TargetVersion, bool FirmwareChanged)> ResolveTargetFirmwareVersionAsync(
        string root,
        string currentFw,
        string? explicitFwVersion,
        bool includeDirtyInRelease,
        bool nonInteractive)
    {
        if (!string.IsNullOrWhiteSpace(explicitFwVersion))
            return (explicitFwVersion, explicitFwVersion != currentFw);

        var lastFwBumpCommit = (await Program.Run("git", ["log", "-1", "--format=%H", "--", "firmware/VERSION"], root)).Trim();
        var committedFwChanges = string.IsNullOrEmpty(lastFwBumpCommit)
            ? 0
            : int.Parse((await Program.Run("git", ["rev-list", "--count", $"{lastFwBumpCommit}..HEAD", "--", "firmware"], root)).Trim(), CultureInfo.InvariantCulture);

        var dirtyFwChanges = false;
        if (includeDirtyInRelease)
        {
            var dirtyFw = (await Program.Run("git", ["status", "--porcelain", "--", "firmware"], root))
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            dirtyFwChanges = dirtyFw.Any(l => !l.TrimEnd().EndsWith("firmware/VERSION", StringComparison.Ordinal));
        }

        var isDevFw = IsDevFirmwareVersion(currentFw);
        if (!isDevFw && committedFwChanges == 0 && !dirtyFwChanges)
            return (currentFw, false);

        var suggested = ComputeBumpedFirmwareVersion(currentFw);
        if (nonInteractive)
            return (suggested, true);

        Console.Write($"Firmware changes detected (current: {currentFw}). Bump firmware/VERSION to [{suggested}] (or enter custom): ");
        var input = Console.ReadLine()?.Trim();
        var chosen = string.IsNullOrEmpty(input) ? suggested : input;
        if (IsDevFirmwareVersion(chosen))
            throw new InvalidOperationException($"Release firmware version cannot keep a dev suffix ('{chosen}').");
        return (chosen, true);
    }

    private static void ValidateReleaseChangelogs(string enPath, string ruPath, string tag, string targetFw)
    {
        var en = ReleaseAnnouncer.Section(enPath, tag)
            ?? throw new InvalidDataException($"CHANGELOG.md does not contain a valid section for {tag}.");
        var ru = ReleaseAnnouncer.Section(ruPath, tag)
            ?? throw new InvalidDataException($"CHANGELOG.ru.md does not contain a valid section for {tag}.");

        if (en.Bullets.Count == 0) throw new InvalidDataException($"CHANGELOG.md section for {tag} has no summary bullets.");
        if (ru.Bullets.Count == 0) throw new InvalidDataException($"CHANGELOG.ru.md section for {tag} has no summary bullets.");

        var expectedFw = "v" + targetFw;
        if (!string.Equals(en.Firmware, expectedFw, StringComparison.Ordinal))
            throw new InvalidDataException($"CHANGELOG.md firmware header '{en.Firmware}' does not match expected '{expectedFw}'.");
        if (!string.Equals(ru.Firmware, expectedFw, StringComparison.Ordinal))
            throw new InvalidDataException($"CHANGELOG.ru.md firmware header '{ru.Firmware}' does not match expected '{expectedFw}'.");

        CheckSectionForTypographicDashes(enPath, tag);
        CheckSectionForTypographicDashes(ruPath, tag);
    }

    private static void CheckSectionForTypographicDashes(string path, string tag)
    {
        var lines = File.ReadAllLines(path);
        var start = Array.FindIndex(lines, l => l.StartsWith("## [" + tag + "]", StringComparison.OrdinalIgnoreCase));
        if (start < 0) return;
        foreach (var line in lines.Skip(start).TakeWhile((l, i) => i == 0 || !l.StartsWith("## ", StringComparison.Ordinal)))
        {
            if (ChangelogGenerator.HasTypographicDash(line))
                throw new InvalidDataException($"{Path.GetFileName(path)} contains a typographic dash in {tag} section: {line}");
        }
    }

    private static void PrintChangelogPreview(string tag, string date, string fwVersion, ChangelogDraft draft)
    {
        Console.WriteLine();
        Console.WriteLine("================ CHANGELOG.md PREVIEW ================");
        Console.WriteLine(ChangelogGenerator.RenderReleaseSection(tag, date, fwVersion, isRussian: false, draft.EnSummary, draft.EnDetails, Environment.NewLine).TrimEnd());
        Console.WriteLine();
        Console.WriteLine("=============== CHANGELOG.ru.md PREVIEW ==============");
        Console.WriteLine(ChangelogGenerator.RenderReleaseSection(tag, date, fwVersion, isRussian: true, draft.RuSummary, draft.RuDetails, Environment.NewLine).TrimEnd());
        Console.WriteLine("======================================================");
        Console.WriteLine("Google Play EN preview:");
        Console.WriteLine(ReleaseAnnouncer.PlayNotes(draft.EnSummary));
        Console.WriteLine("\nGoogle Play RU preview:");
        Console.WriteLine(ReleaseAnnouncer.PlayNotes(draft.RuSummary));
    }

    private static async Task RunLocalChecksAsync(string root, bool runTests)
    {
        Console.WriteLine("\nRunning local verification checks...");
        HardnestedTools.Generate(root, check: true);
        await Program.CheckLanguages();

        var i18nScript = Path.Combine(root, "website", "i18n", "check.py");
        if (File.Exists(i18nScript))
        {
            var python = await FindWorkingPythonAsync(root);
            if (python is not null)
            {
                Console.WriteLine("Checking website i18n translations...");
                await RunStreamingAsync(python, [i18nScript], root);
            }
            else
            {
                Console.WriteLine("Warning: Python not found; skipping website/i18n/check.py.");
            }
        }

        if (runTests)
        {
            Console.WriteLine("\nRunning ChameLab.Tests (Release)...");
            await RunStreamingAsync("dotnet", ["test", "software/chamelab/ChameLab.Tests", "-c", "Release", "--nologo"], root);

            Console.WriteLine("\nRunning ChameLab.Cli.Tests (Release)...");
            await RunStreamingAsync("dotnet", ["test", "software/chamelab/ChameLab.Cli.Tests", "-c", "Release", "--nologo"], root);

            Console.WriteLine("\nBuilding ChameLab.Desktop (Release)...");
            await RunStreamingAsync("dotnet", ["build", "software/chamelab/ChameLab.Desktop", "-c", "Release", "--nologo"], root);
        }

        Console.WriteLine("Local checks passed.");
    }

    private static async Task<string?> FindWorkingPythonAsync(string root)
    {
        var candidates = OperatingSystem.IsWindows()
            ? new[] { "python", "py", "python3" }
            : new[] { "python3", "python" };

        foreach (var candidate in candidates)
        {
            try
            {
                await Program.Run(candidate, ["--version"], root);
                return candidate;
            }
            catch
            {
                // Ignore missing or Windows Store stub executable.
            }
        }
        return null;
    }

    private static void OpenInEditor(params string[] paths)
    {
        var editor = Environment.GetEnvironmentVariable("EDITOR");
        if (!string.IsNullOrWhiteSpace(editor))
        {
            StartDetached(editor, paths);
            return;
        }

        if (ChangelogGenerator.FindExecutableOnPath("code") is { } codePath)
        {
            StartDetached(codePath, paths);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var path in paths) StartDetached("notepad.exe", [path]);
        }
    }

    private static void StartDetached(string executable, IEnumerable<string> args)
    {
        try
        {
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            Process.Start(start);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not launch editor '{executable}': {ex.Message}");
        }
    }

    private static void ConfigureConsoleUtf8()
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.InputEncoding = new UTF8Encoding(false);
        }
        catch
        {
            // Ignore when stdout/stdin is redirected in non-interactive hosts.
        }
    }

    private static string BuildReleaseCommitMessage(string tag, string fwVersion, bool firmwareChanged) =>
        firmwareChanged ? $"Release {tag} (firmware v{fwVersion})" : $"Release {tag}";

    private static async Task RunStreamingAsync(string executable, IEnumerable<string> args, string workingDirectory)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new IOException("Could not start " + executable);
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new IOException($"{executable} exited with code {process.ExitCode}.");
    }

    private static void PrintDevPushHelp()
    {
        Console.WriteLine(
            """
            Usage: ChameLab.Tools dev-push [options]

            Runs local checks/tests, pushes main to origin, and tracks the full dev CI pipeline
            (Push handler -> Pages deploy -> Apple build with retries -> final Pages/AltStore refresh).

            Options:
              -m, --message TEXT         Commit uncommitted changes with TEXT before pushing
              --skip-tests               Skip dotnet test and desktop build (keep fast checks)
              --skip-checks              Skip all local checks and tests
              --watch-only [SHA]         Only watch CI for HEAD (or SHA) without pushing
              --no-wait                  Push without waiting for GitHub Actions
              --max-apple-reruns N       Manual gh run rerun --failed attempts after auto-retries (default: 2)
            """);
    }

    private static void PrintReleaseHelp()
    {
        Console.WriteLine(
            """
            Usage: ChameLab.Tools release [vX.Y.Z] [options]

            Prepares a tagged release: bumps firmware/VERSION when firmware changed, auto-generates
            bilingual CHANGELOG.md and CHANGELOG.ru.md sections (with interactive preview/edit),
            runs local checks/tests, commits, tags, pushes, and tracks the full CI pipeline.

            LLM auto-generation checks (in order):
              CHAMELAB_LLM_CMD, Antigravity CLI (agy), GEMINI_API_KEY / GOOGLE_API_KEY,
              OPENAI_API_KEY, ANTHROPIC_API_KEY, or other CLI on PATH (claude, gemini, codex).
              Override with CHAMELAB_LLM_PROVIDER (e.g. agy), CHAMELAB_AGY_MODEL, CHAMELAB_AGY_EFFORT.

            Options:
              [vX.Y.Z]                   Release tag (defaults to next patch version after latest v* tag)
              --fw-version VERSION       Explicitly set firmware/VERSION (e.g. 2.6.61-cl)
              --skip-tests               Skip dotnet test and desktop build (keep fast checks)
              --skip-checks              Skip all local checks and tests
              --skip-changelog           Use already-prepared CHANGELOG.md and CHANGELOG.ru.md sections
              --no-ai                    Skip LLM generation; create deterministic draft for editing
              -y, --yes                  Accept defaults and generated changelog without prompting
              --dry-run                  Generate and preview changelog without modifying files or pushing
              --watch-only               Only watch CI for an already-pushed tag
              --no-wait                  Commit, tag, and push without waiting for GitHub Actions
              --max-apple-reruns N       Manual gh run rerun --failed attempts after auto-retries (default: 2)
            """);
    }
}
