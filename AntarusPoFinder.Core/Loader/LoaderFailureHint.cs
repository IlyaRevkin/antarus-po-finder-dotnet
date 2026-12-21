using System;
using System.Collections.Generic;
using System.Linq;

namespace AntarusPoFinder.Core.Loader;

/// <summary>Подсказки при отказе сборки проекта или подключения к ПЛК.
///
/// <b>Откуда задача.</b> С 21.10.2026 журналы заливок приходят сами (LoaderDiagnostics), и первое,
/// что в них видно, — не окирпичивание, а вот это: наладчик жмёт «Повторить попытку» по пятнадцать
/// раз подряд, иногда по четыре раза за две секунды, и каждый раз получает ОДНУ И ТУ ЖЕ ошибку.
/// Пример живого прогона 22.10.2026, машина NALADKA1: 14 отказов «Активный USB/RNDIS Ethernet
/// адаптер ПЛК не найден» за две минуты, после чего та же прошивка ушла с первого раза — по
/// Ethernet.
///
/// Прежняя подсказка была одна на все случаи («оставьте только шнур загрузки, снимите питание»).
/// Она верная, но не отвечает на вопрос «а что именно сейчас не так», и поэтому читается как общие
/// слова: человек жмёт повтор, ничего не меняя.
///
/// <b>Что делает этот разбор.</b> По тексту отказа Loader определяет, в чём дело, и называет
/// ДЕЙСТВИЕ: переключить подключение, проверить кабель, подать питание. Текст один на всё
/// приложение и проверяется тестами — формулировка здесь часть решения, а не оформление.</summary>
public static class LoaderFailureHint
{
    /// <summary>Сборка PSL бывает и частью заливки. Причина может остаться только в журнале
    /// текущей попытки, если итоговое сообщение Loader содержит лишь общий отказ.</summary>
    public static string? ForProject(string? failure, IEnumerable<string> attemptLog)
    {
        static bool MissingSpeed(string? text) =>
            text?.Contains("serial speed marker not found", StringComparison.OrdinalIgnoreCase) == true;

        if (!MissingSpeed(failure) && !attemptLog.Any(MissingSpeed)) return null;

        return "Loader не смог прочитать скорость портов из PSL и остановил сборку. " +
               "В SMLogix проверьте настройки портов из журнала и попробуйте собрать копию проекта. " +
               "Если ошибка повторится, передайте разработчику Loader журнал и версию SMLogix.";
    }

    /// <summary>Что предложить сделать.</summary>
    public enum Remedy
    {
        /// <summary>Ничего конкретного — общая подсказка про обвязку.</summary>
        None,

        /// <summary>Loader настроен на USB, адаптера ПЛК нет: предложить Ethernet.</summary>
        SwitchToEthernet,

        /// <summary>Loader настроен на Ethernet, ПЛК не отвечает: предложить USB.</summary>
        SwitchToUsb,

        /// <summary>Режим в программе уже выбран правильно, но Loader грузил ДРУГИМ способом: выбор
        /// до него не доехал. Переключать у себя нечего — чинить надо в самом Loader.</summary>
        FixInLoader,
    }

    public sealed record Advice(string Text, Remedy Remedy)
    {
        /// <summary>Есть ли что предложить кнопкой. Пусто — показываем только текст.</summary>
        public bool HasButton => Remedy != Remedy.None;
    }

    /// <summary>Общая подсказка — когда причина не опознана. Остаётся прежней: она не про
    /// конкретную ошибку, а про обвязку, и за год подтвердилась на практике.</summary>
    public const string Generic =
        "Если Loader не увидел ПЛК: оставьте подключённым только шнур загрузки — панель, модем и " +
        "прочие кабели на время заливки лучше отсоединить, — снимите и подайте питание на " +
        "контроллер и повторите. Режим подключения (USB/Ethernet, адрес, адаптер) проверяется в " +
        "«Настройки → Лоадер».";

    /// <summary>Разобрать отказ и сказать, что делать.
    ///
    /// <paramref name="repeatCount"/> — сколько раз подряд пришла ОДНА И ТА ЖЕ ошибка. С третьего
    /// раза текст прямо говорит, что повтор сам по себе ничего не изменит: по журналам именно так
    /// и теряют по две минуты, нажимая кнопку.</summary>
    public static Advice For(string? failure, PlcConnectionMode mode, int repeatCount = 1) =>
        For(failure, LoaderConnectionSettings.Describe(mode, mode), repeatCount);

    /// <summary>ТО ЖЕ, НО СО ЗНАНИЕМ, ЧТО ВЫБРАНО У НАС.
    ///
    /// <b>Повторная жалоба того же наладчика, 24.11.2026.</b> В карточке выбран Ethernet; Loader
    /// пошёл по USB (выбор в его settings.json перенести не удалось) и вернул «Активный USB/RNDIS
    /// Ethernet адаптер ПЛК не найден». Подсказка разбирала ОДИН текст отказа и не смотрела на
    /// выбор вовсе — параметр <c>mode</c> сюда передавался и не использовался ни разу. Поэтому
    /// окно писало «Loader настроен на USB» рядом с выбранным Ethernet (то самое противоречие, из-за
    /// которого переключатель и назвали декоративным) и предлагало кнопку «Переключить на Ethernet»,
    /// которая ставила уже стоящее и запускала ту же заливку заново. По журналу видно, как он нажал
    /// её и получил ровно ту же ошибку через минуту.
    ///
    /// Теперь, если Loader грузил НЕ ТЕМ способом, который выбран, подсказка так и говорит и ведёт
    /// в настройки самого Loader: переключать у себя нечего.</summary>
    public static Advice For(string? failure, LoaderConnectionState state, int repeatCount = 1)
    {
        var text = (failure ?? "").ToLowerInvariant();

        var insist = repeatCount >= 3
            ? "Эта ошибка повторяется подряд — повтор сам по себе её не изменит. "
            : "";

        // USB-режим и нет RNDIS-адаптера: ПЛК не подключён шнуром, не запитан, либо драйвер не
        // поднялся. Самый частый отказ в журналах.
        if (text.Contains("usb") && (text.Contains("rndis") || text.Contains("адаптер")))
            return state.Chosen == PlcConnectionMode.Ethernet
                ? Ignored(insist, PlcConnectionMode.Usb, state)
                : new Advice(
                    insist +
                    "Loader настроен на USB, но сетевой адаптер ПЛК в системе не появился. Проверьте, что " +
                    "шнур загрузки подключён напрямую к контроллеру и на контроллер подано питание: " +
                    "адаптер появляется через несколько секунд после включения. Если ПЛК в щите и до " +
                    "него дотянута сеть — переключитесь на Ethernet.",
                    Remedy.SwitchToEthernet);

        // Ethernet-режим и ПЛК не отвечает (DHCP или стабильный адрес).
        if (text.Contains("dhcp") || text.Contains("ethernet") || text.Contains("не отвеча"))
            return state.Chosen == PlcConnectionMode.Usb
                ? Ignored(insist, PlcConnectionMode.Ethernet, state)
                : new Advice(
                    insist +
                    "Loader настроен на Ethernet, но ПЛК не ответил. Проверьте кабель и питание, а также " +
                    "что выбран тот сетевой адаптер компьютера, в который воткнут шнур. Если контроллер " +
                    "лежит на столе и подключён шнуром загрузки — переключитесь на USB.",
                    Remedy.SwitchToUsb);

        return new Advice(insist + Generic, Remedy.None);
    }

    /// <summary>Выбор не доехал: мы выбрали одно, а Loader грузил другим. Единственное честное
    /// предложение здесь — открыть сам Loader и выбрать режим в нём: своих настроек у нас для этого
    /// больше нет, а предлагать «переключить» то, что и так выбрано, — это и есть декоративная
    /// кнопка, на которую жаловались.</summary>
    private static Advice Ignored(string insist, PlcConnectionMode usedByLoader, LoaderConnectionState state)
    {
        var chosen = LoaderConnectionSettings.ModeCaption(state.Chosen);
        var used = LoaderConnectionSettings.ModeCaption(usedByLoader);
        return new Advice(
            insist +
            $"В программе выбрано подключение {chosen}, но заливку Segnetics Loader повёл по {used} — "
            + "значит, выбор до его собственных настроек не доехал и повтор отсюда ничего не изменит. "
            + $"Откройте Segnetics Loader и выберите {chosen} прямо в нём."
            + (state.TransferProblem is { Length: > 0 } why ? $" Почему не доехал: {why}" : ""),
            Remedy.FixInLoader);
    }

    /// <summary>Подпись кнопки под предложение.</summary>
    public static string ButtonCaption(Remedy remedy) => remedy switch
    {
        Remedy.SwitchToEthernet => "Переключить на Ethernet и повторить",
        Remedy.SwitchToUsb => "Переключить на USB и повторить",
        Remedy.FixInLoader => "Открыть Segnetics Loader",
        _ => "",
    };

    /// <summary>Надо ли по этому предложению открывать сам Loader, а не переключать режим у себя.</summary>
    public static bool OpensLoader(Remedy remedy) => remedy == Remedy.FixInLoader;

    /// <summary>Режим, на который переключаем.</summary>
    public static PlcConnectionMode TargetMode(Remedy remedy) => remedy switch
    {
        Remedy.SwitchToEthernet => PlcConnectionMode.Ethernet,
        Remedy.SwitchToUsb => PlcConnectionMode.Usb,
        // «Чинить в самом Loader» — переключать у себя нечего, и молча поставить USB было бы хуже
        // всего: человек выбрал Ethernet именно потому, что ПЛК в щите.
        _ => PlcConnectionMode.Unspecified,
    };
}
