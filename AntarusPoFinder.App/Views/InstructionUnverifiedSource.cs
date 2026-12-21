using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

/// <summary>Строки тестового индекса для черновиков; не создаёт записей в рабочей БД.</summary>
internal static class InstructionUnverifiedSource
{
    public const string State = "Статус не подтверждён — только черновик";

    public static IReadOnlyList<FwVersionRecord> Parse(string json)
    {
        var items = JsonSerializer.Deserialize<FirmwareSandboxUnverified[]>(json) ?? Array.Empty<FirmwareSandboxUnverified>();
        return items.Where(x => x is not null && !x.DisplayOnly).Select(x =>
        {
            var (request, serial) = x.IsOpc ? FirmwareTestGrouping.OpcDetails(x.Folder ?? "", x.Filename ?? "") : ("", "");
            return new FwVersionRecord
            {
                RequestNum = request, CabinetSn = serial,
                // Идентификатор, путь и статус не угадываем: это не запись fw_versions.
                GroupName = x.Group ?? "", SubtypeName = x.Subtype ?? "", CtrlName = x.Controller ?? "",
                VersionRaw = x.Version ?? "", Filename = x.Filename ?? "", IsOpc = x.IsOpc,
            };
        }).ToArray();
    }
}
