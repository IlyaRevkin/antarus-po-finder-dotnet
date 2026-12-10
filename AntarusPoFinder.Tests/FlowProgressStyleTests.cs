using System.Globalization;
using System.Xml.Linq;

namespace AntarusPoFinder.Tests;

/// <summary>Проверяем разметку без создания WPF-окон: поток не должен обещать прогресс на пустом
/// участке или обрываться на широкой полосе. Это ограничения шаблона, а не оценка красоты.</summary>
public class FlowProgressStyleTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace W = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static XDocument Load() => XDocument.Load(Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "AntarusPoFinder.App", "Themes", "Styles.xaml")));
    private static XElement Style(XDocument doc) => doc.Descendants(W + "Style")
        .Single(e => (string?)e.Attribute(X + "Key") == "FlowProgressBar");
    private static XElement Named(XElement root, string name) => root.Descendants()
        .Single(e => (string?)e.Attribute(X + "Name") == name);

    [Fact]
    public void Поток_обрезается_по_заполнению_а_не_по_всей_полосе()
    {
        var clip = Named(Style(Load()), "JetsClip");
        Assert.Equal("True", (string?)clip.Attribute("ClipToBounds"));
        Assert.Equal("{Binding ActualWidth, ElementName=PART_Indicator}", (string?)clip.Attribute("Width"));
    }

    [Fact]
    public void Поток_покрывает_любую_ширину_плиткой_без_стрелок()
    {
        var doc = Load();
        var jets = Named(Style(doc), "Jets");
        Assert.Equal(W + "Rectangle", jets.Name);
        Assert.Null(jets.Attribute("Width"));
        Assert.Equal("{DynamicResource FlowWaterBrush}", (string?)jets.Attribute("Fill"));

        var brush = doc.Root!.Elements(W + "DrawingBrush")
            .Single(e => (string?)e.Attribute(X + "Key") == "FlowWaterBrush");
        Assert.Equal("Tile", (string?)brush.Attribute("TileMode"));
        Assert.Equal("Absolute", (string?)brush.Attribute("ViewportUnits"));
        var geometry = brush.Descendants(W + "GeometryDrawing").Single().Attribute("Geometry")!.Value;
        // Каждый штрих — один отрезок. Два соединённых отрезка читались как шеврон.
        foreach (var stroke in geometry.Split('M', StringSplitOptions.RemoveEmptyEntries))
            Assert.Single(stroke.Where(c => c == 'L'));
    }

    [Fact]
    public void Цвета_потока_и_блика_берутся_из_темы()
    {
        var doc = Load();
        var style = Style(doc);
        var brush = doc.Root!.Elements(W + "DrawingBrush")
            .Single(e => (string?)e.Attribute(X + "Key") == "FlowWaterBrush");
        Assert.Equal("{DynamicResource TextOnAccentBrush}",
            (string?)brush.Descendants(W + "Pen").Single().Attribute("Brush"));
        Assert.Equal("{DynamicResource TextOnAccentBrush}", (string?)Named(style, "Gloss").Attribute("Fill"));
        Assert.DoesNotContain(style.DescendantsAndSelf().Attributes(), a => a.Value.StartsWith('#'));
    }

    [Fact]
    public void У_потока_один_цикл_без_паузы_и_обратного_хода()
    {
        var doc = Load();
        var style = Style(doc);
        var animation = Assert.Single(style.Descendants(W + "DoubleAnimation")
            .Where(e => (string?)e.Attribute("Storyboard.TargetName") == "Jets"));
        var storyboard = animation.Parent!;
        Assert.Equal("Forever", (string?)storyboard.Attribute("RepeatBehavior"));
        Assert.Null(storyboard.Attribute("Duration"));
        Assert.Null(storyboard.Attribute("AutoReverse"));
        Assert.Null(animation.Attribute("AutoReverse"));
        var brush = doc.Root!.Elements(W + "DrawingBrush")
            .Single(e => (string?)e.Attribute(X + "Key") == "FlowWaterBrush");
        var tileWidth = double.Parse(brush.Attribute("Viewport")!.Value.Split(',')[2], CultureInfo.InvariantCulture);
        var step = double.Parse(animation.Attribute("To")!.Value, CultureInfo.InvariantCulture)
                 - double.Parse(animation.Attribute("From")!.Value, CultureInfo.InvariantCulture);
        Assert.Equal(tileWidth, step);

        var trigger = animation.Ancestors(W + "Trigger").Single();
        Assert.Equal("IsVisible", (string?)trigger.Attribute("Property"));
        Assert.Equal("True", (string?)trigger.Attribute("Value"));
        var name = animation.Ancestors(W + "BeginStoryboard").Single().Attribute(X + "Name")!.Value;
        Assert.Contains(trigger.Descendants(W + "StopStoryboard"), e => (string?)e.Attribute("BeginStoryboardName") == name);
    }
}
