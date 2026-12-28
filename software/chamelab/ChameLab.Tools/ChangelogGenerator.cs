using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ChameLab.Tools;

internal sealed record ChangelogDraft(
    List<string> EnSummary,
    List<string> EnDetails,
    List<string> RuSummary,
    List<string> RuDetails);

internal sealed record LlmGenerationResult(
    ChangelogDraft? Draft,
    string Provider,
    string? Error);

internal static partial class ChangelogGenerator
{
    private const int MaxGitLogChars = 14000;
    private const int MaxDiffStatChars = 4000;
    private const int MaxCommitDiffChars = 10000;
    private const string ChangelogSchemaJson = """
        {
          "type": "object",
          "properties": {
            "en_summary": { "type": "array", "items": { "type": "string" } },
            "en_details": { "type": "array", "items": { "type": "string" } },
            "ru_summary": { "type": "array", "items": { "type": "string" } },
            "ru_details": { "type": "array", "items": { "type": "string" } }
          },
          "required": ["en_summary", "en_details", "ru_summary", "ru_details"]
        }
        """;
    private const string CommitMessageSchemaJson = """
        {
          "type": "object",
          "properties": {
            "commit_message": { "type": "string" }
          },
          "required": ["commit_message"]
        }
        """;
    private const int MinTypographicDashCodePoint = 0x2012;
    private const int MaxTypographicDashCodePoint = 0x2015;

    [GeneratedRegex(@"^##\s+\[unreleased\]", RegexOptions.IgnoreCase)]
    private static partial Regex UnreleasedHeadingPattern();

    [GeneratedRegex(@"^##\s+\[v\d+\.\d+", RegexOptions.IgnoreCase)]
    private static partial Regex VersionHeadingPattern();

    [GeneratedRegex(@"^\s*[-*•]\s+")]
    private static partial Regex BulletPrefixPattern();

    private static bool IsTypographicDash(char ch) => ch >= MinTypographicDashCodePoint && ch <= MaxTypographicDashCodePoint;

    internal static bool HasTypographicDash(string text)
    {
        foreach (var ch in text)
            if (IsTypographicDash(ch)) return true;
        return false;
    }

    internal static string SanitizeDashes(string text)
    {
        if (!HasTypographicDash(text)) return text;
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
            sb.Append(IsTypographicDash(ch) ? '-' : ch);
        return sb.ToString();
    }

    internal static List<string> ExtractUnreleasedBullets(string[] lines)
    {
        var start = Array.FindIndex(lines, l => UnreleasedHeadingPattern().IsMatch(l));
        if (start < 0) return [];
        var bullets = new List<string>();
        foreach (var raw in lines.Skip(start + 1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal)))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;
            if (BulletPrefixPattern().IsMatch(trimmed))
                bullets.Add(BulletPrefixPattern().Replace(trimmed, "").Trim());
            else if (bullets.Count > 0)
                bullets[^1] += " " + trimmed;
            else
                bullets.Add(trimmed);
        }
        return bullets;
    }

    internal static string ExtractLatestReleaseExample(string[] lines)
    {
        var start = Array.FindIndex(lines, l => VersionHeadingPattern().IsMatch(l));
        if (start < 0) return "";
        var section = new List<string> { lines[start] };
        foreach (var line in lines.Skip(start + 1))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal)) break;
            section.Add(line);
            if (section.Count >= 35) break;
        }
        return string.Join('\n', section).Trim();
    }

    internal static string RenderReleaseSection(
        string tag,
        string date,
        string firmwareVersion,
        bool isRussian,
        IReadOnlyList<string> summary,
        IReadOnlyList<string> details,
        string newline)
    {
        var fwLabel = isRussian ? "прошивка" : "firmware";
        var summaryHeading = isRussian ? "### Кратко" : "### Summary";
        var detailsHeading = isRussian ? "### Подробности" : "### Details";

        var sb = new StringBuilder();
        sb.Append("## [").Append(tag).Append("][").Append(date).Append("] · ")
          .Append(fwLabel).Append(" v").Append(firmwareVersion).Append(newline);
        sb.Append(newline);
        sb.Append(summaryHeading).Append(newline);
        sb.Append(newline);
        foreach (var item in summary)
            sb.Append(" - ").Append(SanitizeDashes(CleanBullet(item))).Append(newline);
        sb.Append(newline);
        sb.Append(detailsHeading).Append(newline);
        sb.Append(newline);
        foreach (var item in details)
            sb.Append(" - ").Append(SanitizeDashes(CleanBullet(item))).Append(newline);
        return sb.ToString();
    }

    internal static string InsertReleaseSection(
        string fileContent,
        string tag,
        string date,
        string firmwareVersion,
        bool isRussian,
        IReadOnlyList<string> summary,
        IReadOnlyList<string> details)
    {
        var newline = fileContent.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = fileContent.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var unreleasedIdx = Array.FindIndex(lines, l => UnreleasedHeadingPattern().IsMatch(l));
        if (unreleasedIdx < 0)
            throw new InvalidDataException("Could not find '## [unreleased]' heading in changelog.");

        var nextHeadingIdx = unreleasedIdx + 1;
        while (nextHeadingIdx < lines.Length && !lines[nextHeadingIdx].StartsWith("## ", StringComparison.Ordinal))
            nextHeadingIdx++;

        // If the exact target tag already sits right below [unreleased], replace it instead of duplicating.
        var tailStartIdx = nextHeadingIdx;
        if (nextHeadingIdx < lines.Length &&
            lines[nextHeadingIdx].StartsWith("## [" + tag + "]", StringComparison.OrdinalIgnoreCase))
        {
            tailStartIdx = nextHeadingIdx + 1;
            while (tailStartIdx < lines.Length && !lines[tailStartIdx].StartsWith("## ", StringComparison.Ordinal))
                tailStartIdx++;
        }

        var rendered = RenderReleaseSection(tag, date, firmwareVersion, isRussian, summary, details, newline);
        var result = new StringBuilder();
        for (var i = 0; i <= unreleasedIdx; i++)
            result.Append(lines[i]).Append(newline);
        result.Append(newline);
        result.Append(rendered);
        if (tailStartIdx < lines.Length)
        {
            result.Append(newline);
            for (var i = tailStartIdx; i < lines.Length; i++)
            {
                result.Append(lines[i]);
                if (i < lines.Length - 1) result.Append(newline);
            }
        }
        return result.ToString();
    }

    internal static ChangelogDraft ParseLlmDraft(string rawOutput)
    {
        var jsonText = ExtractJsonObject(rawOutput);
        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("LLM response root is not a JSON object.");

        var enSummary = ReadStringArray(root, "en_summary");
        var enDetails = ReadStringArray(root, "en_details");
        var ruSummary = ReadStringArray(root, "ru_summary");
        var ruDetails = ReadStringArray(root, "ru_details");

        if (enSummary.Count == 0 || enDetails.Count == 0 || ruSummary.Count == 0 || ruDetails.Count == 0)
            throw new InvalidDataException("LLM response is missing one or more required non-empty changelog arrays.");

        return new ChangelogDraft(enSummary, enDetails, ruSummary, ruDetails);
    }

    internal static ChangelogDraft BuildFallbackDraft(
        IReadOnlyList<string> enUnreleased,
        IReadOnlyList<string> ruUnreleased,
        IReadOnlyList<string> commitSubjects)
    {
        var enDetails = enUnreleased.Select(x => SanitizeDashes(CleanBullet(x))).Where(x => x.Length > 0).ToList();
        var ruDetails = ruUnreleased.Select(x => SanitizeDashes(CleanBullet(x))).Where(x => x.Length > 0).ToList();

        if (enDetails.Count == 0)
        {
            foreach (var subject in commitSubjects)
                enDetails.Add(SanitizeDashes("ChameLab: " + subject));
        }
        if (enDetails.Count == 0)
            enDetails.Add("ChameLab: Maintenance and bug fixes.");

        if (ruDetails.Count == 0)
            ruDetails.AddRange(enDetails);

        var enSummary = enDetails.Take(3).ToList();
        var ruSummary = ruDetails.Take(3).ToList();
        return new ChangelogDraft(enSummary, enDetails, ruSummary, ruDetails);
    }

    public static async Task<LlmGenerationResult> GenerateWithLlmAsync(
        string root,
        string tag,
        string date,
        string firmwareVersion,
        bool firmwareChanged,
        IReadOnlyList<string> enUnreleased,
        IReadOnlyList<string> ruUnreleased,
        string enExample,
        string ruExample,
        string gitLog,
        string workingTreeDiffStat,
        string? extraInstruction)
    {
        var prompt = BuildPrompt(
            tag, date, firmwareVersion, firmwareChanged,
            enUnreleased, ruUnreleased, enExample, ruExample,
            Truncate(gitLog, MaxGitLogChars),
            Truncate(workingTreeDiffStat, MaxDiffStatChars),
            extraInstruction);

        var forcedProvider = Environment.GetEnvironmentVariable("CHAMELAB_LLM_PROVIDER")?.Trim().ToLowerInvariant();
        var attempts = BuildProviderChain(forcedProvider, ChangelogSchemaJson);
        if (attempts.Count == 0)
            return new LlmGenerationResult(null, "none", "No LLM CLI (agy / claude / gemini / codex) or API key (GEMINI_API_KEY / OPENAI_API_KEY / ANTHROPIC_API_KEY) found.");

        var errors = new List<string>();
        foreach (var (name, invoke) in attempts)
        {
            try
            {
                Console.WriteLine($"Generating bilingual changelog via {name}...");
                var raw = await invoke(prompt, root);
                var draft = ParseLlmDraft(raw);
                return new LlmGenerationResult(draft, name, null);
            }
            catch (Exception ex)
            {
                var message = $"{name}: {ex.Message}";
                errors.Add(message);
                Console.WriteLine($"  Provider {name} failed ({ex.Message}); trying next option...");
            }
        }

        return new LlmGenerationResult(null, "failed", string.Join(" | ", errors));
    }

    internal static string ParseCommitMessage(string rawOutput)
    {
        var jsonText = ExtractJsonObject(rawOutput);
        using var doc = JsonDocument.Parse(jsonText);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("commit_message", out var prop) ||
            prop.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("LLM response is missing string property 'commit_message'.");

        var line = (prop.GetString() ?? "")
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "";
        line = SanitizeDashes(line).Trim().Trim('"', '\'', '`').TrimEnd('.');
        if (line.Length == 0)
            throw new InvalidDataException("LLM returned an empty commit message.");
        return line;
    }

    public static async Task<(string? Message, string Provider, string? Error)> GenerateCommitMessageWithLlmAsync(
        string root,
        string gitStatus,
        string diffStat,
        string diffBody,
        string recentSubjects)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Write a single concise Git commit subject line for the uncommitted changes in the ChameLab repository.");
        sb.AppendLine();
        sb.AppendLine("STRICT RULES:");
        sb.AppendLine("1. Output ONLY a valid JSON object: {\"commit_message\": \"...\"}.");
        sb.AppendLine("2. Imperative mood in English, matching the repository's recent commit style, at most 72 characters, no trailing period, no markdown.");
        sb.AppendLine("3. NEVER use typographic dashes; use plain ASCII '-' if needed.");
        sb.AppendLine();
        sb.AppendLine("=== RECENT COMMIT SUBJECTS (STYLE REFERENCE) ===");
        sb.AppendLine(string.IsNullOrWhiteSpace(recentSubjects) ? "(none)" : recentSubjects);
        sb.AppendLine();
        sb.AppendLine("=== GIT STATUS ===");
        sb.AppendLine(gitStatus);
        if (!string.IsNullOrWhiteSpace(diffStat))
        {
            sb.AppendLine();
            sb.AppendLine("=== GIT DIFF --STAT ===");
            sb.AppendLine(Truncate(diffStat, MaxDiffStatChars));
        }
        if (!string.IsNullOrWhiteSpace(diffBody))
        {
            sb.AppendLine();
            sb.AppendLine("=== GIT DIFF ===");
            sb.AppendLine(Truncate(diffBody, MaxCommitDiffChars));
        }

        var prompt = sb.ToString();
        var forcedProvider = Environment.GetEnvironmentVariable("CHAMELAB_LLM_PROVIDER")?.Trim().ToLowerInvariant();
        var attempts = BuildProviderChain(forcedProvider, CommitMessageSchemaJson);
        if (attempts.Count == 0)
            return (null, "none", "No LLM CLI (agy / claude / gemini / codex) or API key found.");

        var errors = new List<string>();
        foreach (var (name, invoke) in attempts)
        {
            try
            {
                Console.WriteLine($"Generating commit message via {name}...");
                var raw = await invoke(prompt, root);
                var message = ParseCommitMessage(raw);
                return (message, name, null);
            }
            catch (Exception ex)
            {
                errors.Add($"{name}: {ex.Message}");
                Console.WriteLine($"  Provider {name} failed ({ex.Message}); trying next option...");
            }
        }

        return (null, "failed", string.Join(" | ", errors));
    }

    private static List<(string Name, Func<string, string, Task<string>> Invoke)> BuildProviderChain(string? forced, string agySchemaJson)
    {
        var list = new List<(string Name, Func<string, string, Task<string>> Invoke)>();
        bool Allow(string id) => string.IsNullOrEmpty(forced) || forced == id;

        var customCmd = Environment.GetEnvironmentVariable("CHAMELAB_LLM_CMD");
        if (!string.IsNullOrWhiteSpace(customCmd) && Allow("cmd"))
            list.Add(("CHAMELAB_LLM_CMD", (prompt, root) => InvokeCustomShellCommandAsync(customCmd, prompt, root)));

        if (Allow("agy") && FindAgyExecutable() is { } agyPath)
            list.Add(("Antigravity CLI (agy)", (prompt, root) => InvokeAgyCliAsync(agyPath, prompt, root, agySchemaJson)));

        var geminiKey = FirstEnv("GEMINI_API_KEY", "GOOGLE_API_KEY");
        if (!string.IsNullOrWhiteSpace(geminiKey) && Allow("gemini-api") || (!string.IsNullOrWhiteSpace(geminiKey) && forced == "gemini"))
            list.Add(("Gemini API", (prompt, _) => InvokeGeminiApiAsync(geminiKey!, prompt)));

        var openaiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (!string.IsNullOrWhiteSpace(openaiKey) && Allow("openai"))
            list.Add(("OpenAI API", (prompt, _) => InvokeOpenAiApiAsync(openaiKey, prompt)));

        var anthropicKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (!string.IsNullOrWhiteSpace(anthropicKey) && Allow("anthropic"))
            list.Add(("Anthropic API", (prompt, _) => InvokeAnthropicApiAsync(anthropicKey, prompt)));

        if (Allow("claude") && FindExecutableOnPath("claude") is { } claudePath)
            list.Add(("claude CLI", (prompt, root) => InvokeCliWithStdinAsync(claudePath, ["-p", "--output-format", "text"], prompt, root)));

        if (Allow("gemini") && FindExecutableOnPath("gemini") is { } geminiCli)
            list.Add(("gemini CLI", (prompt, root) => InvokeCliWithStdinAsync(geminiCli, ["-p", "Follow the instructions from stdin and return ONLY the JSON object."], prompt, root)));

        if (Allow("codex") && FindExecutableOnPath("codex") is { } codexCli)
            list.Add(("codex CLI", (prompt, root) => InvokeCliWithStdinAsync(codexCli, ["exec", "-"], prompt, root)));

        return list;
    }

    private static string BuildPrompt(
        string tag,
        string date,
        string firmwareVersion,
        bool firmwareChanged,
        IReadOnlyList<string> enUnreleased,
        IReadOnlyList<string> ruUnreleased,
        string enExample,
        string ruExample,
        string gitLog,
        string workingTreeDiffStat,
        string? extraInstruction)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are writing the bilingual release changelog for ChameLab (an RFID/NFC emulator and reader app + nRF52840 firmware for ChameleonUltra and ChameleonLite).");
        sb.AppendLine();
        sb.AppendLine($"Target release: {tag} ({date})");
        sb.AppendLine($"Firmware version: v{firmwareVersion} (firmware changed in this release: {(firmwareChanged ? "yes" : "no")})");
        sb.AppendLine();
        sb.AppendLine("STRICT RULES:");
        sb.AppendLine("1. Output ONLY a valid JSON object with exact keys: en_summary, en_details, ru_summary, ru_details (each is an array of plain bullet strings, WITHOUT leading '- ').");
        sb.AppendLine("2. en_summary and ru_summary must have 1 to 3 bullets, covering the most important user-visible changes, in the same order and with the same meaning. Use the format `Area: **Short title** - concise description.` (Russian: `Область: **Короткий заголовок** - краткое описание.`).");
        sb.AppendLine("3. en_details and ru_details must list all notable user-visible changes since the previous release, in matching order. Preserve every valid point from [unreleased] and add any notable user-visible commits that are missing from [unreleased]. Skip purely internal commits (CI retry fixes, changelog commits, formatting/refactor noise without user impact).");
        sb.AppendLine("4. Prefix every bullet with one of: `ChameLab:`, `Firmware:`, `Firmware & ChameLab:`, or `Website:` in English; and `ChameLab:`, `Прошивка:`, `Прошивка и ChameLab:`, or `Сайт:` in Russian.");
        sb.AppendLine("5. NEVER use typographic dashes (em dash, en dash, figure dash, horizontal bar). Always use plain ASCII hyphen-minus `-`.");
        sb.AppendLine("6. Keep summary bullets concise so Telegram/Discord/Google Play release notes stay readable.");
        if (!string.IsNullOrWhiteSpace(extraInstruction))
        {
            sb.AppendLine();
            sb.AppendLine("ADDITIONAL USER INSTRUCTION:");
            sb.AppendLine(extraInstruction);
        }

        sb.AppendLine();
        sb.AppendLine("=== CURRENT [unreleased] IN CHANGELOG.md ===");
        sb.AppendLine(enUnreleased.Count > 0 ? string.Join('\n', enUnreleased.Select(b => "- " + b)) : "(empty)");
        sb.AppendLine();
        sb.AppendLine("=== CURRENT [unreleased] IN CHANGELOG.ru.md ===");
        sb.AppendLine(ruUnreleased.Count > 0 ? string.Join('\n', ruUnreleased.Select(b => "- " + b)) : "(empty)");
        sb.AppendLine();
        sb.AppendLine("=== GIT COMMITS SINCE PREVIOUS RELEASE ===");
        sb.AppendLine(string.IsNullOrWhiteSpace(gitLog) ? "(no commits)" : gitLog);
        if (!string.IsNullOrWhiteSpace(workingTreeDiffStat))
        {
            sb.AppendLine();
            sb.AppendLine("=== UNCOMMITTED CHANGES INCLUDED IN THIS RELEASE ===");
            sb.AppendLine(workingTreeDiffStat);
        }

        if (!string.IsNullOrWhiteSpace(enExample))
        {
            sb.AppendLine();
            sb.AppendLine("=== STYLE EXAMPLE (ENGLISH) ===");
            sb.AppendLine(enExample);
        }
        if (!string.IsNullOrWhiteSpace(ruExample))
        {
            sb.AppendLine();
            sb.AppendLine("=== STYLE EXAMPLE (RUSSIAN) ===");
            sb.AppendLine(ruExample);
        }

        return sb.ToString();
    }

    private static async Task<string> InvokeGeminiApiAsync(string apiKey, string prompt)
    {
        var model = Environment.GetEnvironmentVariable("CHAMELAB_GEMINI_MODEL");
        if (string.IsNullOrWhiteSpace(model)) model = "gemini-2.5-flash";

        var body = new JsonObject
        {
            ["contents"] = new JsonArray(
                new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray(new JsonObject { ["text"] = prompt }),
                }),
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = 0.2,
                ["responseMimeType"] = "application/json",
            },
        };

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-goog-api-key", apiKey);

        using var response = await http.SendAsync(request);
        var payload = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new IOException($"HTTP {(int)response.StatusCode}: {Truncate(payload, 400)}");

        using var doc = JsonDocument.Parse(payload);
        var text = doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString();
        return text ?? throw new InvalidDataException("Empty response text from Gemini API.");
    }

    private static async Task<string> InvokeOpenAiApiAsync(string apiKey, string prompt)
    {
        var baseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://api.openai.com/v1";
        var model = Environment.GetEnvironmentVariable("CHAMELAB_OPENAI_MODEL");
        if (string.IsNullOrWhiteSpace(model)) model = "gpt-4o-mini";

        var body = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = 0.2,
            ["response_format"] = new JsonObject { ["type"] = "json_object" },
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "user", ["content"] = prompt }),
        };

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        var url = baseUrl.TrimEnd('/') + "/chat/completions";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);

        using var response = await http.SendAsync(request);
        var payload = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new IOException($"HTTP {(int)response.StatusCode}: {Truncate(payload, 400)}");

        using var doc = JsonDocument.Parse(payload);
        var text = doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString();
        return text ?? throw new InvalidDataException("Empty response text from OpenAI API.");
    }

    private static async Task<string> InvokeAnthropicApiAsync(string apiKey, string prompt)
    {
        var model = Environment.GetEnvironmentVariable("CHAMELAB_ANTHROPIC_MODEL");
        if (string.IsNullOrWhiteSpace(model)) model = "claude-sonnet-4-20250514";

        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = 4096,
            ["temperature"] = 0.2,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "user", ["content"] = prompt }),
        };

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-api-key", apiKey);
        request.Headers.Add("anthropic-version", "2023-06-01");

        using var response = await http.SendAsync(request);
        var payload = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new IOException($"HTTP {(int)response.StatusCode}: {Truncate(payload, 400)}");

        using var doc = JsonDocument.Parse(payload);
        foreach (var item in doc.RootElement.GetProperty("content").EnumerateArray())
        {
            if (item.TryGetProperty("text", out var textProp) && textProp.GetString() is { Length: > 0 } text)
                return text;
        }
        throw new InvalidDataException("Empty response text from Anthropic API.");
    }

    private static async Task<string> InvokeAgyCliAsync(string agyPath, string prompt, string workingDirectory, string schemaJson)
    {
        var schemaPath = Path.Combine(Path.GetTempPath(), $"chamelab-llm-schema-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(schemaPath, schemaJson, new UTF8Encoding(false));
        try
        {
            var args = new List<string>
            {
                "--input-format", "stream-json",
                "--output-format", "stream-json",
                "--json-schema", schemaPath,
                "--disable-slash-commands",
                "--print-timeout", "3m",
            };

            var model = Environment.GetEnvironmentVariable("CHAMELAB_AGY_MODEL");
            if (!string.IsNullOrWhiteSpace(model))
            {
                args.Add("--model");
                args.Add(model.Trim());
            }

            var effort = Environment.GetEnvironmentVariable("CHAMELAB_AGY_EFFORT");
            if (!string.IsNullOrWhiteSpace(effort))
            {
                args.Add("--effort");
                args.Add(effort.Trim());
            }

            var inputEvent = new JsonObject
            {
                ["event"] = "user",
                ["message"] = new JsonObject { ["content"] = prompt },
            };

            var stdout = await InvokeCliWithStdinAsync(agyPath, args, inputEvent.ToJsonString() + "\n", workingDirectory);
            return ParseAgyStreamOutput(stdout);
        }
        finally
        {
            try { File.Delete(schemaPath); } catch { }
        }
    }

    internal static string ParseAgyStreamOutput(string ndjson)
    {
        JsonElement? lastResult = null;
        foreach (var rawLine in ndjson.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!rawLine.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(rawLine);
                if (doc.RootElement.TryGetProperty("event", out var ev) &&
                    ev.ValueKind == JsonValueKind.String &&
                    string.Equals(ev.GetString(), "result", StringComparison.Ordinal) &&
                    doc.RootElement.TryGetProperty("result", out var res) &&
                    res.ValueKind == JsonValueKind.Object)
                {
                    lastResult = res.Clone();
                }
            }
            catch
            {
                // Ignore non-JSON diagnostic lines if any.
            }
        }

        if (lastResult is null)
            throw new InvalidDataException("Antigravity CLI (agy) did not emit a terminal result event.");

        var result = lastResult.Value;
        var status = result.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String
            ? statusProp.GetString() ?? ""
            : "";
        if (!string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
        {
            var err = result.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                ? errProp.GetString() ?? ""
                : $"status={status}";
            if (err.Contains("auth", StringComparison.OrdinalIgnoreCase) || err.Contains("login", StringComparison.OrdinalIgnoreCase))
                err += " Run 'agy login' first.";
            throw new IOException("Antigravity CLI failed: " + err);
        }

        if (result.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object)
            return structured.GetRawText();

        if (result.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.String)
            return response.GetString() ?? "";

        throw new InvalidDataException("Antigravity CLI result contained neither structured_output nor response.");
    }

    internal static string? FindAgyExecutable()
    {
        if (FindExecutableOnPath("agy") is { } onPath) return onPath;

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
            {
                var candidate = Path.Combine(localAppData, "agy", "bin", "agy.exe");
                if (File.Exists(candidate)) return candidate;
            }
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile))
            {
                var candidate = Path.Combine(userProfile, ".local", "bin", "agy.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                var candidate = Path.Combine(home, ".local", "bin", "agy");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static Task<string> InvokeCustomShellCommandAsync(string command, string prompt, string workingDirectory)
    {
        if (OperatingSystem.IsWindows())
            return InvokeCliWithStdinAsync("cmd.exe", ["/c", command], prompt, workingDirectory);
        return InvokeCliWithStdinAsync("/bin/sh", ["-c", command], prompt, workingDirectory);
    }

    private static async Task<string> InvokeCliWithStdinAsync(
        string executable,
        IEnumerable<string> args,
        string stdinContent,
        string workingDirectory)
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8NoBom,
            StandardOutputEncoding = utf8NoBom,
            StandardErrorEncoding = utf8NoBom,
            WorkingDirectory = workingDirectory,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new IOException("Could not start " + executable);
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.StandardInput.WriteAsync(stdinContent);
            await process.StandardInput.FlushAsync();
        }
        catch (IOException)
        {
            // Process may have exited early; surface its exit code and stderr below.
        }
        finally
        {
            try { process.StandardInput.Close(); } catch { }
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{Path.GetFileName(executable)} timed out.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
            throw new IOException($"{Path.GetFileName(executable)} exited with {process.ExitCode}: {Truncate(stderr.Length > 0 ? stderr : stdout, 400)}");
        return stdout;
    }

    internal static string? FindExecutableOnPath(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar)) return null;
        var extensions = OperatingSystem.IsWindows()
            ? new[] { ".exe", ".cmd", ".bat", "" }
            : new[] { "" };
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in extensions)
            {
                var candidate = Path.Combine(dir, name + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static string ExtractJsonObject(string raw)
    {
        var text = raw.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0) text = text[(firstNewline + 1)..];
            var closingFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (closingFence >= 0) text = text[..closingFence];
            text = text.Trim();
        }

        var open = text.IndexOf('{');
        var close = text.LastIndexOf('}');
        if (open < 0 || close <= open)
            throw new InvalidDataException("Could not locate JSON object in LLM response.");
        return text[open..(close + 1)];
    }

    private static List<string> ReadStringArray(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        var items = new List<string>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String) continue;
            var value = SanitizeDashes(CleanBullet(el.GetString() ?? ""));
            if (value.Length > 0) items.Add(value);
        }
        return items;
    }

    private static string CleanBullet(string text)
    {
        var cleaned = BulletPrefixPattern().Replace(text.Trim(), "").Trim();
        return Regex.Replace(cleaned, @"\s+", " ");
    }

    private static string? FirstEnv(params string[] names)
    {
        foreach (var name in names)
        {
            var val = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
        }
        return null;
    }

    private static string Truncate(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        return text[..maxChars] + "\n... [truncated]";
    }
}
