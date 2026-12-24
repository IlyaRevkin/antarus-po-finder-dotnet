using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Services;

public static partial class ConfigSyncService
{
    public const string SessionsPushErrorKey = "sessions_push_error";

    // Отдельный формат: даже случайно попавший сюда полный экспорт нельзя применить как конфиг.
    private sealed record InboxLetter(string Machine, string Login, string Origin,
        ExportedAppUser? User, List<ExportedSession>? Sessions);

    private static readonly JsonSerializerOptions InboxJson = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static bool AccessDenied(Exception ex) =>
        ex is UnauthorizedAccessException or System.Security.SecurityException ||
        ex is IOException && (ex.HResult & 0xffff) is 5 or 19 or 65 or 1314;

    private static string InboxPath(string root) => Path.Combine(root, "Конфиг", "Входящее");

    private static string LetterName(InboxLetter letter)
    {
        static string Safe(string value) =>
            new(value.Take(32).Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());

        // После обрезки и замены символов разные логины могут совпасть.
        var id = SHA256.HashData(Encoding.UTF8.GetBytes($"{letter.Machine}\0{letter.Login}\0{letter.Origin}"));
        var kind = letter.User is null ? "sessions" : "user";
        return $"{Safe(letter.Machine)}-{Safe(letter.Login)}-{Convert.ToHexString(id, 0, 8)}-{kind}.json";
    }

    private static void Post(string root, InboxLetter letter)
    {
        var bytes = ConfigFileCrypto.Encrypt(JsonSerializer.Serialize(letter, InboxJson));
        if (bytes.Length > MaxLetterBytes) throw new InvalidDataException("Слишком большое письмо.");
        var folder = Directory.CreateDirectory(InboxPath(root));
        var target = Path.Combine(folder.FullName, LetterName(letter));
        var temp = Path.Combine(folder.FullName, $"{Guid.NewGuid():N}.tmp");
        try
        {
            // Следующая отметка жизни заменяет снимок, иначе за месяц наберутся тысячи писем.
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private const int MaxLetterBytes = 4 * 1024 * 1024;

    private static InboxLetter ReadLetter(string path, string name)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxLetterBytes) throw new InvalidDataException("Слишком большое письмо.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        var json = ConfigFileCrypto.TryDecrypt(bytes) ?? throw new InvalidDataException("Повреждённое письмо.");
        var letter = JsonSerializer.Deserialize<InboxLetter>(json, InboxJson);
        if (letter is null || string.IsNullOrWhiteSpace(letter.Machine) ||
            string.IsNullOrWhiteSpace(letter.Origin) || string.IsNullOrWhiteSpace(letter.Login) ||
            LetterName(letter) != name)
            throw new InvalidDataException("Имя письма не соответствует отправителю.");

        var valid = (letter.User, letter.Sessions) switch
        {
            ({ } user, null) => user.AdLogin == letter.Login,
            (null, { Count: > 0 } rows) => rows.All(s => s is not null && s.OriginId == letter.Origin &&
                !string.IsNullOrWhiteSpace(s.SessionId)) && rows.Any(s => s.UserLogin == letter.Login),
            _ => false,
        };
        if (!valid) throw new InvalidDataException("Содержимое письма не соответствует отправителю.");
        return letter;
    }

    private static async Task DrainInboxAsync(AppServices services, string root, bool background)
    {
        if (string.IsNullOrWhiteSpace(root) || !AppSessions.IsAdmin(services.Cfg.CurrentRole())) return;

        // Сетевые операции уводим с UI, а общее соединение SQLite оставляем вызывающему потоку.
        Task<T> Run<T>(Func<T> work) => background ? Task.Run(work) : Task.FromResult(work());
        Task Write(Action work)
        {
            if (background) return Task.Run(work);
            work();
            return Task.CompletedTask;
        }

        try
        {
            var folder = InboxPath(root);
            var files = await Run(() => Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json") : []);
            if (files.Length == 0) return;
            // Иначе два администратора могут прочитать один ростер и затереть результаты друг друга.
            using var inboxLock = await Run(() => new FileStream(folder + ".lock", FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None));
            foreach (var file in files)
            {
                try
                {
                    var item = await Run(() => TakeLetter(file));
                    if (item is null) continue;
                    var (path, letter) = item.Value;
                    if (letter.User is { } user)
                    {
                        var disk = await Run(() => ReadRoster(root));
                        // БД ищет сначала по SyncId. Чужой идентификатор не должен позволить
                        // обновить роль другой учётной записи.
                        if (!string.IsNullOrEmpty(user.SyncId) &&
                            (disk.Users.Any(u => u.SyncId == user.SyncId && u.AdLogin != user.AdLogin) ||
                             services.Db.GetAppUsers().Any(u => u.SyncId == user.SyncId && u.AdLogin != user.AdLogin)))
                            throw new InvalidDataException("Идентификатор занят другим пользователем.");
                        disk.Users.Add(user);
                        var users = MergeRoster(services, disk.Users);
                        await Write(() =>
                        {
                            WriteRoster(root, disk.Node, users, letter.Login);
                            BumpRevisionMarkerCas(root, letter.Login, new[] { "Обновлены пользователи" });
                        });
                    }
                    else
                    {
                        var keepDays = services.Cfg.SessionKeepDays();
                        await Run(() => WriteSessions(root, letter.Sessions!.Select(ToAppSession).ToList(),
                            keepDays, letter.Origin, fromInbox: true));
                    }
                    await Write(() => File.Delete(path));
                }
                catch (Exception ex)
                {
                    AppLog.Warn(AppLog.AreaDb, $"Входящее, {Path.GetFileName(file)}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn(AppLog.AreaDb, $"Разбор входящих: {ex.Message}");
        }
    }

    private static (string Path, InboxLetter Letter)? TakeLetter(string path)
    {
        var name = Path.GetFileName(path);
        // Забираем снимок под отдельным именем, чтобы при удалении не потерять следующую
        // отметку жизни. После сбоя такой снимок снова попадёт в разбор.
        const string prefix = "pending.";
        if (name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length + 33 &&
            Guid.TryParseExact(name.Substring(prefix.Length, 32), "N", out _))
            name = name[(prefix.Length + 33)..];
        else
        {
            if (!name.EndsWith("-user.json", StringComparison.Ordinal) &&
                !name.EndsWith("-sessions.json", StringComparison.Ordinal))
            {
                if (DeleteExpired(path)) return null;
                throw new InvalidDataException("Неизвестный формат имени.");
            }
            var pending = Path.Combine(Path.GetDirectoryName(path)!, $"{prefix}{Guid.NewGuid():N}-{name}");
            File.Move(path, pending);
            path = pending;
        }
        if (DeleteExpired(path)) return null;
        return (path, ReadLetter(path, name));
    }

    private static bool DeleteExpired(string path)
    {
        if (File.GetLastWriteTimeUtc(path) >= DateTime.UtcNow.AddDays(-30)) return false;
        File.Delete(path);
        return true;
    }
}
