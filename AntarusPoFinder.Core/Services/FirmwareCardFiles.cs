using System.IO;
using AntarusPoFinder.Core.Loader;

namespace AntarusPoFinder.Core.Services;

/// <summary>Фактические файлы карточки, без WPF. Пути из БД и подсказки не доказывают наличия файла:
/// отметки и кнопки должны опираться на тот же поиск, которым затем открывается проект.</summary>
public sealed record FirmwareCardFiles(bool HasLfs, bool HasPsl, bool HasPlcFile, bool HasHmi,
    string? PlcOpenExtension, string? HmiOpenExtension)
{
    public static FirmwareCardFiles Scan(PlcOpenSources plc, HmiOpenSources hmi)
    {
        var files = LoaderFiles.FindDeploymentFiles(plc.VersionFolders, plc.ExecutableHint, null, plc.VersionRaw);
        var plcTarget = PlcOpenResolver.Resolve(plc);
        var hmiTarget = HmiOpenResolver.Resolve(hmi);
        // Резолвер может вернуть пустую папку для ручного просмотра. Это ещё не проект и не
        // основание показывать HMI ✓; пункт открытия самой папки остаётся в меню карточки.
        var hasHmi = HasProjectContent(hmiTarget);
        return new(files.HasLfs, files.HasPsl, File.Exists(plcTarget), hasHmi,
            PlcOpenResolver.ExtensionOf(plcTarget), hasHmi ? PlcOpenResolver.ExtensionOf(hmiTarget) : null);
    }

    private static bool HasProjectContent(string? path)
    {
        if (File.Exists(path)) return !JunkFiles.IsJunk(path!);
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return false;
        try
        {
            return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                .Any(f => !JunkFiles.IsJunk(f) && !VersionLayout.IsServiceFile(f));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
