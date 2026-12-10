using System.IO;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Infrastructure;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

public class QrInstructionAppearanceTests
{
    private const string Key = "qr_instruction_icon_only";

    [Fact]
    public void ExistingDatabaseWithoutPreference_KeepsCompactQrButton()
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
            db.SetSetting("theme", "dark");

        // Проверяем повторное открытие существующей базы: одного seed для новых установок мало.
        using var reopened = new Database(file.Path);
        Assert.False(reopened.HasSetting(Key));
        Assert.Equal("true", new ConfigService(reopened).Get(Key));
        Assert.True(new ConfigService(reopened).QrInstructionIconOnly());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChosenQrAppearance_SurvivesRestart(bool iconOnly)
    {
        using var file = new TempDb();
        using (var db = new Database(file.Path))
            new ConfigService(db).SetQrInstructionIconOnly(iconOnly);

        using var reopened = new Database(file.Path);
        Assert.Equal(iconOnly, new ConfigService(reopened).QrInstructionIconOnly());
    }

    [Fact]
    public void PersonalQrPreference_IsNotExported()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        m.CfgA.Set(Key, "false");
        ConfigSyncService.Export(m.SvcA, m.Root.Path, "profileA");

        var plain = ConfigFileCrypto.TryDecrypt(File.ReadAllBytes(ConfigSyncService.ConfigPathFor(m.Root.Path)));
        var payload = JsonNode.Parse(plain!)!.AsObject();
        Assert.False(payload.ContainsKey(Key));
    }

    [Fact]
    public void IncomingConfig_CannotOverwritePersonalQrChoice()
    {
        using var m = new TwoMachines();
        m.SetSharedRoot();
        ConfigSyncService.Export(m.SvcA, m.Root.Path, "profileA");
        var path = ConfigSyncService.ConfigPathFor(m.Root.Path);
        var payload = JsonNode.Parse(ConfigFileCrypto.TryDecrypt(File.ReadAllBytes(path))!)!.AsObject();
        // Имитируем конфиг от другой версии программы, которая ещё экспортировала личный ключ.
        payload[Key] = "false";
        // Экспорт защищает свой файл от записи. Чужой снимок создаём отдельно, как при импорте.
        var incomingPath = Path.Combine(m.Root.Path, "incoming-config.json");
        File.WriteAllBytes(incomingPath, ConfigFileCrypto.Encrypt(payload.ToJsonString()));
        m.CfgB.SetQrInstructionIconOnly(true);

        ConfigSyncService.Apply(m.SvcB, incomingPath, m.Root.Path);

        Assert.True(m.CfgB.QrInstructionIconOnly());
    }

    [Fact]
    public void PrintingSettings_OfferCompactQrChoice()
    {
        // Сборка может лежать и в отдельном каталоге проверки: глубина bin не является контрактом.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "AntarusPoFinder.App")))
            root = root.Parent;
        Assert.NotNull(root);
        var app = Path.Combine(root!.FullName, "AntarusPoFinder.App");
        var doc = XDocument.Load(Path.Combine(app, "Views", "SettingsView.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var printing = Assert.Single(doc.Descendants().Where(e => (string?)e.Attribute(x + "Name") == "PrintingTab"));
        var choice = Assert.Single(printing.Descendants().Where(e => (string?)e.Attribute(x + "Name") == "QrInstructionIconOnlyCheck"));
        Assert.Equal("QrInstructionIconOnly_Changed", (string?)choice.Attribute("Checked"));
        Assert.Equal("QrInstructionIconOnly_Changed", (string?)choice.Attribute("Unchecked"));
    }
}
