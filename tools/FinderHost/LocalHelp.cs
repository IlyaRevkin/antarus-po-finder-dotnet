using System.Diagnostics;
using System.Runtime.InteropServices;

internal static class LocalHelp
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint flags);

    public static bool Confirm()
    {
        const uint yesNo = 4, defaultNo = 0x100, foreground = 0x10000;
        const int yes = 6;
        return Environment.UserInteractive && MessageBoxW(IntPtr.Zero,
            "Открыть RustDesk для удалённой помощи на этом компьютере? " +
            "Специалист сможет видеть экран и управлять компьютером при подключении. " +
            "Продолжайте, только если доверяете специалисту.",
            "Амперус Лаб — удалённая помощь", yesNo | defaultNo | foreground) == yes;
    }

    public static void Launch(string exe)
    {
        // У клиента не должно быть доступа к потоку команд и ответов службы.
        using var client = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException();
        client.StandardInput.Close();
        client.BeginOutputReadLine();
        client.BeginErrorReadLine();
    }
}
