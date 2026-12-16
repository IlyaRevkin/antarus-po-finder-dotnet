using System.Linq;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Data;

public partial class Database
{
    private const string SeedGroup = "group";
    private const string SeedSubtype = "subtype";
    private const string SeedController = "controller";
    private const string SeedModification = "modification";

    // Сид-список добавляет недостающее на ВСЕХ машинах при каждом открытии базы.
    // Без надгробий намеренно удалить его значение технически невозможно.
    // Ключи сравниваются точно как в EnsureDefault*: по имени, без локальных id/sync_id.
    private static bool IsSeedValue(string kind, string parent, string name) => kind switch
    {
        SeedGroup => parent == "" && HierarchyDefaultsData.EquipmentGroups.Any(x => x.Name == name),
        SeedSubtype => HierarchyDefaultsData.SubTypes.Any(x => x.GroupName == parent && x.Name == name),
        SeedController => parent == "" && HierarchyDefaultsData.Controllers.Any(x => x.Name == name),
        SeedModification => HierarchyDefaultsData.Modifications.Any(x => x.ControllerName == parent && x.DisplayName == name),
        _ => false,
    };

    private bool IsSeedDeleted(string kind, string parent, string name) =>
        ExecuteScalar("""
            SELECT 1 FROM hierarchy_seed_state
            WHERE kind=@k AND parent_name=@p AND name=@n AND deleted_at > revived_at
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@k", kind);
            cmd.Parameters.AddWithValue("@p", parent);
            cmd.Parameters.AddWithValue("@n", name);
        }) is not null;

    private void MarkSeedValue(string kind, string parent, string name, bool deleted)
    {
        if (!IsSeedValue(kind, parent, name)) return;
        var stamp = NowIsoPrecise();
        SaveSeedState(new ExportedHierarchySeedState
        {
            Kind = kind, ParentName = parent, Name = name,
            DeletedAt = deleted ? stamp : "", RevivedAt = deleted ? "" : stamp,
        });
        // Ручное восстановление снимает также прежние надгробия обмена по имени и sync_id.
        if (!deleted) ForgetSeedHierarchyDeletion(kind, parent, name);
    }

    private void ForgetSeedHierarchyDeletion(string kind, string parent, string name)
    {
        if (kind == SeedGroup || kind == SeedSubtype)
        {
            var label = kind == SeedGroup ? name : $"{parent} / {name}";
            ExecuteNonQuery("DELETE FROM hierarchy_tombstones WHERE kind=@k AND label=@l", cmd =>
            {
                cmd.Parameters.AddWithValue("@k", kind);
                cmd.Parameters.AddWithValue("@l", label);
            });
        }
    }

    private void SaveSeedState(ExportedHierarchySeedState state) => ExecuteNonQuery("""
        INSERT INTO hierarchy_seed_state(kind,parent_name,name,deleted_at,revived_at) VALUES(@k,@p,@n,@d,@r)
        ON CONFLICT(kind,parent_name,name) DO UPDATE SET deleted_at=excluded.deleted_at, revived_at=excluded.revived_at
        """, cmd =>
    {
        cmd.Parameters.AddWithValue("@k", state.Kind);
        cmd.Parameters.AddWithValue("@p", state.ParentName);
        cmd.Parameters.AddWithValue("@n", state.Name);
        cmd.Parameters.AddWithValue("@d", state.DeletedAt);
        cmd.Parameters.AddWithValue("@r", state.RevivedAt);
    });

    private List<ExportedHierarchySeedState> GetSeedState()
    {
        var states = new List<ExportedHierarchySeedState>();
        using var r = ExecuteReader("SELECT kind,parent_name,name,deleted_at,revived_at FROM hierarchy_seed_state ORDER BY kind,parent_name,name");
        while (r.Read()) states.Add(new ExportedHierarchySeedState
        {
            Kind = r.GetString(0), ParentName = r.GetString(1), Name = r.GetString(2),
            DeletedAt = r.GetString(3), RevivedAt = r.GetString(4),
        });
        return states;
    }

    private string ControllerName(int id) => ExecuteScalar("SELECT name FROM controller_models WHERE id=@id",
        cmd => cmd.Parameters.AddWithValue("@id", id)) as string ?? "";
}
