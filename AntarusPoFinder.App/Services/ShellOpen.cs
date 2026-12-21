using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using AntarusPoFinder.App.Views;

namespace AntarusPoFinder.App.Services;

/// <summary>ОТКРЫТЬ ФАЙЛ ИЛИ ПАПКУ СРЕДСТВАМИ WINDOWS, НЕ УРОНИВ ПРОГРАММУ.
///
/// Автоматический отчёт о сбое с рабочей машины (декабрь 2026): нажали «Открыть» на версии, файл
/// которой — .lfs, а в системе этому расширению не сопоставлена ни одна программа. Windows ответила
/// «Приложение не найдено» исключением, и Finder закрылся целиком — вместо того чтобы сказать
/// человеку одну понятную фразу.
///
/// Беда не в конкретном расширении: .lfs, .psl и проекты ПЛК открываются чужими программами,
/// которых на машине может не быть вовсе (наладчик ставит SMLogix не везде). Поэтому запуск
/// оболочкой всегда идёт через это место, и отказ — обычный разговор с человеком, а не крах.</summary>
internal static class ShellOpen
{
    /// <summary>Открыть файл той программой, которую Windows считает для него основной.</summary>
    public static bool File(string path, string title)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            AppMessageBox.Show("Путь к файлу не задан.", title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception ex)
        {
            // Нет сопоставленной программы — самый частый случай, и человеку здесь нужен не код
            // ошибки, а выход: показать файл в папке и открыть его оттуда чем угодно.
            var extension = Path.GetExtension(path);
            var what = string.IsNullOrEmpty(extension) ? "этого файла" : $"файлов {extension}";
            var answer = AppMessageBox.Show(
                $"Windows не знает, чем открывать {what}:\n{path}\n\n{ex.Message}\n\nПоказать файл в папке?",
                title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes);
            if (answer == MessageBoxResult.Yes) Select(path, title);
            return false;
        }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Не удалось открыть файл:\n{path}\n\n{ex.Message}",
                title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>Открыть папку в проводнике.</summary>
    public static bool Folder(string path, string title)
    {
        try
        {
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            start.ArgumentList.Add(path);
            Process.Start(start);
            return true;
        }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Не удалось открыть папку:\n{path}\n\n{ex.Message}",
                title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>Показать файл в проводнике выделенным. Путь уходит одним аргументом после
    /// «/select,» — список аргументов здесь не годится, проводник ждёт именно такую склейку.</summary>
    public static bool Select(string path, string title)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            AppMessageBox.Show($"Не удалось показать файл в папке:\n{path}\n\n{ex.Message}",
                title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }
}
