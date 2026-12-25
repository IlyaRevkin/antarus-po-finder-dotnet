using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>Чем кончилась попытка сохранить статью.</summary>
public enum KnowledgeSaveState
{
    Saved,

    /// <summary>Статью с тех пор, как её открыли, поправил кто-то другой. Своё НЕ записано.</summary>
    Conflict,

    /// <summary>Папка недоступна, нет прав, диск отвалился.</summary>
    Failed,
}

public sealed record KnowledgeSaveResult(KnowledgeSaveState State, string Path, string Problem = "")
{
    public bool Ok => State == KnowledgeSaveState.Saved;
}

/// <summary>
/// Правка статей базы знаний из программы.
///
/// Главное здесь — то, чего делать НЕЛЬЗЯ: молча перезаписать чужую правку. Статьи лежат на общем
/// диске, замков там нет, и двое вполне могут открыть одну статью одновременно. Поэтому при
/// открытии запоминается время изменения файла, а при сохранении сверяется: разошлось — отказ
/// с <see cref="KnowledgeSaveState.Conflict"/>, и решает человек, а не программа.
///
/// Второе — имена. Статья называется файлом, а имя файла приходит из текста, который человек
/// набрал: туда попадают двоеточия, слэши и прочее, чего файловая система не принимает. Приведение
/// имени здесь одно на всех (<see cref="SafeFileName"/>), иначе каждое место чинило бы его
/// по-своему.
/// </summary>
public static class KnowledgeEditor
{
    /// <summary>Что нельзя в имени файла — своим списком, а не <c>Path.GetInvalidFileNameChars</c>:
    /// тот зависит от системы, а имена статей едут на общий диск и видны всем машинам.</summary>
    private static readonly char[] Forbidden = { '\\', '/', ':', '*', '?', '"', '<', '>', '|', '\n', '\r', '\t' };

    /// <summary>Имена, которых в Windows не может быть у файла, как ни старайся.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string SafeFileName(string? title)
    {
        var name = (title ?? "").Trim();
        foreach (var bad in Forbidden) name = name.Replace(bad, ' ');
        while (name.Contains("  ", StringComparison.Ordinal)) name = name.Replace("  ", " ");

        // Точка в конце имени Windows молча отбрасывает, и файл оказывается не тем, что просили.
        name = name.Trim().TrimEnd('.').Trim();

        if (name.Length == 0) name = "Без названия";
        if (Reserved.Contains(name)) name += " (статья)";
        return name.Length > 120 ? name[..120].Trim() : name;
    }

    /// <summary>Куда ляжет новая статья. Раздел — подпапка; пустой раздел значит корень.</summary>
    public static string PathFor(string folder, string? section, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var directory = string.IsNullOrWhiteSpace(section) ? folder : Path.Combine(folder, SafeFileName(section));
        return Path.Combine(directory, SafeFileName(title) + ".md");
    }

    /// <summary>Свободное имя рядом с занятым: «Как залить (2).md». Нужно при создании статьи с
    /// именем, которое уже есть: отказ в такой момент означал бы потерю набранного текста.</summary>
    public static string FreePath(string path)
    {
        if (!File.Exists(path)) return path;

        var directory = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(directory, $"{name} ({i}){extension}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(directory, $"{name} ({Guid.NewGuid():N}){extension}");
    }

    /// <summary>Отметка о состоянии файла на момент открытия. Ноль — файла не было (новая статья).</summary>
    public static long Stamp(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>
    /// Записать статью. <paramref name="stamp"/> — то, что вернул <see cref="Stamp"/> при открытии.
    /// </summary>
    public static KnowledgeSaveResult Save(string path, string text, long stamp)
    {
        try
        {
            var now = Stamp(path);
            if (now != stamp)
                return new KnowledgeSaveResult(KnowledgeSaveState.Conflict, path,
                    now == 0
                        ? "Статью кто-то удалил или перенёс, пока она была открыта."
                        : "Статью успел поправить кто-то другой. Ваш текст не записан, чтобы не затереть чужой.");

            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // Пишем через временный файл рядом: прерванная запись прямо в статью оставила бы её
            // наполовину написанной, а это общий диск — читать её в таком виде будут все.
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, text ?? "");
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);

            return new KnowledgeSaveResult(KnowledgeSaveState.Saved, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new KnowledgeSaveResult(KnowledgeSaveState.Failed, path, e.Message);
        }
    }

    /// <summary>Записать свой текст рядом, не трогая чужую правку. Выход из конфликта, который
    /// никому ничего не стоит: обе версии целы, а свести их человек может глазами.</summary>
    public static KnowledgeSaveResult SaveBeside(string path, string text, string author)
    {
        var directory = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var who = SafeFileName(string.IsNullOrWhiteSpace(author) ? "правка" : author);
        var beside = FreePath(Path.Combine(directory, $"{name} ({who}){Path.GetExtension(path)}"));
        return Save(beside, text, 0);
    }

    /// <summary>Удалить статью. Отдельным методом ради одного: удаление — это не «сохранить
    /// пустую», и подтверждение у него своё.</summary>
    public static KnowledgeSaveResult Delete(string path)
    {
        try
        {
            File.Delete(path);
            return new KnowledgeSaveResult(KnowledgeSaveState.Saved, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new KnowledgeSaveResult(KnowledgeSaveState.Failed, path, e.Message);
        }
    }

    /// <summary>Разделы, которые уже есть: подсказка при создании статьи, чтобы разделы не
    /// размножались опечатками («Прошивки» и «прошивки» — это две разные папки).</summary>
    public static IReadOnlyList<string> Sections(IEnumerable<KnowledgeArticle> articles)
        => (articles ?? Array.Empty<KnowledgeArticle>())
            .Select(a => a.Section)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
}
