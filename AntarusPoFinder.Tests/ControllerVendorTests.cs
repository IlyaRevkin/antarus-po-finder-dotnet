using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Tests;

public class ControllerVendorTests
{
    [Theory]
    [InlineData("SMH4", "Segnetics")]
    [InlineData("SMH5", "Segnetics")]
    [InlineData("PIXEL", "Segnetics")]
    [InlineData("PIXEL2", "Segnetics")]
    [InlineData("ОВЕН", "ОВЕН")]
    [InlineData("ОВЕН ПЛК210", "ОВЕН")]
    [InlineData("ОВЕН ПР103", "ОВЕН")]
    [InlineData("ОВЕН ПР200", "ОВЕН")]
    [InlineData("SIEMENS", "Siemens")]
    [InlineData("KINCO", "KINCO")]
    [InlineData("Schneider", "Schneider Electric")]
    [InlineData("Systeme", "Systeme Electric")]
    [InlineData("КРУГ", "КРУГ")]
    [InlineData("MS4D", "MS4D")]
    [InlineData("MATRIX 13-20-70-4", "Matrix")]
    public void Производитель_узнаётся_по_имени(string controller, string vendor)
        => Assert.Equal(vendor, ControllerVendor.Of(controller));

    [Fact]
    public void ПЛК110_без_слова_ОВЕН_всё_равно_ОВЕН()
    {
        // Ровно та запись, из-за которой ОВЕНы стояли в списке вразнобой: марки в названии нет,
        // и рядом со своими он не оказывался.
        Assert.Equal("ОВЕН", ControllerVendor.Of("ПЛК110-60 v2"));
    }

    [Fact]
    public void Незнакомое_имя_не_приписывается_наугад()
    {
        Assert.Equal(ControllerVendor.Unknown, ControllerVendor.Of("Неведомый ПЛК"));
        Assert.Equal(ControllerVendor.Unknown, ControllerVendor.Of(""));
        Assert.Equal(ControllerVendor.Unknown, ControllerVendor.Of(null));
    }

    [Fact]
    public void Регистр_и_ё_не_мешают()
    {
        Assert.Equal("ОВЕН", ControllerVendor.Of("овен плк210"));
        Assert.Equal("Segnetics", ControllerVendor.Of("smh4"));
    }

    [Theory]
    [InlineData("ОВЕН ПЛК210", "ПЛК210")]
    [InlineData("ОВЕН ПР103", "ПР103")]
    [InlineData("SMH4", "SMH4")]
    [InlineData("ПЛК110-60 v2", "ПЛК110-60 v2")]
    public void Внутри_группы_имя_не_повторяет_производителя(string controller, string expected)
        => Assert.Equal(expected, ControllerVendor.ShortName(controller));

    [Fact]
    public void ОВЕН_без_модели_так_и_подписан()
    {
        // Иначе строка «ОВЕН» под заголовком «ОВЕН» читается как опечатка, а это на самом деле
        // «модель не проставили» — там лежат версии 2.1.8001.*.
        Assert.Equal("ОВЕН · модель не указана", ControllerVendor.ShortName("ОВЕН"));
    }

    [Fact]
    public void Группировка_ставит_Segnetics_первым_а_прочих_последними()
    {
        var controllers = new[] { "Неведомый", "ОВЕН ПЛК210", "SMH4", "SIEMENS", "SMH5" };

        var groups = ControllerVendor.Group(controllers, c => c);

        Assert.Equal(new[] { "Segnetics", "ОВЕН", "Siemens", ControllerVendor.Unknown },
            groups.Select(g => g.Vendor).ToArray());
        Assert.Equal(new[] { "SMH4", "SMH5" }, groups[0].Items.ToArray());
    }

    [Fact]
    public void Группировка_сохраняет_порядок_внутри_группы()
    {
        var controllers = new[] { "ОВЕН ПР200", "ОВЕН ПЛК210", "ПЛК110-60 v2" };

        var group = Assert.Single(ControllerVendor.Group(controllers, c => c));

        Assert.Equal("ОВЕН", group.Vendor);
        Assert.Equal(controllers, group.Items.ToArray());
    }

    [Fact]
    public void Все_известные_производители_перечислены_в_порядке_показа()
    {
        string[] controllers =
        [
            "SMH4", "ОВЕН ПЛК210", "SIEMENS", "KINCO", "Schneider", "Systeme",
            "КРУГ", "MS4D", "MATRIX 13-20-70-4", "Неведомый",
        ];

        foreach (var controller in controllers)
            Assert.Contains(ControllerVendor.Of(controller), ControllerVendor.Order);
    }
}
