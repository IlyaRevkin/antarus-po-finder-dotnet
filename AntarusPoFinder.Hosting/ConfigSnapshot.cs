using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Infrastructure;

namespace AntarusPoFinder.App.Services;

public static class ConfigSnapshot
{
    public static (JsonObject RootNode, HierarchyExportData Hierarchy) ParseBytes(byte[] bytes)
    {
        var text = ConfigFileCrypto.TryDecrypt(bytes) ?? Encoding.UTF8.GetString(bytes);
        var rootNode = JsonNode.Parse(text)!.AsObject();
        var hierarchyData = JsonSerializer.Deserialize<HierarchyExportData>(text) ?? new HierarchyExportData();
        return (rootNode, hierarchyData);
    }
}
