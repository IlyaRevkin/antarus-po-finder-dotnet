using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Data;

public record OpcRenumberRow(int Id, string OldRaw, string? NewRaw, string? SkipReason);
public record OpcRenumberLine(string Name, int TargetSw, int Total, List<OpcRenumberRow> Mismatches);

public partial class Database
{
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
                report.Add(new(name, sw, line.Count(), rows));
                foreach (var v in line.Where(v => v.SwVersion != sw))
                {
                    var id = v.Id!.Value;
                    var number = FwVersionNumber.Parse(v.VersionRaw);
                    if (number is null || number.HwVersion != hw || number.EqPrefix != v.EqPrefix
                        || number.SubPrefix != v.SubPrefix)
                    {
                        rows.Add(new(id, v.VersionRaw, null, "номер не разобран или расходится с полями шкафа"));
                        continue;
                    }

                    string raw;
                    try { raw = number.WithSwVersion(sw).Raw; }
                    catch (FormatException)
                    {
                        rows.Add(new(id, v.VersionRaw, null, "некорректная дата в номере"));
                        continue;
                    }
                    rows.Add(new(id, v.VersionRaw, raw, null));
                    if (!apply) continue;
                    var changed = ExecuteNonQuery("""
                        UPDATE fw_versions SET sw_version=@sw, version_raw=@raw
                        WHERE id=@id AND is_opc=1
                        """, cmd =>
                    {
                        cmd.Parameters.AddWithValue("@sw", sw);
                        cmd.Parameters.AddWithValue("@raw", raw);
                        cmd.Parameters.AddWithValue("@id", id);
                    });
                    if (changed != 1) throw new InvalidOperationException($"Не обновлена запись {id}");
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
