using System.Globalization;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Core.Data;

public record OpcRenumberRow(int Id, string OldRaw, string? NewRaw, string? SkipReason);
public record OpcCollision(string Raw, int OccupiedBy, int Id, string AssignedRaw);
public record OpcRenumberLine(string Name, int TargetSw, int Total, List<OpcRenumberRow> Mismatches)
{
    public List<OpcCollision> Collisions { get; } = new();
    public List<string> RemainingDuplicates { get; } = new();
    public Dictionary<int, string> CabinetDetails { get; } = new();
}

public partial class Database
{
    private static DateTime? OpcDate(FwVersionRecord v)
    {
        if (!string.IsNullOrWhiteSpace(v.DtStr))
            return DateTime.TryParseExact(v.DtStr, "yyyyMMdd_HHmm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var dt) ? dt : null;

        // Дата ФАЙЛА идёт раньше даты загрузки намеренно. У импортированных записей upload_date —
        // это минута импорта дерева, одна на сотни версий: номера из неё вышли бы одинаковыми и
        // разъезжались бы искусственным сдвигом минут. У самих файлов прошивок дата настоящая.
        if (!string.IsNullOrWhiteSpace(v.Filename) && Path.GetFileName(v.Filename) == v.Filename
            && Path.IsPathFullyQualified(v.DiskPath))
            foreach (var folder in VersionLayout.FirmwareFolders(v.DiskPath))
            {
                try
                {
                    var file = new FileInfo(Path.Combine(folder, v.Filename));
                    if (file.Exists && file.LastWriteTimeUtc > DateTime.FromFileTimeUtc(0))
                        return file.LastWriteTime;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // У старой раскладки файл может лежать прямо в папке версии.
                }
            }

        if (DateTime.TryParseExact(v.UploadDate, ["yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm",
                "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyyMMdd_HHmm"], CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var upload)) return upload;

        return null;
    }

    // Проверено по OpcLayout.FolderName: при наличии заявки или SN номер в имя папки
    // не входит. У старых папок без обоих признаков именем может быть прежний version_raw.
    // В обоих случаях оставляем disk_path, файлы и CHANGELOG.md как есть.
    public List<OpcRenumberLine> RenumberOpc(bool apply = false)
    {
        if (apply) Exec("BEGIN IMMEDIATE");
        try
        {
            var report = new List<OpcRenumberLine>();
            var lines = GetAllFwVersionsWithNames(includeArchived: true)
                .Where(v => v.IsOpc)
                .GroupBy(v => (v.SubtypeId, v.ControllerId, v.HwVersion));
            foreach (var line in lines)
            {
                var (subtype, controller, hw) = line.Key;
                var sw = GetOpcSwVersion(subtype, controller, hw);
                var first = line.First();
                var name = $"{first.GroupName}/{first.SubtypeName}/{first.CtrlName} hw={hw}";
                var rows = new List<OpcRenumberRow>();
                var entry = new OpcRenumberLine(name, sw, line.Count(), rows);
                report.Add(entry);
                var occupied = new Dictionary<string, int>();
                var planned = new List<(FwVersionRecord Version, DateTime Date, FwVersionNumber Number)>();
                foreach (var v in line.OrderBy(v => v.Id))
                {
                    var id = v.Id!.Value;
                    entry.CabinetDetails[id] = OpcLayout.CabinetDetails(v.RequestNum, v.CabinetSn);
                    var number = FwVersionNumber.Parse(v.VersionRaw);
                    if (number is null || number.HwVersion != hw || number.EqPrefix != v.EqPrefix
                        || number.SubPrefix != v.SubPrefix)
                    {
                        occupied.TryAdd(v.VersionRaw, id);
                        rows.Add(new(id, v.VersionRaw, null, "номер не разобран или расходится с полями шкафа"));
                        continue;
                    }

                    if (OpcDate(v) is not { } date)
                    {
                        occupied.TryAdd(v.VersionRaw, id);
                        rows.Add(new(id, v.VersionRaw, null, !string.IsNullOrWhiteSpace(v.DtStr)
                            ? "некорректная дата dt_str"
                            : "нет пригодной даты загрузки и недоступна дата файла прошивки"));
                        continue;
                    }
                    planned.Add((v, date, FwVersionNumber.Build(v.EqPrefix, v.SubPrefix, hw, sw, date, includeDate: true)));
                }

                // Сначала занимаем все исходные минуты, чтобы сдвиг не вытеснил соседний шкаф.
                // При равенстве сохраняем готовый номер, затем меньший id. Сдвиг записываем
                // только в dt_str и номер, настоящая дата загрузки остаётся в upload_date.
                foreach (var (v, _, target) in planned.OrderByDescending(p => p.Version.VersionRaw == p.Number.Raw))
                    occupied.TryAdd(target.Raw, v.Id!.Value);
                foreach (var (v, date, target) in planned)
                {
                    var id = v.Id!.Value;
                    var assigned = target;
                    var owner = occupied[target.Raw];
                    if (owner != id)
                    {
                        var minute = date;
                        do
                        {
                            minute = minute.AddMinutes(1);
                            assigned = FwVersionNumber.Build(v.EqPrefix, v.SubPrefix, hw, sw, minute, includeDate: true);
                        } while (!occupied.TryAdd(assigned.Raw, id));
                        entry.Collisions.Add(new(target.Raw, owner, id, assigned.Raw));
                    }
                    var raw = assigned.Raw;
                    if (v.SwVersion == sw && v.VersionRaw == raw && v.DtStr == assigned.DtStr) continue;
                    rows.Add(new(id, v.VersionRaw, raw, null));
                    if (!apply) continue;
                    var changed = ExecuteNonQuery("""
                        UPDATE fw_versions SET sw_version=@sw, version_raw=@raw, dt_str=@dt
                        WHERE id=@id AND is_opc=1
                        """, cmd =>
                    {
                        cmd.Parameters.AddWithValue("@sw", sw);
                        cmd.Parameters.AddWithValue("@dt", assigned.DtStr);
                        cmd.Parameters.AddWithValue("@raw", raw);
                        cmd.Parameters.AddWithValue("@id", id);
                    });
                    if (changed != 1) throw new InvalidOperationException($"Не обновлена запись {id}");
                }

                // Проверяем итог и в предпросмотре. Совпадать могут только старые номера
                // пропущенных записей: без достоверной даты разводить их нельзя.
                var changes = rows.Where(r => r.NewRaw != null).ToDictionary(r => r.Id, r => r.NewRaw!);
                foreach (var duplicate in line.GroupBy(v => changes.GetValueOrDefault(v.Id!.Value, v.VersionRaw))
                             .Where(g => g.Count() > 1))
                {
                    if (duplicate.Any(v => changes.ContainsKey(v.Id!.Value)))
                        throw new InvalidOperationException($"{name}: повтор номера {duplicate.Key}");
                    var cabinets = duplicate.Select(v => $"#{v.Id} {entry.CabinetDetails[v.Id!.Value]}".TrimEnd());
                    entry.RemainingDuplicates.Add($"{duplicate.Key}: {string.Join(", ", cabinets)}");
                }
            }
            if (apply) Exec("COMMIT");
            return report;
        }
        catch
        {
            if (apply) Exec("ROLLBACK");
            throw;
        }
    }
}
