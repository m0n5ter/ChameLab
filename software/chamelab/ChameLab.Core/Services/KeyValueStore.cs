using System;
using System.IO;

namespace ChameLab.Services;

/// <summary>
/// Small persistent string store for app data (saved cards, preferences).
/// Platform heads can swap the implementation, e.g. the browser head uses
/// <c>localStorage</c> because WebAssembly has no persistent file system.
/// </summary>
public interface IKeyValueStore
{
    string? Read(string key);
    void Write(string key, string value);
}

/// <summary>A store that can add to the end of an entry without rewriting it (an append-only log).</summary>
public interface IAppendableStore : IKeyValueStore
{
    void Append(string key, string text);
}

public static class KeyValueStoreExtensions
{
    /// <summary>Adds to the end of an entry: in place where the store can, else by rewriting it.</summary>
    public static void Append(this IKeyValueStore store, string key, string text)
    {
        if (store is IAppendableStore appendable) appendable.Append(key, text);
        else store.Write(key, (store.Read(key) ?? string.Empty) + text);
    }
}

/// <summary>Stores each key as a file under the per-user application data folder.</summary>
public sealed class FileKeyValueStore(string? root = null) : IAppendableStore
{
    private readonly string _root = root ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ChameLab");

    private string PathFor(string key) => Path.Combine(_root, key + ".json");

    public string RootDirectory => _root;

    public string? Read(string key)
    {
        var path = PathFor(key);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public void Write(string key, string value)
    {
        // Write-then-rename so a crash mid-save never truncates the library.
        var path = PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, value);
        File.Move(tmp, path, overwrite: true);
    }

    public void Append(string key, string text)
    {
        var path = PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, text);
    }
}

/// <summary>Fallback that keeps data for the session only.</summary>
public sealed class MemoryKeyValueStore : IKeyValueStore
{
    private readonly System.Collections.Generic.Dictionary<string, string> _data = new();
    public string? Read(string key) => _data.TryGetValue(key, out var v) ? v : null;
    public void Write(string key, string value) => _data[key] = value;
}
