using System;

namespace AntarusPoFinder.Core.Services;

/// <summary>
/// Сколько места можно потратить на одну страницу, чтобы готовый документ уложился в потолок.
///
/// Зачем это вообще. На живой библиотеке прикидка дала почти пять гигабайт, а отдельные документы
/// выходили по сто восемьдесят мегабайт штука. Такое нельзя ни класть на сетевой диск пачкой, ни
/// открывать с телефона у шкафа — а именно ради телефона у шкафа всё и затевалось: QR на наклейке
/// ведёт на инструкцию.
///
/// Поэтому вес документа — не то, что получится, а то, что задано. Инструмент укладывается в
/// потолок, снижая качество и размер картинок, и честно говорит, когда уложиться не вышло.
/// </summary>
public static class InstructionBudget
{
    /// <summary>Потолок на документ по умолчанию. Двадцать пять мегабайт — это уже много для
    /// телефона, но ещё открывается; образец завода на тридцать две страницы весил тринадцать.</summary>
    public const long DefaultMaxBytes = 25L * 1024 * 1024;

    /// <summary>Ниже этого картинка страницы перестаёт быть читаемой схемой и становится пятном.
    /// Упереться в этот предел — повод сказать человеку, что документ не уместился, а не тихо
    /// выдать нечитаемое.</summary>
    public const int FloorPerPage = 60_000;

    /// <summary>База64 прибавляет к весу картинки примерно треть — потолок задаётся для готового
    /// файла, а бюджет считается для картинок ДО кодирования.</summary>
    private const double Base64Growth = 4.0 / 3.0;

    public sealed class Plan
    {
        public required int PerPageBytes { get; init; }
        public required int Width { get; init; }
        /// <summary>Уложиться в потолок не вышло даже на самом низком пределе.</summary>
        public required bool TooBig { get; init; }
    }

    /// <summary>Распределить потолок на страницы.</summary>
    /// <param name="pages">Сколько страниц в документе.</param>
    /// <param name="wantedPerPage">Сколько хотелось бы на страницу (обычное значение инструмента).</param>
    /// <param name="wantedWidth">Желаемая ширина картинки.</param>
    /// <param name="maxBytes">Потолок на готовый документ.</param>
    public static Plan For(int pages, int wantedPerPage, int wantedWidth, long maxBytes)
    {
        if (pages <= 0) return new Plan { PerPageBytes = wantedPerPage, Width = wantedWidth, TooBig = false };

        // На разметку, текстовый слой и скрипт уходит немного, но на длинных таблицах текст
        // ощутим: оставляем десятую часть потолка, чтобы не вылезти ровно на последней странице.
        var forImages = (long)(maxBytes * 0.9 / Base64Growth);
        var share = (int)Math.Min(wantedPerPage, Math.Max(1, forImages / pages));

        if (share >= wantedPerPage)
            return new Plan { PerPageBytes = wantedPerPage, Width = wantedWidth, TooBig = false };

        var tooBig = share < FloorPerPage;
        var perPage = Math.Max(share, FloorPerPage);

        // Ширину снижаем вместе с весом, иначе кодировщик будет давить качество в кашу, сохраняя
        // бессмысленно крупную картинку. Площадь примерно пропорциональна весу, отсюда корень.
        var scale = Math.Sqrt((double)perPage / wantedPerPage);
        var width = Math.Max(900, (int)Math.Round(wantedWidth * scale));

        return new Plan { PerPageBytes = perPage, Width = width, TooBig = tooBig };
    }
}
