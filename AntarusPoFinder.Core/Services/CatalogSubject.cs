using System;
using System.Collections.Generic;
using AntarusPoFinder.Contracts;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>СУБЪЕКТ каталога — ключ, по которому на прошивку ссылаются СНАРУЖИ (первый шаг
/// интеграции с «Амперус Лаб»: Лаб читает каталог Finder через отдельный процесс, см.
/// tools/CatalogHost).
///
/// Из чего он собран и почему именно из этого:
/// <list type="bullet">
/// <item><description><b>firmwareId = sync_id.</b> Единственный идентификатор строки, ПЕРЕНОСИМЫЙ
/// между машинами (см. FwVersionRecord.SyncId). Локальный <c>id</c> у коллеги другой, и ссылка по
/// нему указывала бы на чужую прошивку — молча и правдоподобно.</description></item>
/// <item><description><b>executionId = execution.</b> Исполнения («3 насоса», «ПЧ Danfoss») — это
/// РАЗНЫЕ одновременно актуальные прошивки одного шкафа (см. FwExecution), поэтому они обязаны
/// различаться и снаружи. Пустая строка — полноправное значение «базовая сборка», а НЕ «данных
/// нет»: именно так выглядит обычная прошивка без деления на исполнения.</description></item>
/// <item><description><b>familyId = copy_of.</b> Копия прошивки под другой подтип — самостоятельная
/// версия со своим sync_id, но родню знать надо (решение модерации выпускает её разом). Пусто у
/// обычной загрузки, и тогда семьи у субъекта нет.</description></item>
/// </list>
///
/// ⚠️ Чего в субъекте НЕТ и быть не может: номера версии как ключа и ЛЮБОГО пути. Номер версии на
/// двух машинах совпадает у разных строк (копии под подтипы, конфигурации), а путь непереносим в
/// принципе — у одной машины <c>Z:\Software</c>, у другой <c>\\ANT-SRV\WebDisk\Software</c>.
/// <c>VersionRaw</c> уезжает наружу отдельным полем-подписью (<see cref="CatalogSnapshot"/>) —
/// человеку показать, а не сопоставлять.</summary>
public sealed record CatalogSubject(string FirmwareId, string ExecutionId, string FamilyId)
{
    /// <summary>Субъект по строке прошивки. Исполнение нормализуется ровно тем же
    /// <see cref="FwExecution.Normalize"/>, которым оно нормализуется при вводе: иначе «ПЧ  Danfoss»
    /// из базы и «ПЧ Danfoss» из запроса Лаб оказались бы разными субъектами одной прошивки.</summary>
    public static CatalogSubject From(FwVersionRecord record) => new(
        FirmwareId: record.SyncId ?? "",
        ExecutionId: FwExecution.Normalize(record.Execution),
        FamilyId: record.CopyOf ?? "");

    /// <summary>Субъект годен к выдаче наружу. Строка без sync_id — это запись, которой на другой
    /// машине не существует: отдать её наружу значит выдать ссылку, которую некому разрешить.
    /// Такие записи каталог не показывает вовсе (их заводит только очень старая база — обычное
    /// заведение версии sync_id проставляет само, см. Database.AddFwVersion).</summary>
    /// <remarks>В ответ НЕ сериализуется: это наше решение «показывать запись или нет», а не
    /// свойство субъекта — нечитаемая снаружи запись в ответ просто не попадает.</remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsAddressable => FirmwareId.Length > 0;

    /// <summary>Субъект КОНКРЕТНОГО ФАЙЛА этой прошивки в терминах общего пакета договора
    /// (<see cref="Contracts.SubjectId"/>), которым пользуются обе стороны обмена.
    ///
    /// Уровней намеренно два, и путать их нельзя. <see cref="CatalogSubject"/> отвечает на вопрос
    /// «какая это прошивка» — им мы группируем строки базы и по нему же приходит запрос от Лаб.
    /// <see cref="Contracts.SubjectId"/> отвечает на вопрос «на какой именно файл ты ссылаешься»:
    /// у одной прошивки есть и проект, и собранная прошивка, и инструкция, и у каждого свой хеш и
    /// своя судьба. Слить их в один тип значило бы либо потерять роль, либо завести по субъекту на
    /// каждый файл там, где речь идёт о прошивке целиком.</summary>
    public SubjectId ToArtifact(string catalogId, ArtifactRole role) =>
        new(catalogId, FirmwareId, ExecutionId, FamilyId, role);
}

/// <summary>РОЛЬ файла в манифесте — чем этот файл является для того, кто прошивку забирает.
/// Закрытый список: роль, которую мы не понимаем, в манифест не попадает (политика «непонятое — не
/// успех»), а не уезжает наружу расширением файла в качестве имени роли.</summary>
public static class CatalogArtifactRole
{
    public const string Psl = "psl";
    public const string Lfs = "lfs";
    public const string Zop = "zop";
    public const string Hmi = "hmi";
    public const string Instruction = "instruction";
    public const string IoMap = "iomap";
    public const string Modbus = "modbus";

    /// <summary>Роль файла ПРОШИВКИ по расширению. null — файл в папке «Прошивка\» есть, но чем он
    /// является, мы не знаем (ресурсы проекта, readme автора, временный файл): такой файл в манифест
    /// не идёт, а считается в <c>unknownFiles</c> снимка — чтобы «файлов 3, а у меня их 7» было
    /// видно сразу, а не выяснялось у наладчика.</summary>
    public static string? OfFirmwareFile(string fileName)
    {
        var ext = System.IO.Path.GetExtension(fileName);
        if (string.Equals(ext, ".psl", StringComparison.OrdinalIgnoreCase)) return Psl;
        if (string.Equals(ext, ".lfs", StringComparison.OrdinalIgnoreCase)) return Lfs;
        if (string.Equals(ext, ".zop", StringComparison.OrdinalIgnoreCase)) return Zop;
        return null;
    }

    /// <summary>Папка раскладки версии → роль её файлов. Порядок перечисления = порядок обхода, он
    /// же порядок в манифесте: манифест должен быть ОДИНАКОВЫМ при повторном запросе, иначе его
    /// нельзя ни сравнить, ни закэшировать.</summary>
    public static IReadOnlyList<(string Slot, string Role)> DocumentSlots { get; } = new[]
    {
        (HierarchyFolders.Instructions, Instruction),
        (HierarchyFolders.Modbus, Modbus),
        (HierarchyFolders.IoMap, IoMap),
        (HierarchyFolders.Hmi, Hmi),
    };
}
