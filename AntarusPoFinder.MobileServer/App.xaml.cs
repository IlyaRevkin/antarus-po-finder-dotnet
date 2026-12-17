using System.Windows;

namespace AntarusPoFinder.MobileServer;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length != 0 && e.Args is not ["--config", _])
        {
            MessageBox.Show("Укажите --config и путь к connections.json или запустите без аргументов.");
            Shutdown(1);
            return;
        }
        var window = new ServerWindow();
        window.OpenSettings(e.Args.LastOrDefault());
        window.Show();
    }
}
