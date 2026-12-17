using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace AntarusPoFinder.App.Services;

internal static class MobileQr
{
    internal static BitmapImage Create(string url)
    {
        var qr = new QRCodeGenerator().CreateQrCode(url, QRCodeGenerator.ECCLevel.Q);
        var bytes = new PngByteQRCode(qr).GetGraphic(16);
        var bmp = new BitmapImage();
        using var ms = new MemoryStream(bytes);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
