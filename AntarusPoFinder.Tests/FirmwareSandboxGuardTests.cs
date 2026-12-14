using System;
using System.IO;
using AntarusPoFinder.App.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AntarusPoFinder.Tests;

public class FirmwareSandboxGuardTests
{
    [Fact]
    public void SandboxNeverDeploysFromAStaleSnapshot()
    {
        Assert.False(FirmwareSandboxGuard.CanDeployToPlc(true));
        Assert.True(FirmwareSandboxGuard.CanDeployToPlc(false));
    }
    [Fact]
    public void RefusesDatabaseWithPathsOutsideLocalMirror()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-sandbox-guard-" + Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(root, "profile");
        var po = Path.Combine(root, "mirror", "ПО");
        Directory.CreateDirectory(profile); Directory.CreateDirectory(po);
        File.WriteAllText(Path.Combine(profile, "sandbox-unverified.txt"), "");
        File.WriteAllText(Path.Combine(profile, "sandbox-unverified.json"), "[]");
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(profile, "po_finder.db"), Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE fw_versions(disk_path TEXT, local_path TEXT, io_map_path TEXT, instructions_path TEXT, hmi_path TEXT, modbus_map_path TEXT)";
            command.ExecuteNonQuery();
            command.CommandText = "CREATE TABLE sandbox_suppressed_lines(subtype_id INTEGER, controller_id INTEGER, hw_version INTEGER, sw_version INTEGER, is_opc INTEGER, request_num TEXT, cabinet_sn TEXT, execution TEXT, config_name TEXT)";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO fw_versions VALUES($path,'','','','','')";
            command.Parameters.AddWithValue("$path", Path.Combine(po, "test"));
            command.ExecuteNonQuery();
            FirmwareSandboxGuard.Validate(profile, po);
            command.Parameters["$path"].Value = Path.Combine(root, "original", "fw");
            command.ExecuteNonQuery();
            Assert.Throws<InvalidOperationException>(() => FirmwareSandboxGuard.Validate(profile, po));
        }
        finally { Directory.Delete(root, true); }
    }
}
