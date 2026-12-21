using System.Linq;
using System.Windows.Controls;
using AntarusPoFinder.App.Views;
using AntarusPoFinder.Core.Domain;
using Xunit;

namespace AntarusPoFinder.Tests;

public partial class ViewsRenderTests
{
    /// <summary>Решения о судьбе прошивки доступны прямо из очереди модерации. Просьба Ильи
    /// 21.12.2026: «добавь возможность через модерирование прошивки её отключить или откатить или
    /// удалить» — раньше за этими тремя действиями приходилось уходить в Настройки → Прошивки и
    /// искать ту же версию заново.</summary>
    [Fact]
    public void ModerationQueue_OffersDisableRollbackAndDelete() => Ui.Run(() =>
    {
        var view = new NewVersionsView(Services(), new SilentHost());
        var actions = view.RecentGrid.Columns.OfType<DataGridTemplateColumn>()
            .Single(column => Equals(column.Header, "Действия"));
        var panel = (StackPanel)actions.CellTemplate.LoadContent();
        var buttons = panel.Children.OfType<Button>().ToList();
        Assert.Contains(buttons, b => b.Name == "DisableButton");
        Assert.Contains(buttons, b => Equals(b.Content, "Откатить"));
        Assert.Contains(buttons, b => Equals(b.Content, "Удалить"));
        // У каждого из трёх решений о судьбе прошивки есть подсказка: они необратимы по-разному,
        // и чем именно — человек обязан прочитать до нажатия, а не в окне подтверждения.
        // («Открыть» подсказки не имеет и не нуждается в ней — она ничего не меняет.)
        Assert.All(buttons.Where(b => b.Name == "DisableButton" || Equals(b.Content, "Откатить") || Equals(b.Content, "Удалить")),
            b => Assert.NotNull(b.ToolTip));
        // Выпуск и судьба прошивки — разные по смыслу решения, между ними отбивка.
        Assert.Contains(panel.Children.OfType<System.Windows.Controls.Border>(), b => b.Width == 1);
    });

    /// <summary>Объём действия называется ДО нажатия: прошивка на несколько подтипов шкафа лежит в
    /// базе несколькими записями, и узнавать об этом после удаления поздно.</summary>
    [Fact]
    public void FirmwareLifecycle_QuestionNamesHowManyRecordsItTouches()
    {
        Assert.Equal("", FirmwareLifecycleActions.Scope(new[] { new FwVersionRecord { SubtypeName = "КНС" } }));

        var scope = FirmwareLifecycleActions.Scope(new[]
        {
            new FwVersionRecord { SubtypeName = "КНС" },
            new FwVersionRecord { SubtypeName = "ПЖ" },
        });
        Assert.Contains("их 2", scope);
        Assert.Contains("КНС", scope);
        Assert.Contains("ПЖ", scope);
    }
}
