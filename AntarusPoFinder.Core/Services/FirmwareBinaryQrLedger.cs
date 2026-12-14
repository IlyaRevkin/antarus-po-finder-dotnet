using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AntarusPoFinder.Core.Services;

/// <summary>Локальный журнал ETag файлов, опубликованных тестовым профилем. Повреждение журнала
/// не даёт разрешения перезаписывать или снимать существующие объекты.</summary>
public sealed class FirmwareBinaryQrLedger
{
    private readonly string _path;
    private readonly Dictionary<string, string> _entries;
    public FirmwareBinaryQrLedger(string path)
    {
        _path = path;
        try { _entries = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new() : new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { _entries = new(); }
    }
    public bool Owns(string key, string revision) => !string.IsNullOrEmpty(revision) &&
        _entries.TryGetValue(key, out var known) && string.Equals(known, revision, StringComparison.Ordinal);
    public void Remember(string key, string revision)
    {
        if (string.IsNullOrEmpty(revision)) return;
        _entries[key] = revision;
        Save();
    }
    public void Forget(string key) { if (_entries.Remove(key)) Save(); }
    private void Save()
    {
        var folder = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, JsonSerializer.Serialize(_entries)); File.Move(temp, _path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
