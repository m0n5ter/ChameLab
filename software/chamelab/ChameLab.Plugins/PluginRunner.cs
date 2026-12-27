using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.Security.Cryptography;
using ChameLab.Models;
using ChameLab.Protocol;
using Lua;
using Lua.Standard;

namespace ChameLab.Plugins;

/// <summary>Explicit bindings only: no CLR object registration, reflection, host paths, or dynamic assembly loading.</summary>
internal sealed class PluginRunner(PluginPackage package, PluginHost host, Dictionary<string, string> data,
    PluginRunLimits limits, CancellationTokenSource lifetime)
{
    private int _outputCharacters;
    private int _hostCalls;
    private long _instructions;
    private int _modulesLoaded;
    private readonly long _started = Stopwatch.GetTimestamp();
    public ChameleonConnection? Connection { private get; set; }

    public async Task<string> RunAsync(string action, Dictionary<string, JsonElement> inputs, CancellationToken ct)
    {
        await using var mifare = new PluginMifareApi(host, Device, Demand, WriteLine);
        var ui = new PluginUiApi(package.Manifest.Name, host, mifare, Device, Demand, CheckCall, lifetime);
        mifare.UploadProgress = ui.ReportUpload;
        mifare.RecoveryProgress = ui.ReportRecovery;
        try { return await ExecuteAsync(action, inputs, mifare, ui, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ui.UserCancelled) { throw new PluginDialogCancelledException(); }
    }

    public async Task<CardParseResult?> RunCardParserAsync(CardSave card, string language, int timeoutMs, CancellationToken ct)
    {
        var canParseBudget = Math.Min(timeoutMs, 500);
        using var state = LuaState.Create();
        OpenCoreLibraries(state);

        long instructionLimit = 500_000;
        using var phaseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        phaseCts.CancelAfter(canParseBudget);
        state.SetHook(new LuaFunction(async (context, token) =>
        {
            _instructions += 1000;
            if (_instructions > instructionLimit || context.State.GetCallStackFrames().Length > 128)
                phaseCts.Cancel();
            token.ThrowIfCancellationRequested();
            if (_instructions % 20_000 == 0) await Task.Delay(1, token).ConfigureAwait(false);
            return context.Return();
        }), "", 1000);

        var api = new LuaTable { ["api_version"] = 1 };
        state.Environment["chamelab"] = api;
        var log = new LuaFunction((context, _) =>
        {
            CheckCall();
            var line = string.Join('\t', context.Arguments.ToArray().Select(v => v.ToString()));
            WriteLine(line);
            return new(context.Return());
        });
        api["log"] = log;
        state.Environment["print"] = log;
        api["bytes"] = CreateBytes();
        InstallRequire(state);

        var exported = await state.DoStringAsync(package.ReadSource(package.Manifest.EntryPoint),
            package.Manifest.EntryPoint, phaseCts.Token).ConfigureAwait(false);
        if (exported.Length != 1 || !exported[0].TryRead<LuaTable>(out var module)
            || !module["can_parse"].TryRead<LuaFunction>(out var canParseFn)
            || !module["parse"].TryRead<LuaFunction>(out var parseFn))
            throw new FormatException("Card parser entry point must return a table containing can_parse and parse functions.");

        var cardTable = PluginCardDump.ToTable(card);
        cardTable["language"] = language;

        var checkResult = await state.CallAsync(canParseFn, [cardTable], phaseCts.Token).ConfigureAwait(false);
        phaseCts.Token.ThrowIfCancellationRequested();
        var matched = checkResult.Length > 0 && checkResult[0].Type == LuaValueType.Boolean && checkResult[0].Read<bool>();
        if (!matched) return null;

        // Second phase: full parse in the same LuaState with the parser's declared timeout budget.
        instructionLimit = limits.Instructions;
        _instructions = 0;
        phaseCts.CancelAfter(timeoutMs);
        var parseResult = await state.CallAsync(parseFn, [cardTable], phaseCts.Token).ConfigureAwait(false);
        phaseCts.Token.ThrowIfCancellationRequested();
        if (parseResult.Length == 0 || parseResult[0].Type == LuaValueType.Nil) return null;
        if (parseResult.Length > 1 || !parseResult[0].TryRead<LuaTable>(out var resultTable))
            throw new FormatException("Card parser parse() must return a table or nil.");
        // Reuse ResultJson bounds check (64 KiB, 4096 nodes, 16 depth, no cycles) before extracting fields.
        _ = ResultJson(parseResult[0]);
        return CardParseResult.FromLua(resultTable);
    }

    private static void OpenCoreLibraries(LuaState state)
    {
        // Open only selected libraries. Basic functions are copied from an explicit allowlist rather than
        // opening and then hiding dangerous globals (which could remain reachable through another table).
        string[] basic = ["assert", "error", "ipairs", "next", "pairs", "pcall", "rawequal", "rawget", "rawlen",
            "rawset", "select", "setmetatable", "getmetatable", "tonumber", "tostring", "type", "xpcall"];
        foreach (var function in BasicLibrary.Instance.Functions)
            if (basic.Contains(function.Name, StringComparer.Ordinal)) state.Environment[function.Name] = function;
        state.Environment["_G"] = state.Environment;
        state.Environment["_VERSION"] = "Lua 5.2 (ChameLab API 1)";
        state.OpenMathLibrary();
        state.OpenStringLibrary();
        state.OpenTableLibrary();
        state.OpenBitwiseLibrary();
        state.OpenCoroutineLibrary();
    }

    private async Task<string> ExecuteAsync(string action, Dictionary<string, JsonElement> inputs,
        PluginMifareApi mifare, PluginUiApi ui, CancellationToken ct)
    {
        using var state = LuaState.Create();
        OpenCoreLibraries(state);
        state.SetHook(new LuaFunction(async (context, token) =>
        {
            _instructions += 1000;
            if (_instructions > limits.Instructions || context.State.GetCallStackFrames().Length > 128) lifetime.Cancel();
            ct.ThrowIfCancellationRequested();
            // Yield to the browser's event loop so Cancel remains usable without WASM threads.
            if (_instructions % 20_000 == 0) await Task.Delay(1, token).ConfigureAwait(false);
            return context.Return();
        }), "", 1000);

        var api = new LuaTable { ["api_version"] = 1 };
        state.Environment["chamelab"] = api;
        var log = new LuaFunction((context, _) =>
        {
            CheckCall();
            var line = string.Join('\t', context.Arguments.ToArray().Select(v => v.ToString()));
            WriteLine(line);
            return new(context.Return());
        });
        api["log"] = log;
        state.Environment["print"] = log;
        api["sleep"] = new LuaFunction(async (context, token) =>
        {
            CheckCall();
            var milliseconds = context.GetArgument<double>(0);
            if (!double.IsFinite(milliseconds) || milliseconds is < 0 or > 30_000) throw new ArgumentException("sleep expects 0-30000 milliseconds.");
            await Task.Delay(TimeSpan.FromMilliseconds(milliseconds), token).ConfigureAwait(false);
            return context.Return();
        });
        api["storage"] = CreateStorage();
        api["bytes"] = CreateBytes();
        var device = CreateDevice();
        var slots = new PluginSlotApi(host, Device, Demand, ui.ReportUpload, WriteLine);
        slots.AddTo(device);
        api["device"] = device;
        api["library"] = CreateLibrary();
        api["mifare"] = mifare.CreateTable();
        api["ultralight"] = new LuaTable { ["read"] = new LuaFunction(ReadUltralightAsync) };
        api["ui"] = ui.CreateTable();
        var shared = new PluginDataApi(host, Demand, CheckCall);
        api["known_keys"] = shared.KnownKeys();
        api["settings"] = shared.Settings();
        api["dictionaries"] = shared.Dictionaries();
        api["recovery"] = shared.Recovery();
        api["elapsed_ms"] = new LuaFunction((context, _) =>
        {
            CheckCall();
            return new(context.Return(Stopwatch.GetElapsedTime(_started).TotalMilliseconds));
        });
        InstallRequire(state);
        if (package.Manifest.Compatibility == "cugui")
            await CuguiCompatibility.InstallAsync(state, package, CheckCall, ct).ConfigureAwait(false);

        var exported = await state.DoStringAsync(package.ReadSource(package.Manifest.EntryPoint),
            package.Manifest.EntryPoint, ct).ConfigureAwait(false);
        if (exported.Length != 1 || !exported[0].TryRead<LuaTable>(out var actions)
            || !actions[action].TryRead<LuaFunction>(out var functionToRun))
            throw new FormatException("Plugin entry point must return a table containing its declared action functions.");
        var arguments = new LuaTable();
        var inputDefinitions = package.Manifest.Actions.Single(a => a.Id == action).Inputs;
        foreach (var (key, value) in inputs)
        {
            if (inputDefinitions.Single(i => i.Name == key).Type == "bytes")
            {
                var bytes = PluginInput.ReadBytes(value);
                var table = new LuaTable();
                for (var i = 0; i < bytes.Length; i++) table[i + 1] = bytes[i];
                arguments[key] = table;
                continue;
            }
            arguments[key] = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Number => value.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => LuaValue.Nil,
            };
        }
        var result = await state.CallAsync(functionToRun, [arguments], ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (result.Length > 1) throw new FormatException("Plugin actions return one JSON-compatible value.");
        return ResultJson(result.Length == 0 ? LuaValue.Nil : result[0]);
    }

    private void InstallRequire(LuaState state)
    {
        var loaded = new Dictionary<string, LuaValue>(StringComparer.Ordinal);
        var loading = new HashSet<string>(StringComparer.Ordinal);
        state.Environment["require"] = new LuaFunction(async (context, ct) =>
        {
            CheckCall();
            var name = context.GetArgument<string>(0);
            if (!PluginManifest.IsIdentifier(name) || name.Split('.').Any(s => s.Length == 0))
                throw new ArgumentException("require expects a package-local module name such as helpers.hex.");
            if (loaded.TryGetValue(name, out var cached)) return context.Return(cached);
            if (!loading.Add(name)) throw new FormatException("Circular plugin module dependency: " + name);
            try
            {
                if (++_modulesLoaded > 128) throw new FormatException("Plugin module limit exceeded.");
                var path = "modules/" + name.Replace('.', '/') + ".lua";
                var results = await context.State.DoStringAsync(package.ReadSource(path), path, ct).ConfigureAwait(false);
                var result = results.Length == 0 || results[0].Type == LuaValueType.Nil ? (LuaValue)true : results[0];
                loaded.Add(name, result);
                return context.Return(result);
            }
            finally { loading.Remove(name); }
        });
    }

    private LuaTable CreateStorage() => new()
    {
        ["get"] = new LuaFunction((context, _) =>
        {
            Demand(PluginPermissions.Storage);
            var key = StorageKey(context.GetArgument<string>(0));
            return new(context.Return(data.TryGetValue(key, out var value) ? (LuaValue)value : LuaValue.Nil));
        }),
        ["set"] = new LuaFunction((context, _) =>
        {
            Demand(PluginPermissions.Storage);
            var key = StorageKey(context.GetArgument<string>(0));
            if (context.GetArgument(1).Type == LuaValueType.Nil) data.Remove(key);
            else
            {
                var value = context.GetArgument<string>(1);
                var size = data.Where(p => p.Key != key).Sum(p => Encoding.UTF8.GetByteCount(p.Key) + Encoding.UTF8.GetByteCount(p.Value));
                if (size + Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value) > 65536
                    || !data.ContainsKey(key) && data.Count >= 64)
                    throw new InvalidOperationException("Plugin storage is limited to 64 keys and 64 KiB.");
                data[key] = value;
            }
            return new(context.Return());
        }),
    };

    private static string StorageKey(string key) => key.Length is > 0 and <= 80
        ? key : throw new ArgumentException("Plugin storage keys must contain 1-80 characters.");

    private LuaTable CreateBytes() => new()
    {
        ["random"] = new LuaFunction((context, _) =>
        {
            CheckCall();
            var count = context.GetArgument<double>(0);
            if (!double.IsFinite(count) || count < 1 || count > 4096 || count != Math.Truncate(count))
                throw new ArgumentException("Random byte count must be an integer from 1 to 4096.");
            var bytes = RandomNumberGenerator.GetBytes((int)count);
            var table = new LuaTable();
            for (var i = 0; i < bytes.Length; i++) table[i + 1] = bytes[i];
            return new(context.Return(table));
        }),
        ["from_hex"] = new LuaFunction((context, _) =>
        {
            CheckCall();
            var hex = context.GetArgument<string>(0);
            if (hex.Length > 8192) throw new ArgumentException("Byte buffers are limited to 4096 bytes.");
            var bytes = Convert.FromHexString(hex);
            var table = new LuaTable();
            for (var i = 0; i < bytes.Length; i++) table[i + 1] = bytes[i];
            return new(context.Return(table));
        }),
        ["to_hex"] = new LuaFunction((context, _) =>
        {
            CheckCall();
            var table = context.GetArgument<LuaTable>(0);
            var entries = table.Take(4097).ToArray();
            if (entries.Length > 4096 || entries.Any(p => !p.Key.TryRead<double>(out var key)
                || key < 1 || key > entries.Length || key != Math.Truncate(key)))
                throw new ArgumentException("Expected a contiguous array of at most 4096 bytes.");
            var bytes = new byte[entries.Length];
            for (var i = 0; i < bytes.Length; i++)
            {
                if (!table[i + 1].TryRead<double>(out var value) || value < 0 || value > 255 || value != Math.Truncate(value))
                    throw new ArgumentException("Byte values must be integers from 0 to 255.");
                bytes[i] = (byte)value;
            }
            return new(context.Return(Convert.ToHexString(bytes)));
        }),
    };

    private LuaTable CreateDevice() => new()
    {
        ["info"] = new LuaFunction(async (context, ct) =>
        {
            var client = Device(PluginPermissions.DeviceRead);
            var info = await client.GetDeviceInfoAsync(ct).ConfigureAwait(false);
            return context.Return(new LuaTable
            {
                ["model"] = info.Model.ToString(), ["firmware"] = info.FirmwareVersion.ToString(),
                ["git"] = info.GitVersion, ["mode"] = info.Mode.ToString(),
            });
        }),
        ["capabilities"] = new LuaFunction(async (context, ct) =>
        {
            var capabilities = await Device(PluginPermissions.DeviceRead).GetCapabilitiesAsync(ct).ConfigureAwait(false);
            var table = new LuaTable();
            var i = 1;
            foreach (var capability in capabilities.Order()) table[i++] = capability;
            return context.Return(table);
        }),
        ["active_slot"] = new LuaFunction(async (context, ct) =>
            context.Return(await Device(PluginPermissions.DeviceRead).GetActiveSlotAsync(ct).ConfigureAwait(false))),
        ["read_emrtd"] = new LuaFunction(ReadEmrtdAsync),
        ["scan_hf"] = new LuaFunction(ScanHfAsync),
        ["wait_for_tap"] = new LuaFunction(WaitForTapAsync),
        ["set_active_slot"] = new LuaFunction(async (context, ct) =>
        {
            var client = Device(PluginPermissions.DeviceWrite);
            var slot = context.GetArgument<double>(0);
            if (slot < 1 || slot > 8 || slot != Math.Truncate(slot)) throw new ArgumentException("Slot must be an integer from 1 to 8.");
            await client.SetActiveSlotAsync((int)slot, ct).ConfigureAwait(false);
            return context.Return();
        }),
    };

    private async ValueTask<int> ReadEmrtdAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        Demand(PluginPermissions.EmrtdRead);
        var client = Device(PluginPermissions.DeviceRead);
        Demand(PluginPermissions.DeviceWrite);
        var args = context.GetArgument<LuaTable>(0);
        if ((args["can"].Type != LuaValueType.Nil || args["mrz"].Type != LuaValueType.Nil) && args.Count() != 1)
            throw new ArgumentException("Provide one access method for the document.");
        var access = args["can"].TryRead<string>(out var can) ? EmrtdAccess.FromCan(can)
            : args["mrz"].TryRead<string>(out var line) ? EmrtdAccess.FromLine(line)
            : EmrtdAccess.FromMrz(args["number"].Read<string>(), args["birth"].Read<string>(), args["expiry"].Read<string>());
        var document = await client.RunIso14443SessionAsync(
            session => new EmrtdReader(session, ct).ReadAsync(access), ct: ct).ConfigureAwait(false);
        var result = new LuaTable
        {
            ["authentication"] = document.Authentication,
            ["hashes"] = document.Hashes,
            ["number"] = document.Number,
            ["surname"] = document.Surname,
            ["given_names"] = document.GivenNames,
            ["issuer"] = document.Issuer,
            ["nationality"] = document.Nationality,
            ["birth"] = document.Birth,
            ["expiry"] = document.Expiry,
            ["sex"] = document.Sex,
        };
        if (document.Portrait is { } photo) result["portrait"] = Convert.ToBase64String(photo);
        return context.Return(result);
    }

    private async ValueTask<int> WaitForTapAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        var client = Device(PluginPermissions.DeviceRead);
        var seconds = context.GetArgument<double>(0);
        if (seconds is not (>= 1 and <= 60) || seconds != Math.Truncate(seconds))
            throw new ArgumentException("Tap timeout must be an integer from 1 to 60 seconds.");

        var capabilities = await client.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        if (!capabilities.Contains((ushort)Command.DeviceState))
            throw new NotSupportedException("Waiting for an RF tap requires firmware with DeviceState support.");
        if (await client.GetDeviceModeAsync(ct).ConfigureAwait(false) != DeviceMode.Tag)
            throw new InvalidOperationException("Switch the Chameleon to emulator mode before waiting for an RF tap.");

        await using var fields = new PluginFieldMonitor(client, host.PreserveDeviceStateSubscription);
        await fields.StartAsync(ct).ConfigureAwait(false);
        var timer = Stopwatch.StartNew();
        var timeout = TimeSpan.FromSeconds(seconds);
        while (timer.Elapsed < timeout)
        {
            if (fields.TapCompleted) return context.Return(true);
            await Task.Delay(150, ct).ConfigureAwait(false);
            await fields.PollAsync(ct).ConfigureAwait(false);
        }
        return context.Return(false);
    }

    private async ValueTask<int> ScanHfAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        var client = Device(PluginPermissions.DeviceRead);
        var mode = await client.GetDeviceModeAsync(ct).ConfigureAwait(false);
        var switchMode = mode != DeviceMode.Reader;
        if (switchMode) Demand(PluginPermissions.DeviceWrite);
        var completed = false;
        try
        {
            if (switchMode) await client.SetDeviceModeAsync(DeviceMode.Reader, ct).ConfigureAwait(false);
            var result = new LuaTable();
            IReadOnlyList<Hf14aTag> tags;
            try { tags = await client.Hf14aScanAsync(ct).ConfigureAwait(false); }
            catch (ChameleonException ex) when (ex.Status == Status.HfTagNo) { tags = []; }
            for (var i = 0; i < tags.Count; i++)
            {
                var tag = tags[i];
                result[i + 1] = new LuaTable
                {
                    ["uid"] = tag.UidHex, ["atqa"] = tag.AtqaHex, ["sak"] = tag.SakHex,
                    ["ats"] = Convert.ToHexString(tag.Ats),
                };
            }
            completed = true;
            return context.Return(result);
        }
        finally
        {
            if (switchMode)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await client.SetDeviceModeAsync(mode, cleanup.Token).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    if (completed) throw new IOException("Could not restore the previous device mode: " + ex.Message, ex);
                    WriteLine("Could not restore the previous device mode: " + ex.Message);
                }
            }
        }
    }

    private LuaTable CreateLibrary() => new()
    {
        ["cards"] = new LuaFunction(async (context, ct) =>
        {
            Demand(PluginPermissions.LibraryRead);
            var list = host.ListCards ?? throw new NotSupportedException("Library access is unavailable in this host.");
            var cards = await list(ct).ConfigureAwait(false);
            if (cards.Count > 4096) throw new InvalidOperationException("Plugin card listing is limited to 4096 cards.");
            var table = new LuaTable();
            for (var i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                table[i + 1] = new LuaTable
                {
                    ["id"] = card.Id, ["name"] = card.Name, ["folder"] = card.Folder,
                    ["uid"] = Convert.ToHexString(card.Uid), ["tag"] = card.Tag.ToString(), ["has_data"] = card.HasData,
                };
            }
            return context.Return(table);
        }),
        ["get_dump"] = new LuaFunction(GetLibraryDumpAsync),
        ["save_card"] = new LuaFunction(async (context, ct) =>
        {
            Demand(PluginPermissions.LibraryWrite);
            var save = host.SaveCard ?? throw new NotSupportedException("Card storage is unavailable in this host.");
            var card = PluginCardInput.Read(context.GetArgument<LuaTable>(0), forLibrary: true);
            await save(card, ct).ConfigureAwait(false);
            return context.Return((LuaValue)card.Id);
        }),
    };

    private async ValueTask<int> GetLibraryDumpAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        Demand(PluginPermissions.LibraryRead);
        var get = host.GetCard ?? throw new NotSupportedException("Library access is unavailable in this host.");
        var card = await get(context.GetArgument<string>(0), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return context.Return(card is null ? LuaValue.Nil : PluginCardDump.ToTable(card));
    }

    private async ValueTask<int> ReadUltralightAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        var client = Device(PluginPermissions.DeviceRead);
        byte[]? key = null;
        if (context.HasArgument(0) && context.GetArgument(0).Type != LuaValueType.Nil)
        {
            var hex = context.GetArgument<string>(0);
            if (hex.Length is not (8 or 32))
                throw new ArgumentException("Expected a 4-byte password or 16-byte Ultralight C key in hex.");
            key = Convert.FromHexString(hex);
        }

        var mode = await client.GetDeviceModeAsync(ct).ConfigureAwait(false);
        var switchMode = mode != DeviceMode.Reader;
        if (switchMode) Demand(PluginPermissions.DeviceWrite);
        UltralightDumpResult? dump = null;
        try
        {
            if (switchMode) await client.SetDeviceModeAsync(DeviceMode.Reader, ct).ConfigureAwait(false);
            dump = await client.DumpUltralightAsync(key, ct: ct, readerModeReady: true).ConfigureAwait(false);
        }
        finally
        {
            if (switchMode)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await client.SetDeviceModeAsync(mode, cleanup.Token).ConfigureAwait(false); }
                catch (Exception ex) when (dump is null) { WriteLine("Could not restore the previous device mode: " + ex.Message); }
            }
        }

        var pageCount = dump.CardLost ? Math.Max(dump.PageCount, dump.Card.Tag.UltralightPages()) : dump.PageCount;
        var result = PluginCardDump.ToTable(dump.Card, pageCount, allowComplete: !dump.CardLost);
        result["card_lost"] = dump.CardLost;
        result["key_not_needed"] = dump.KeyNotNeeded;
        if (dump.KeyAccepted is { } accepted) result["key_accepted"] = accepted;
        if (dump.LockedFrom is { } lockedFrom) result["locked_from"] = lockedFrom;
        if (dump.Pack is { } pack) result["pack"] = Convert.ToHexString(pack);
        return context.Return(result);
    }

    private ChameleonClient Device(string permission)
    {
        Demand(permission);
        if (Connection is not { IsClosed: false } connection || !ReferenceEquals(connection, host.Connection()))
            throw new InvalidOperationException("The plugin's device connection is no longer available.");
        return new(connection);
    }

    private void Demand(string permission)
    {
        CheckCall();
        if (!package.Manifest.Permissions.Contains(permission, StringComparer.Ordinal))
            throw new UnauthorizedAccessException("Plugin permission required: " + permission);
    }

    private void CheckCall()
    {
        lifetime.Token.ThrowIfCancellationRequested();
        if (++_hostCalls > 4096) { lifetime.Cancel(); lifetime.Token.ThrowIfCancellationRequested(); }
    }

    private void WriteLine(string line)
    {
        if (line.Length + Environment.NewLine.Length > limits.OutputCharacters - _outputCharacters)
        {
            lifetime.Cancel();
            lifetime.Token.ThrowIfCancellationRequested();
        }
        _outputCharacters += line.Length + Environment.NewLine.Length;
        host.Output.WriteLine(line);
    }

    private static string ResultJson(LuaValue value)
    {
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream);
        var seen = new HashSet<LuaTable>(ReferenceEqualityComparer.Instance);
        var nodes = 0;
        Write(value, 0);
        writer.Flush();
        return Encoding.UTF8.GetString(stream.ToArray());

        void Write(LuaValue item, int depth)
        {
            if (++nodes > 4096 || depth > 16 || writer.BytesCommitted + writer.BytesPending > 65536)
                throw new FormatException("Plugin result exceeds its size or nesting limit.");
            switch (item.Type)
            {
                case LuaValueType.Nil: writer.WriteNullValue(); break;
                case LuaValueType.Boolean: writer.WriteBooleanValue(item.Read<bool>()); break;
                case LuaValueType.Number:
                    var number = item.Read<double>();
                    if (!double.IsFinite(number)) throw new FormatException("Plugin results require finite numbers.");
                    writer.WriteNumberValue(number);
                    break;
                case LuaValueType.String:
                    var text = item.Read<string>();
                    if (text.Length > 8192) throw new FormatException("Plugin result strings are limited to 8192 characters.");
                    writer.WriteStringValue(text);
                    break;
                case LuaValueType.Table:
                    var table = item.Read<LuaTable>();
                    if (!seen.Add(table)) throw new FormatException("Plugin results cannot contain cyclic tables.");
                    var entries = table.Take(4097).ToArray();
                    if (entries.Length > 4096) throw new FormatException("Plugin result contains too many entries.");
                    if (entries.Length > 0 && entries.All(p => p.Key.TryRead<double>(out var key)
                        && key >= 1 && key <= entries.Length && key == Math.Truncate(key)))
                    {
                        writer.WriteStartArray();
                        for (var i = 1; i <= entries.Length; i++) Write(table[i], depth + 1);
                        writer.WriteEndArray();
                    }
                    else
                    {
                        writer.WriteStartObject();
                        foreach (var (key, child) in entries)
                        {
                            if (key.Type != LuaValueType.String || key.Read<string>().Length > 256)
                                throw new FormatException("Plugin result objects require string keys of at most 256 characters.");
                            writer.WritePropertyName(key.Read<string>());
                            Write(child, depth + 1);
                        }
                        writer.WriteEndObject();
                    }
                    seen.Remove(table);
                    break;
                default: throw new FormatException("Plugin results must contain JSON-compatible values.");
            }
            if (writer.BytesCommitted + writer.BytesPending > 65536) throw new FormatException("Plugin result exceeds 64 KiB.");
        }
    }
}
