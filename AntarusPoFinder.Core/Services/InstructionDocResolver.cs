using System.IO;
using System.Linq;

namespace AntarusPoFinder.Core.Services;

/// <summary>Что именно лежит в папке инструкции конкретной прошивки: исходный документ Word для правки
/// (.docx/.doc), готовый PDF для печати, интерактивный HTML (.html/.htm), и не устарел ли PDF
/// относительно docx. Файлы живут в
/// ОДНОЙ папке (общая папка «Инструкция» рядом с папкой контроллера) — docx это исходник, pdf собирается
/// из него, чтобы печатать сразу, без открытия редактора. Когда docx правят, pdf надо пересобрать —
/// признак <see cref="InstructionDoc.PdfStale"/> отвечает на этот вопрос по времени изменения файлов.
///
/// Ходит на диск (в т.ч. сетевой) — звать из фонового обхода или по клику, не из отрисовки.</summary>
public sealed record InstructionDoc(string? Folder, string? Docx, string? Pdf, string? Newest, bool PdfStale)
{
    /// <summary>Самостоятельная интерактивная инструкция из той же папки. Наличие документа,
    /// печать и QR не зависят от предпочтения формата просмотра.</summary>
    public string? Html { get; init; }

    /// <summary>Файл для просмотра. При наличии пары HTML/PDF выключенный переключатель
    /// возвращает PDF независимо от дат файлов. Если HTML нет, включённый переключатель отдаёт
    /// PDF, а выключенный сохраняет прежний выбор файла (в том числе исходников Word).</summary>
    public string? PathForViewing(bool preferInteractive) => preferInteractive
        ? Html ?? Pdf ?? Newest
        : Html is not null ? Pdf ?? Newest : Newest;

    /// <summary>Есть ли вообще какой-то файл инструкции (docx, pdf, html или легаси-файл иного формата).</summary>
    public bool HasAny => Newest is not null;

    /// <summary>Есть что печатать: готовый pdf либо docx, из которого его можно собрать.</summary>
    public bool CanPrint => Pdf is not null || Docx is not null;

    /// <summary>Куда положить собранный из docx PDF — рядом с docx, тем же именем. Так оба файла
    /// оказываются в одной папке конвертации, как и требуется.</summary>
    public string? ExpectedPdfPath => Docx is null ? null : Path.ChangeExtension(Docx, ".pdf");
}

public static class InstructionDocResolver
{
    private static readonly string[] DocxExts = { ".docx", ".doc" };

    /// <summary>storedPath — путь, записанный к версии в БД (файл или папка, может уже не существовать);
    /// sharedFolder — общая папка «Инструкция» рядом с папкой контроллера (каноническая папка конвертации).
    /// Папкой инструкции считается общая папка, если она есть, — именно в ней лежат docx и его pdf.</summary>
    /// <param name="excludeSubfolder">Подпапка, которую не считать частью документа. По умолчанию —
    /// «Прежние редакции» (<see cref="InstructionStorage.PreviousFolderName"/>), и это НЕ косметика:
    /// туда уезжает прежняя редакция при перезаливке, и считайся она документом наравне с остальными
    /// — «самым свежим файлом в папке» рано или поздно оказался бы архив, а карточка и QR показывали
    /// бы исправленной инструкции ту самую редакцию с ошибкой, ради замены которой всё и делалось.
    /// Пустая строка — вся папка целиком.</param>
    public static InstructionDoc Resolve(string? storedPath, string? sharedFolder,
        string? excludeSubfolder = InstructionStorage.PreviousFolderName)
    {
        // Переименованную папку версии (откат дописал «_ОТКАТАНО» и т.п.) чиним и здесь, а не только
        // внутри DocFileResolver: по storedPath ниже выбирается ещё и папка документа.
        storedPath = VersionPathRetarget.Fix(storedPath);
        var newest = DocFileResolver.Resolve(storedPath, sharedFolder, excludeSubfolder);
        var folder = FolderOf(newest, storedPath, sharedFolder);
        if (folder is null || !Directory.Exists(folder))
            return new InstructionDoc(folder, null, null, newest, false);

        var docx = NewestWithExt(folder, DocxExts, excludeSubfolder);
        var pdf = NewestWithExt(folder, new[] { ".pdf" }, excludeSubfolder);
        var html = NewestWithExt(folder, new[] { ".html", ".htm" }, excludeSubfolder);
        var stale = docx is not null && (pdf is null || WrittenAt(docx) > WrittenAt(pdf));
        return new InstructionDoc(folder, docx, pdf, newest ?? docx ?? pdf ?? html, stale) { Html = html };
    }

    /// <summary>Общая папка инструкции — предпочтительна (это и есть папка конвертации). Иначе — папка
    /// сохранённого пути (сам путь, если это папка, или каталог файла). Иначе — каталог самого свежего
    /// найденного файла. null — открывать нечего.</summary>
    private static string? FolderOf(string? newestFile, string? storedPath, string? sharedFolder)
    {
        if (!string.IsNullOrEmpty(sharedFolder) && Directory.Exists(sharedFolder)) return sharedFolder;
        if (!string.IsNullOrEmpty(storedPath))
        {
            if (Directory.Exists(storedPath)) return storedPath;
            if (File.Exists(storedPath)) return Path.GetDirectoryName(storedPath);
        }
        return newestFile is not null ? Path.GetDirectoryName(newestFile) : null;
    }

    private static string? NewestWithExt(string folder, string[] exts, string? excludeSubfolder)
    {
        try
        {
            // .lnk отсеивается вместе с прочим неподходящим расширением — ярлык на уехавшую на
            // третий диск инструкцию документом не является. Заглушка «Инструкция в разработке» —
            // тоже .pdf, и её приходится отсеивать явно: иначе «инструкция есть, можно печатать»
            // включалось бы ровно там, где инструкции ещё нет (см. DocFileResolver.IsNotADocument).
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => exts.Contains(Path.GetExtension(f).ToLowerInvariant())
                            && !DocFileResolver.IsNotADocument(f)
                            && !DocFileResolver.IsUnder(folder, f, excludeSubfolder))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static DateTime WrittenAt(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception)
        {
            return DateTime.MinValue;
        }
    }
}
