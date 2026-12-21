using AntarusPoFinder.Core.Loader;
using Xunit;

namespace AntarusPoFinder.Tests;

/// <summary>ПОДСКАЗКА ПРИ ОТКАЗЕ ДОЛЖНА НАЗЫВАТЬ ДЕЙСТВИЕ.
///
/// Заведено по живым журналам заливок, которые пошли приходить 21.10.2026 (LoaderDiagnostics).
/// Первое, что в них видно, — не окирпичивание, а это: машина NALADKA1, 22.10.2026, четырнадцать
/// отказов «Активный USB/RNDIS Ethernet адаптер ПЛК не найден» за две минуты, местами по четыре
/// нажатия за две секунды. Потом та же прошивка ушла с первого раза — по Ethernet.
///
/// То есть человек жал «Повторить», ничего не меняя, потому что подсказка была одна на все случаи и
/// не отвечала на вопрос «что именно сейчас не так». Тексты проверяются тестом, потому что они и
/// есть решение задачи: подсказка, которая не называет действие, не работает.</summary>
public class LoaderFailureHintTests
{
    [Theory]
    [InlineData("if.json generation is unsafe: COM1: serial speed marker not found near offset 138", "")]
    [InlineData("Сборка не удалась", "USB-host: serial speed marker not found near offset 510")]
    public void ProjectHint_RecognizesSpeedFailureInResultOrLog(string failure, string log)
    {
        var hint = LoaderFailureHint.ForProject(failure, [log]);
        Assert.Contains("скорость портов", hint);
        Assert.Contains("SMLogix", hint);
        Assert.Contains("журнал", hint);
    }

    [Fact]
    public void ProjectHint_IgnoresOtherMarkersAndConnectionErrors()
    {
        Assert.Null(LoaderFailureHint.ForProject("USB недоступен", ["unsafe: UTF-16 marker not found"]));
        Assert.Null(LoaderFailureHint.ForProject(null, []));
    }

    [Fact]
    public void Нет_адаптера_USB_предлагает_Ethernet()
    {
        var advice = LoaderFailureHint.For(
            "Не удалось подключиться к ПЛК: Активный USB/RNDIS Ethernet адаптер ПЛК не найден.",
            PlcConnectionMode.Usb);

        Assert.Equal(LoaderFailureHint.Remedy.SwitchToEthernet, advice.Remedy);
        Assert.True(advice.HasButton);
        Assert.Contains("питание", advice.Text);
        Assert.Contains("Ethernet", LoaderFailureHint.ButtonCaption(advice.Remedy));
        Assert.Equal(PlcConnectionMode.Ethernet, LoaderFailureHint.TargetMode(advice.Remedy));
    }

    [Fact]
    public void Молчание_по_Ethernet_предлагает_USB()
    {
        var advice = LoaderFailureHint.For(
            "Не удалось подключиться к ПЛК: DHCP-запрос не получил ответа.",
            PlcConnectionMode.Ethernet);

        Assert.Equal(LoaderFailureHint.Remedy.SwitchToUsb, advice.Remedy);
        Assert.Equal(PlcConnectionMode.Usb, LoaderFailureHint.TargetMode(advice.Remedy));
    }

    /// <summary>С третьего одинакового отказа подряд подсказка говорит прямо, что повтор ничего не
    /// изменит. Именно столько раз подряд её и жмут, судя по журналам.</summary>
    [Fact]
    public void Повтор_одной_ошибки_подряд_называется_своим_именем()
    {
        var once = LoaderFailureHint.For("USB адаптер не найден", PlcConnectionMode.Usb, repeatCount: 1);
        var again = LoaderFailureHint.For("USB адаптер не найден", PlcConnectionMode.Usb, repeatCount: 3);

        Assert.DoesNotContain("повторяется подряд", once.Text);
        Assert.Contains("повторяется подряд", again.Text);
    }

    /// <summary>Незнакомый отказ не остаётся без слов: общая подсказка про обвязку проверена
    /// практикой и остаётся на месте.</summary>
    [Fact]
    public void Незнакомая_ошибка_получает_общую_подсказку()
    {
        var advice = LoaderFailureHint.For("Что-то пошло не так внутри Loader", PlcConnectionMode.Usb);

        Assert.Equal(LoaderFailureHint.Remedy.None, advice.Remedy);
        Assert.False(advice.HasButton);
        Assert.Contains("шнур загрузки", advice.Text);
    }

    /// <summary>Пустой текст отказа — тоже случай: Loader мог упасть без сообщения, и подсказка
    /// обязана остаться осмысленной.</summary>
    [Fact]
    public void Пустой_отказ_не_ломает_подсказку()
    {
        var advice = LoaderFailureHint.For(null, PlcConnectionMode.Usb);

        Assert.False(string.IsNullOrWhiteSpace(advice.Text));
    }

    // ── 24.11.2026: тот же наладчик, та же жалоба ───────────────────────────────────────────
    //
    // В карточке выбран Ethernet. Loader пошёл по USB (перенести выбор в его settings.json не
    // удалось) и вернул «Активный USB/RNDIS Ethernet адаптер ПЛК не найден». Подсказка разбирала
    // только текст отказа — параметр «что выбрано» ей передавали и ни разу не использовали, — и
    // потому писала «Loader настроен на USB» рядом с выбранным Ethernet и предлагала кнопку
    // «Переключить на Ethernet». По журналу видно, чем это кончилось: он нажал её в 13:33:45 и
    // через секунду получил ту же самую ошибку.

    /// <summary>Выбран Ethernet, а грузил Loader по USB — подсказка обязана назвать это своим
    /// именем и НЕ предлагать переключить то, что уже выбрано.</summary>
    [Fact]
    public void Выбран_Ethernet_а_Loader_пошёл_по_USB_зовёт_в_сам_Loader()
    {
        var state = LoaderConnectionSettings
            .Describe(PlcConnectionMode.Ethernet, PlcConnectionMode.Unspecified)
            with { TransferProblem = "в settings.json самого Loader нет поля режима подключения." };

        var advice = LoaderFailureHint.For(
            "Не удалось подключиться к ПЛК: Активный USB/RNDIS Ethernet адаптер ПЛК не найден.", state);

        Assert.Equal(LoaderFailureHint.Remedy.FixInLoader, advice.Remedy);
        Assert.True(LoaderFailureHint.OpensLoader(advice.Remedy));
        Assert.DoesNotContain("Loader настроен на USB", advice.Text);
        Assert.Contains("выбор до его собственных настроек не доехал", advice.Text);
        Assert.Contains("поля режима подключения", advice.Text);
        Assert.Contains("Loader", LoaderFailureHint.ButtonCaption(advice.Remedy));
        // Переключать у себя нечего: молча поставить USB было бы прямым вредом — ПЛК в щите.
        Assert.Equal(PlcConnectionMode.Unspecified, LoaderFailureHint.TargetMode(advice.Remedy));
    }

    /// <summary>Зеркальный случай: выбран USB, а Loader молчал по Ethernet.</summary>
    [Fact]
    public void Выбран_USB_а_Loader_пошёл_по_Ethernet_зовёт_в_сам_Loader()
    {
        var state = LoaderConnectionSettings.Describe(PlcConnectionMode.Usb, PlcConnectionMode.Ethernet);

        var advice = LoaderFailureHint.For("Не удалось подключиться к ПЛК: DHCP-запрос не получил ответа.", state);

        Assert.Equal(LoaderFailureHint.Remedy.FixInLoader, advice.Remedy);
        Assert.Contains("USB", advice.Text);
    }

    /// <summary>А когда выбор действительно доехал, подсказка остаётся прежней и по-прежнему
    /// предлагает сменить способ: это рабочий совет, и ломать его разбором выбора нельзя.</summary>
    [Fact]
    public void Когда_выбор_доехал_подсказка_остаётся_прежней()
    {
        var state = LoaderConnectionSettings.Describe(PlcConnectionMode.Ethernet, PlcConnectionMode.Ethernet);

        var advice = LoaderFailureHint.For("Не удалось подключиться к ПЛК: DHCP-запрос не получил ответа.", state);

        Assert.Equal(LoaderFailureHint.Remedy.SwitchToUsb, advice.Remedy);
        Assert.Contains("Loader настроен на Ethernet", advice.Text);
    }

    /// <summary>«Как в Loader» — выбора у нас не сделано, спорить не с чем: обычная подсказка.</summary>
    [Fact]
    public void Без_выбора_подсказка_прежняя()
    {
        var state = LoaderConnectionSettings.Describe(PlcConnectionMode.Unspecified, PlcConnectionMode.Usb);

        var advice = LoaderFailureHint.For("Активный USB/RNDIS Ethernet адаптер ПЛК не найден.", state);

        Assert.Equal(LoaderFailureHint.Remedy.SwitchToEthernet, advice.Remedy);
    }
}
