using System.Text.RegularExpressions;

namespace AntarusPoFinder.Core.Loader;

/// <summary>ЧИСТКА СООБЩЕНИЙ LOADER ОТ УЧЁТНЫХ ДАННЫХ.
///
/// Памятка разработчика Loader по Automation 2.10.5 (docs/loader-automation-2.10.5.md) требует
/// показывать «только отфильтрованные сообщения без учётных данных»: настройки подключения могут
/// содержать логин и пароль ПЛК открытым текстом, а у сетевого адаптера есть identityToken.
/// Loader способен повторить эти значения в свободном тексте журнала, и оттуда они уехали бы в
/// окно загрузки, в журнал заливки на сервере и в тикет.
///
/// <b>Почему чистим, а не молчим.</b> Напрашивающееся решение — вообще не показывать журнал и
/// причину отказа, раз в них бывает лишнее. Так делать нельзя: наладчик стоит у шкафа, и ровно
/// этот текст — единственное, по чему он понимает, почему заливка не пошла. Выбор между «утечка
/// пароля» и «человек ослеп» ложный: убирать надо значения, а не разговор.
///
/// <b>Что именно убирается.</b> Пары «ключ: значение» и «ключ=значение», где ключ похож на пароль,
/// пользователя, токен или ключ, — вместе со значением до конца строки или до следующего поля.
/// Плюс пароль внутри адреса вида <c>ssh://user:secret@host</c>. Остальное остаётся как есть:
/// список лишних слов пришлось бы пополнять вечно, а переусердствовав, мы вычеркнули бы из
/// сообщения именно ту часть, ради которой его читают.</summary>
public static class LoaderLogSanitizer
{
    public const string Mask = "***";

    // «password=…», «пароль: …», «user name = …», «token: …», «identityToken»: значение берётся
    // до конца строки или до запятой/точки с запятой — Loader пишет поля и так, и так.
    private static readonly Regex KeyValue = new(
        @"(?<key>\b(pass(word)?|pwd|secret|token|identitytoken|api[-_ ]?key|кл[юя]ч|парол[ья])\b\s*[:=]\s*)(?<value>[^,;\r\n]*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex UserValue = new(
        @"(?<key>\b(user(name)?|login|пользовател[ья]|логин)\b\s*[:=]\s*)(?<value>[^\s,;\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // ssh://user:secret@host — пароль стоит между двоеточием и собакой.
    private static readonly Regex UrlCredentials = new(
        @"(?<scheme>[a-z][a-z0-9+.\-]*://)(?<user>[^\s:/@]+):(?<password>[^\s@/]*)@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Вернуть сообщение, пригодное для показа человеку и для журнала операции.</summary>
    public static string Clean(string? message)
    {
        if (string.IsNullOrEmpty(message)) return message ?? "";
        var text = KeyValue.Replace(message, m => m.Groups["key"].Value + Mask);
        text = UserValue.Replace(text, m => m.Groups["key"].Value + Mask);
        text = UrlCredentials.Replace(text, m => m.Groups["scheme"].Value + m.Groups["user"].Value + ":" + Mask + "@");
        return text;
    }
}
