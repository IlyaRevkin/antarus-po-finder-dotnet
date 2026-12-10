using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Domain;
using Xunit;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    private static string DescriptionHistory => string.Join("\r\n", Enumerable.Range(1, 150)
        .Select(i => $"Изменение {i}: частота скорректирована после проверки двигателя; сохранена история настройки."));

    private static void ShowDescriptionTestWindow(Window window)
    {
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.Left = -10000;
        window.Show();
        CompleteDescriptionLayout(window);
    }

    private static void CompleteDescriptionLayout(Window window)
    {
        window.UpdateLayout();
        // DataGrid posts ComputeColumnWidths at Render priority. UpdateLayout alone leaves
        // star columns at MinWidth (220, with a 200-wide description) on the first pass.
        // Let that queued calculation run, then lay out the cells at their final width.
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        window.UpdateLayout();
    }

    private static void AssertDescriptionUsesRemainingWidth(DataGrid grid, TextBlock description)
    {
        var viewport = DescriptionVisuals<ScrollViewer>(grid).First();
        var parameter = grid.Columns[2];
        var otherColumns = grid.Columns.Where(c => c.Visibility == Visibility.Visible && c != parameter)
            .Sum(c => c.ActualWidth);
        var diagnostic = $"grid: {grid.ActualWidth}; viewport: {viewport.ViewportWidth}; " +
            $"text: {description.ActualWidth}; columns: {string.Join(", ", grid.Columns.Select(c => $"{c.Header}={c.ActualWidth}/{c.Visibility}"))}";
        Assert.True(description.ActualWidth > 400, diagnostic);
        Assert.True(Math.Abs(parameter.ActualWidth - (viewport.ViewportWidth - otherColumns)) < 2, diagnostic);
        // ParamCellTitle has 10 px margins on each side; the description must fill the cell.
        Assert.True(Math.Abs(description.ActualWidth - (parameter.ActualWidth - 20)) < 2, diagnostic);
        Assert.True(viewport.ScrollableWidth < 2, diagnostic);
    }

    private static void RunDescriptionTest(Action action)
    {
        Ui.Run(() =>
        {
            var before = Application.Current.Windows.Cast<Window>().ToHashSet();
            try { action(); }
            finally
            {
                foreach (var window in Application.Current.Windows.Cast<Window>().Where(w => !before.Contains(w)).ToArray())
                {
                    if (window is ParamTableEditorDialog)
                        ((Button)window.FindName("SaveBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    else window.Close();
                }
            }
        });
    }

    private static IEnumerable<T> DescriptionVisuals<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in DescriptionVisuals<T>(child)) yield return nested;
        }
    }

    private static ParamTableEditorDialog DescriptionEditorWindow(params string[] descriptions) =>
        new(new[] { "Двигатель" }, Array.Empty<ParamTableColumn>(), "Настройки двигателя",
            descriptions.Select((description, i) => new ParamTableRow
            {
                Code = $"P1-0{i}", Title = "Частота", GroupName = "Двигатель", Description = description,
            }));

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public void ParamDescription_EditorRowsGrowAndSelectionStaysReadable(string theme)
    {
        RunDescriptionTest(() =>
        {
            ThemeManager.Apply(theme, ThemeManager.CurrentAccent);
            var window = DescriptionEditorWindow("", "Коротко", string.Join(" ", Enumerable.Repeat("Длинное описание параметра", 40)));
            var grid = (DataGrid)window.FindName("RowsGrid");
            grid.EnableRowVirtualization = false;
            ShowDescriptionTestWindow(window);
            var column = (DataGridTextColumn)window.FindName("DescriptionColumn");
            Assert.True(double.IsNaN(grid.RowHeight));
            Assert.True(column.ActualWidth >= 340);
            var rows = Enumerable.Range(0, 3).Select(i => (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(i)).ToArray();
            Assert.InRange(rows[0].ActualHeight, 30, 55);
            Assert.InRange(rows[1].ActualHeight, 30, 55);
            Assert.True(rows[2].ActualHeight > rows[1].ActualHeight * 2);
            var text = Assert.IsType<TextBlock>(column.GetCellContent(grid.Items[2]));
            Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
            Assert.Equal(TextTrimming.None, text.TextTrimming);
            grid.SelectedIndex = 2;
            window.UpdateLayout();
            Assert.Equal(((SolidColorBrush)window.FindResource("TextOnAccentBrush")).Color,
                ((SolidColorBrush)text.Foreground).Color);
            window.Close();
        });
    }

    [Theory]
    [InlineData("light", false)]
    [InlineData("dark", false)]
    [InlineData("light", true)]
    [InlineData("dark", true)]
    public void ParamDescription_ViewerUsesFullWidthAndCollapsesEmptyDescription(string theme, bool grouped)
    {
        RunDescriptionTest(() =>
        {
            ThemeManager.Apply(theme, ThemeManager.CurrentAccent);
            var window = new ParamTableWindow(Services(), new SilentHost(), "", "", "");
            var grid = (DataGrid)window.FindName("RowsGrid");
            grid.EnableRowVirtualization = false;
            var items = new[]
            {
                new ParamTableWindow.RowVm { Code = "P0", Title = "Частота" },
                new ParamTableWindow.RowVm { Code = "P1", Title = "Частота", Description = "Коротко" },
                new ParamTableWindow.RowVm { Code = "P2", Title = "Частота", Description = string.Join(" ", Enumerable.Repeat("История изменений", 100)) },
            };
            var view = new ListCollectionView(items);
            if (grouped)
            {
                // The production viewer groups rows by section, then applicability block.
                view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ParamTableWindow.RowVm.GroupName)));
                view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ParamTableWindow.RowVm.Block)));
            }
            grid.ItemsSource = view;
            ShowDescriptionTestWindow(window);
            var texts = DescriptionVisuals<TextBlock>(grid).Where(t => t.Name == "DescriptionText").ToArray();
            Assert.Equal(3, texts.Length);
            Assert.Equal(Visibility.Collapsed, texts[0].Visibility);
            var rows = DescriptionVisuals<DataGridRow>(grid).ToArray();
            Assert.Equal(3, rows.Length);
            Assert.InRange(rows[0].ActualHeight, 24, 45);
            Assert.InRange(rows[1].ActualHeight, 30, 65);
            Assert.True(rows[2].ActualHeight > rows[1].ActualHeight);
            AssertDescriptionUsesRemainingWidth(grid, texts[2]);
            Assert.Equal(TextWrapping.Wrap, texts[2].TextWrapping);
            Assert.Equal(TextTrimming.None, texts[2].TextTrimming);
            var initialWidth = texts[2].ActualWidth;
            window.Width = 1400;
            CompleteDescriptionLayout(window);
            AssertDescriptionUsesRemainingWidth(grid, texts[2]);
            Assert.True(texts[2].ActualWidth > initialWidth + 200);
            window.Width = 900;
            CompleteDescriptionLayout(window);
            AssertDescriptionUsesRemainingWidth(grid, texts[2]);
            Assert.True(texts[2].ActualWidth < initialWidth - 200);
            var button = (Button)window.FindName("DescriptionBtn");
            grid.UnselectAll();
            window.UpdateLayout();
            Assert.False(button.IsEnabled);
            grid.SelectedIndex = 2;
            window.UpdateLayout();
            Assert.True(button.IsEnabled);
            Assert.Equal(((SolidColorBrush)window.FindResource("TextOnAccentBrush")).Color,
                ((SolidColorBrush)texts[2].Foreground).Color);
            Exception? error = null;
            window.Dispatcher.BeginInvoke(new Action(() =>
            {
                var expanded = Application.Current.Windows.OfType<ParamDescriptionDialog>().Single(w => w.Owner == window);
                try
                {
                    Assert.Equal(texts[2].Text, expanded.Description);
                    Assert.True(((TextBox)expanded.FindName("DescriptionInput")).IsReadOnly);
                }
                catch (Exception ex) { error = ex; }
                finally { expanded.Close(); }
            }), DispatcherPriority.ApplicationIdle);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Null(error);
            window.Close();
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParamDescription_DialogShowsEntireHistoryWithScrolling(bool isReadOnly)
    {
        RunDescriptionTest(() =>
        {
            var window = new ParamDescriptionDialog("P1 Частота", DescriptionHistory, isReadOnly);
            ShowDescriptionTestWindow(window);
            var text = (TextBox)window.FindName("DescriptionInput");
            Assert.Equal(DescriptionHistory, window.Description);
            Assert.Equal(isReadOnly, text.IsReadOnly);
            Assert.True(text.AcceptsReturn);
            Assert.Equal(0, text.MaxLength);
            Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
            Assert.Equal(ScrollBarVisibility.Auto, text.VerticalScrollBarVisibility);
            var scroll = DescriptionVisuals<ScrollViewer>(text).Single();
            Assert.True(scroll.ExtentHeight > scroll.ViewportHeight);
            text.ScrollToEnd();
            window.UpdateLayout();
            Assert.True(scroll.VerticalOffset > 0);
            Assert.Equal(isReadOnly ? Visibility.Collapsed : Visibility.Visible,
                ((Button)window.FindName("ApplyBtn")).Visibility);
            window.Close();
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParamDescription_ExpandedEditorAppliesOrCancelsAndSavesWholeText(bool apply)
    {
        RunDescriptionTest(() =>
        {
            var window = DescriptionEditorWindow("Прежнее описание");
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.Left = -10000;
            window.Show();
            try
            {
                var grid = (DataGrid)window.FindName("RowsGrid");
                var button = (Button)window.FindName("DescriptionBtn");
                window.UpdateLayout();
                Assert.False(button.IsEnabled);
                grid.SelectedIndex = 0;
                window.UpdateLayout();
                Assert.True(button.IsEnabled);
                // Модальное окно обслуживает тот же диспетчер: вводим историю и нажимаем настоящую кнопку.
                Exception? error = null;
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var expanded = Application.Current.Windows.OfType<ParamDescriptionDialog>().Single(w => w.Owner == window);
                    try
                    {
                        ((TextBox)expanded.FindName("DescriptionInput")).Text = DescriptionHistory;
                        ((Button)expanded.FindName(apply ? "ApplyBtn" : "CancelBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (!apply) expanded.DialogResult = false;
                    }
                    catch (Exception ex) { error = ex; expanded.Close(); }
                }), DispatcherPriority.ApplicationIdle);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Null(error);
                ((Button)window.FindName("SaveBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(window.Outcome);
                Assert.Equal(apply ? DescriptionHistory : "Прежнее описание", Assert.Single(window.ResultRows).Description);
            }
            finally
            {
                // В случае падения проверки закрываем без вопроса о несохранённых изменениях.
                if (window.IsVisible) ((Button)window.FindName("SaveBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
        });
    }

    [Fact]
    public void ParamDescription_InlineEditorAcceptsMultilineAndSavesActiveCell()
    {
        RunDescriptionTest(() =>
        {
            var window = DescriptionEditorWindow("Прежнее описание");
            ShowDescriptionTestWindow(window);
            var grid = (DataGrid)window.FindName("RowsGrid");
            var column = (DataGridTextColumn)window.FindName("DescriptionColumn");
            grid.CurrentCell = new DataGridCellInfo(grid.Items[0], column);
            grid.ScrollIntoView(grid.Items[0], column);
            Assert.True(grid.BeginEdit());
            window.UpdateLayout();
            var input = Assert.IsType<TextBox>(column.GetCellContent(grid.Items[0]));
            Assert.True(input.AcceptsReturn);
            Assert.Equal(TextWrapping.Wrap, input.TextWrapping);
            input.Text = DescriptionHistory;
            ((Button)window.FindName("SaveBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(window.Outcome);
            Assert.Equal(DescriptionHistory, Assert.Single(window.ResultRows).Description);
        });
    }
}
