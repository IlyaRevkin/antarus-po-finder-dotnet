using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.App.Views;

/// <summary>Собирает из заметок к релизу документ, в котором снимки экрана видны картинками,
/// а не строкой «![…](…)» (см. <see cref="ReleaseNotesMarkdown"/>).
///
/// Картинки лежат ассетами того же релиза на GitHub и тянутся по сети. Поэтому загрузка
/// асинхронная (окно не ждёт сеть) и молча переживает недоступность: вместо неподгрузившегося
/// снимка остаётся его подпись — текст заметок человек прочитает и без интернета.</summary>
public static class ReleaseNotesView
{
    public static FlowDocument Build(string? notes)
    {
        var doc = new FlowDocument
        {
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            PagePadding = new Thickness(4),
            TextAlignment = TextAlignment.Left,
        };
        // Цвет берём ссылкой на ресурс, а не разовым поиском в Application: окно живёт в теме, и
        // жёстко подставленная кисть не переехала бы вслед за переключением светлой и тёмной.
        doc.SetResourceReference(FlowDocument.ForegroundProperty, "TextBrush");

        foreach (var block in ReleaseNotesMarkdown.Parse(notes))
        {
            switch (block.Kind)
            {
                case ReleaseNotesBlockKind.Heading:
                    doc.Blocks.Add(new Paragraph(new Run(block.Text))
                    {
                        FontSize = 15,
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, 14, 0, 6),
                    });
                    break;

                case ReleaseNotesBlockKind.Rule:
                    doc.Blocks.Add(new BlockUIContainer(new Separator { Margin = new Thickness(0, 8, 0, 8) }));
                    break;

                case ReleaseNotesBlockKind.Image:
                    doc.Blocks.Add(new BlockUIContainer(ImageBlock(block.Url, block.Text)));
                    break;

                default:
                    doc.Blocks.Add(new Paragraph(new Run(block.Text)) { Margin = new Thickness(0, 0, 0, 8) });
                    break;
            }
        }

        return doc;
    }

    private static UIElement ImageBlock(string url, string caption)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 10) };
        var image = new Image
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(url, UriKind.RelativeOrAbsolute);
            // OnLoad — чтобы файл/поток не держался открытым после загрузки. Отложенную загрузку
            // (DelayCreation) здесь ставить НЕЛЬЗЯ: с ней снимок не появляется вовсе — поймано на
            // первом же собранном окне, картинка осталась пустым местом с одной подписью. Загрузку
            // по сети WPF и так ведёт в фоне и окно ею не держит.
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            image.Source = bitmap;
        }
        catch
        {
            // Битый адрес в заметках — не повод не показать всё остальное.
        }

        panel.Children.Add(image);

        if (!string.IsNullOrWhiteSpace(caption))
        {
            var label = new TextBlock
            {
                Text = caption,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            panel.Children.Add(label);
        }

        return panel;
    }
}
