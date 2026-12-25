using System.Collections.Generic;

namespace AntarusPoFinder.Core.Services;

/// <summary>Краткий снимок прошивки — то, что уезжает в <c>catalog.list</c>.
///
/// ⚠️ Правило этого файла, ради которого он и существует отдельно от <see cref="Domain.FwVersionRecord"/>:
/// НИ ОДНОГО пути. <c>DiskPath</c>, <c>LocalPath</c>, <c>SourcePath</c>, <c>InstructionsPath</c> и
/// прочие колонки базы наружу не выходят — они непереносимы между машинами (у одной сетевой диск
/// <c>Z:\Software</c>, у другой <c>\\ANT-SRV\WebDisk\Software</c>) и как внешний вход небезопасны.
/// Поэтому запись базы НЕ сериализуется напрямую: добавь завтра в <c>FwVersionRecord</c> ещё одну
/// колонку с путём — и она молча уехала бы наружу. Здесь для этого нужно дописать поле руками.
///
/// <see cref="VersionSignature"/> — это <c>version_raw</c>, и он здесь ПОДПИСЬ ДЛЯ ЧЕЛОВЕКА, а не
/// ключ: один и тот же номер носят копии под разные подтипы и строки-конфигурации. Сопоставлять
/// прошивки можно только по <see cref="Subject"/>.</summary>
public sealed record CatalogSnapshot(
    CatalogSubject Subject,
    string VersionSignature,
    int HwVersion,
    int SwVersion,
    string UploadDate,
    string GroupName,
    string SubtypeName,
    string ControllerName,
    IReadOnlyList<string> LaunchTypes,
    string Tags,
    string Status,
    bool Archived,
    bool Released,
    bool IsOpc)
{
    /// <summary>Описание и журнал изменений — только в <c>catalog.get</c>: в списке из тысячи строк
    /// это мегабайты текста, которые спрашивающему списка не нужны.</summary>
    public string? Description { get; init; }

    public string? Changelog { get; init; }

    /// <summary>Манифест файлов — тоже только в <c>catalog.get</c>: его построение читает диск и
    /// считает SHA-256, то есть стоит сетевых обращений на каждую версию.</summary>
    public CatalogManifest? Files { get; init; }
}

/// <summary>Один файл версии в манифесте. <see cref="Name"/> — ИМЯ, а не путь: разделителей в нём
/// нет вовсе (см. <see cref="CatalogFiles"/>), потому что любой путь наружу — это и непереносимость
/// между машинами, и готовый внешний вход в файловую систему.</summary>
public sealed record CatalogFileEntry(string Role, string Name, long Bytes, string Sha256);

/// <summary>Манифест файлов версии.
///
/// <see cref="UnknownFiles"/> и <see cref="NestedFolders"/> — честный счётчик того, чего в манифесте
/// НЕТ: файлов неизвестной роли и подпапок (разложенный подпапками проект KINCO, папки исполнений).
/// Без них «у меня в папке семь файлов, а приехало три» выяснялось бы у наладчика, а не читалось из
/// ответа.</summary>
public sealed record CatalogManifest(
    IReadOnlyList<CatalogFileEntry> Files,
    int UnknownFiles,
    int NestedFolders);

/// <summary>Итог <c>catalog.verify</c>: сколько файлов сверено и сколько всего в них байт.</summary>
public sealed record CatalogVerifyResult(int Verified, long Bytes);

/// <summary>Содержимое одного файла версии.
///
/// <see cref="Bytes"/> и <see cref="Sha256"/> относятся к ТОМУ ЖЕ массиву, что лежит в
/// <see cref="Content"/>: получатель должен иметь возможность проверить, что до него доехало
/// ровно то, что отправляли, — и проверить это по своей копии, а не по состоянию чужого диска.
/// Путь здесь отсутствует намеренно, как и везде в ответах каталога.</summary>
public sealed record CatalogFileContent(string Role, string Name, long Bytes, string Sha256, byte[] Content);
