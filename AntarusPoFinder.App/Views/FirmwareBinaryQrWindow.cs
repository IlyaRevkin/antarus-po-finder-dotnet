using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using AntarusPoFinder.App.Services;
using AntarusPoFinder.Core.Services;
using QRCoder;

namespace AntarusPoFinder.App.Views;

/// <summary>Отдельный QR файла прошивки; QR инструкции остаётся прежним.</summary>
public sealed class FirmwareBinaryQrWindow : Window
{
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };

    private FirmwareBinaryQrWindow(AppServices services, string syncId, string name, string version, bool provisional)
    {
        Title = "QR файла прошивки";
        SetResourceReference(BackgroundProperty, "BgBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        Width = 580; Height = 560; MinWidth = 400; MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(20) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(new TextBlock { Text = $"{name} — {version}", TextWrapping = TextWrapping.Wrap, FontSize = 17 });
        if (provisional)
            panel.Children.Add(new TextBlock { Text = "ТЕСТОВЫЙ QR — НЕ ПЕЧАТАТЬ. Идентификатор версии ещё не подтверждён; ссылка может измениться.",
                TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 8, 0, 8) });
        var settings = services.InstructionS3();
        FirmwareBinaryQr.Address address;
        try { address = FirmwareBinaryQr.ForVersion(settings, syncId); }
        catch (Exception ex) { panel.Children.Add(new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap }); return; }
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(address.Url, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(data);
        var bitmap = new BitmapImage();
        bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = new MemoryStream(qr.GetGraphic(6)); bitmap.EndInit(); bitmap.Freeze();
        panel.Children.Add(new Image { Source = bitmap, Width = 260, Height = 260, Margin = new Thickness(0, 10, 0, 10) });
        panel.Children.Add(new TextBox { Text = address.Url, IsReadOnly = true, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(_status);
        _status.Text = "Ссылка вычислена. Пока заглушка не размещена, QR может не открываться.";
        var create = new Button { Content = "Разместить заглушку", Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = !provisional, ToolTip = provisional ? "Публикация недоступна до подтверждения версии." : null };
        panel.Children.Add(create);
        create.Click += async (_, _) =>
        {
            create.IsEnabled = false;
            try
            {
                var store = new FirmwareBinaryQrS3Store(settings);
                var result = await FirmwareBinaryQr.EnsurePlaceholderAsync(store, address);
                _status.Text = result switch {
                    FirmwareBinaryQr.Result.Created => "Заглушка размещена по постоянной ссылке.",
                    FirmwareBinaryQr.Result.AlreadyExists => "По ссылке уже есть файл; он не изменён.",
                    _ => "Объект изменился одновременно. Повторите проверку."
                };
            }
            catch (Exception ex) { _status.Text = "Не удалось разместить заглушку: " + ex.Message; }
            finally { create.IsEnabled = true; }
        };
        var sandbox = Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") == "1";
        panel.Children.Add(new TextBlock { Text = sandbox
            ? "В тестовом профиле опубликованный файл обновляется автоматически; выключенная версия заменяется заглушкой, если объект принадлежит этому профилю."
            : "Автоматическая замена заглушки прошивкой доступна пока только в отдельном тестовом профиле.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });
    }

    public static void ShowFor(Window? owner, AppServices services, string syncId, string name, string version, bool provisional = false)
    {
        var window = new FirmwareBinaryQrWindow(services, syncId, name, version, provisional);
        if (owner is not null) window.Owner = owner;
        window.ShowDialog();
    }
}
