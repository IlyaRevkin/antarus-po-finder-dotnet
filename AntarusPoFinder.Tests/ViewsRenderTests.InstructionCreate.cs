using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Windows.Controls;
using AntarusPoFinder.App;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using AntarusPoFinder.Tests.TestHelpers;
using Xunit;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    [Fact]
    public void Instructions_CreateActionAndFirmwareKindFilterAreVisible()
    {
        Ui.Run(() =>
        {
            using var temp = new TempDb();
            using var db = new Database(temp.Path);
            var cfg = new ConfigService(db);
            var view = new InstructionQueueView(new AppServices(db, cfg, new HierarchyService(db)), new SilentHost());
            var root = Assert.IsType<DockPanel>(view.Content);
            var top = Assert.IsType<StackPanel>(root.Children[0]);
            var createRow = top.Children.OfType<WrapPanel>().Single();
            var create = createRow.Children.OfType<Button>().Single();
            Assert.Equal("Создать инструкцию", create.Content);
            Assert.Contains("выберите", top.Children.OfType<TextBlock>().Skip(1).First().Text, StringComparison.OrdinalIgnoreCase);
            var filter = createRow.Children.OfType<ComboBox>().Single();

            // Две версии с одинаковым состоянием: фильтр должен различать обычную и ОПЦ.
            var rowType = typeof(InstructionQueueView).GetNestedType("Row", BindingFlags.NonPublic)!;
            var listType = typeof(System.Collections.Generic.List<>).MakeGenericType(rowType);
            var rows = (IList)Activator.CreateInstance(listType)!;
            rows.Add(Activator.CreateInstance(rowType, new object[] { new FwVersionRecord { VersionRaw = "обычная", IsOpc = false }, "Нужно написать" })!);
            rows.Add(Activator.CreateInstance(rowType, new object[] { new FwVersionRecord { VersionRaw = "опция", IsOpc = true }, "Нужно написать" })!);
            typeof(InstructionQueueView).GetField("_rows", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, rows);
            var grid = (DataGrid)typeof(InstructionQueueView).GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
            filter.SelectedIndex = 1;
            Assert.Single((IEnumerable)grid.ItemsSource);
            filter.SelectedIndex = 2;
            Assert.Single((IEnumerable)grid.ItemsSource);
            filter.SelectedIndex = 0;
            Assert.Equal(2, ((IEnumerable)grid.ItemsSource).Cast<object>().Count());
            Render(view);
        });
    }
}
