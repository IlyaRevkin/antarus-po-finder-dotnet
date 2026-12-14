using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AntarusPoFinder.Core.Data;

namespace AntarusPoFinder.Core.Services;

/// <summary>Добавочный обмен историей ссылок. Каждое событие — отдельный файл; обновление общего
/// конфигурационного снимка и старый клиент не могут стереть другие события. Локальные пути и
/// сведения об авторизации не уходят в общий каталог. Неполные файлы игнорируются и не мешают повторам.</summary>
public static class InstructionHistoryExchange
{
    public sealed record Event(string VersionSyncId, string Url, string ObservedAt, string Evidence, string CabinetId = "");
    public sealed record Result(IReadOnlyList<Event> Events, int Written, int Invalid, int WriteErrors);
    private static string Key(Event e) => e.VersionSyncId + "\n" + e.Url + "\n" + e.Evidence + "\n" + (e.CabinetId ?? "");
    private static bool Valid(Event? e) => e is not null && !string.IsNullOrWhiteSpace(e.VersionSyncId) && !string.IsNullOrWhiteSpace(e.Url) &&
        e.VersionSyncId.Length <= 256 && !e.VersionSyncId.Any(char.IsControl) && e.Url.Length <= 8192 && !e.Url.Any(char.IsControl) && Uri.TryCreate(e.Url, UriKind.Absolute, out var u) &&
        u.Scheme == Uri.UriSchemeHttps && DateTimeOffset.TryParse(e.ObservedAt, out _) &&
        (e.Evidence is "published" or "qr_candidate" || e.Evidence == "binding" && !string.IsNullOrWhiteSpace(e.CabinetId) && e.CabinetId.Length <= 256 && !e.CabinetId.Any(char.IsControl));

    /// <summary>Вызывается в фоновом потоке. Записывает только новые файлы, ничего не удаляет и не
    /// перезаписывает. Повторный запуск безопасен при обрыве, одновременных и старых клиентах.</summary>
    public static Result Sync(string root, IReadOnlyList<Database.InstructionSnapshot> local, IReadOnlyList<Database.InstructionBinding>? bindings = null)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) throw new DirectoryNotFoundException("Общий диск недоступен.");
        var config = Path.Combine(root, "Конфиг");
        var folder = Path.Combine(config, "История-инструкций");
        if (Directory.Exists(config) && (File.GetAttributes(config) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Каталог конфига является ссылкой.");
        if (!Directory.Exists(folder) && local.Count == 0 && (bindings?.Count ?? 0) == 0) return new(Array.Empty<Event>(), 0, 0, 0);
        Directory.CreateDirectory(folder);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) throw new IOException("Каталог истории является ссылкой.");
        var received = new List<Event>(); var known = new HashSet<string>(StringComparer.Ordinal); var invalid = 0;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var info = new FileInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is < 2 or > 65536) { invalid++; continue; }
                var item = JsonSerializer.Deserialize<Event>(File.ReadAllBytes(path));
                if (!Valid(item)) { invalid++; continue; }
                received.Add(item!); known.Add(Key(item!));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { invalid++; }
        }
        var written = 0; var writeErrors = 0;
        var outgoing = local.Select(row => new Event(row.VersionSyncId, row.Url, row.PublishedAt, row.Evidence))
            .Concat((bindings ?? Array.Empty<Database.InstructionBinding>()).Select(row => new Event(row.VersionSyncId, row.Url, row.RecordedAt, "binding", row.CabinetId)));
        foreach (var item in outgoing)
        {
            if (!Valid(item) || !known.Add(Key(item))) continue;
            var data = JsonSerializer.SerializeToUtf8Bytes(item);
            var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".json");
            // CreateNew обеспечивает только добавление; другой клиент не сможет заменить событие.
            try
            {
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { stream.Write(data); stream.Flush(true); }
                written++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { writeErrors++; }
        }
        return new(received, written, invalid, writeErrors);
    }
}
