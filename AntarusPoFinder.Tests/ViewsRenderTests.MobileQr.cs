using System.Reflection;
using System.Windows.Controls;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Fact]
    public void MobileAccess_WithoutHttpsConfiguration_StartsAndDisplaysQr()
    {
        Ui.Run(() =>
        {
            using var file = new TempDb();
            using var db = new Database(file.Path);
            var cfg = new ConfigService(db);
            cfg.Set("mobile_server_port", "0");
            var services = new AppServices(db, cfg, new HierarchyService(db));
            var view = new MobileAccessView(services, new SilentHost());
            var apply = typeof(MobileAccessView).GetMethod("Apply", BindingFlags.NonPublic | BindingFlags.Instance)!;
            try
            {
                apply.Invoke(view, new object[] { true });
                var image = Assert.IsType<Image>(view.FindName("QrImage"));
                var url = Assert.IsType<TextBox>(view.FindName("UrlBox"));
                Assert.NotNull(image.Source);
                Assert.StartsWith("http://", url.Text);
            }
            finally { apply.Invoke(view, new object[] { false }); }
        });
    }
}
