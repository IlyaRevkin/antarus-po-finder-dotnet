using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;

namespace AntarusPoFinder.Core.Data;

/// <summary>Условия, которыми оператор сужает выдачу поиска, — панель «Фильтры» в поиске. Каждое
/// поле null/пустое означает «не фильтровать по нему». Считаются ДО подсчёта очков: фильтр — это
/// «показывай только такое», а не «подними повыше».</summary>
public record FirmwareSearchFilters
{
    public int? GroupId { get; init; }
    public int? SubtypeId { get; init; }
    public int? ControllerId { get; init; }
    public string? LaunchType { get; init; }

    /// <summary>Показывать ли сборки под конкретный шкаф (ОПЦ).
    ///
    /// Зачем отдельный фильтр, если ОПЦ и так видны значком. У ходовых подтипов ОПЦ-сборок десятки:
    /// на запрос «ПЖ 2.0» выдача — три обычные версии и сорок с лишним ОПЦ следом. Обычная версия в
    /// таком списке не «не нашлась», а утонула, и человек читает это как «прошивка пропала»
    /// (жалоба Ильи 28.12.2026). Обратное тоже нужно: когда едешь на конкретный шкаф, общие версии
    /// только мешают.
    ///
    /// <c>null</c> — показывать и те и другие, как было всегда.</summary>
    public bool? Opc { get; init; }

    // Расширяет выдачу, но сам по себе не задаёт запрос.
    public bool ShowRolledBack { get; init; }

    public static readonly FirmwareSearchFilters None = new();

    public bool IsEmpty =>
        GroupId is null && SubtypeId is null && ControllerId is null &&
        Opc is null && string.IsNullOrWhiteSpace(LaunchType);
}

/// <summary>Строка выдачи вместе с тем, чем она заслужила своё место: очки релевантности, сколько
/// раз ИМЕННО эту версию выбирали по такому же запросу (UsageCount — авто-счётчик открытий) и ручной
/// вес под этот запрос (Weight), проставленный оператором осознанно. И то, и другое — из
/// Database.FwUsage.cs; в Rank они входят по-разному (счётчик через порог и множитель, вес
/// напрямую).</summary>
/// <summary><paramref name="MatchedTokens"/> — сколько РАЗНЫХ слов запроса совпало с этой версией
/// в обычном поиске (см. SearchByKeywords). Нужно выдаче, чтобы отделить «совпало всё, что ввели»
/// от «совпало только одно общее слово» и убрать вторые под «Показать ещё». В точном поиске и в
/// пустом запросе с фильтрами число одинаково у всех строк — там сворачивать нечего.</summary>
public record ScoredFwVersion(FwVersionRecord Row, int Score, int UsageCount, int Weight = 0, int MatchedTokens = 0)
{
    public VersionLookup? NumberMatch { get; init; }
    public IReadOnlyList<FwVersionRecord> ModerationVersions { get; init; } = Array.Empty<FwVersionRecord>();
}

public record VersionLookup(string Status, string? CurrentVersion, bool ReferenceOnly);

public partial class Database
{
    private static readonly Regex WordSplitter = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);

    /// <summary>True if <paramref name="token"/> occurs in <paramref name="field"/> — either as a
    /// substring (default) or as a whole word delimited by non-letter/digit characters
    /// (<paramref name="exactWord"/>), which is what lets a query for "ПЧ" avoid also matching "КПЧ".</summary>
    private static bool TokenMatches(string token, string? field, bool exactWord)
    {
        if (string.IsNullOrEmpty(field)) return false;
        var f = field.ToUpperInvariant();
        if (!exactWord) return f.Contains(token, StringComparison.Ordinal);
        return WordSplitter.Split(f).Any(w => w == token);
    }

    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.Compiled);

    /// <summary>Схлопывает пробелы, обрезает края, поднимает регистр — но НАМЕРЕННО не трогает
    /// дефисы, точки и прочие разделители. В точном (позиционном) поиске «НГР-2.0» и «НГР 2.0» —
    /// разные запросы: оператор так и просил — если вместо точки поставить пробел, это уже другое
    /// совпадение.</summary>
    private static string CollapseForOrdered(string? s) =>
        WhitespaceRun.Replace(s ?? "", " ").Trim().ToUpperInvariant();

    /// <summary>Точное (позиционное) совпадение: <paramref name="phraseUpper"/> встречается в
    /// <paramref name="haystackUpper"/> как непрерывная подстрока, начинающаяся НА ГРАНИЦЕ СЛОВА —
    /// в начале строки или сразу после разделителя (не буквы и не цифры). Отсюда два свойства,
    /// которые и просил наладчик: «НГР-2» находит «НГР-2.0 SMH5» (запрос — префикс от начала слова,
    /// разделители и порядок совпадают), но «ПЧ» не всплывает внутри «КПЧ» (там совпадение началось
    /// бы в середине слова).</summary>
    private static bool OrderedContains(string phraseUpper, string haystackUpper)
    {
        if (phraseUpper.Length == 0 || haystackUpper.Length == 0) return false;
        var idx = 0;
        while ((idx = haystackUpper.IndexOf(phraseUpper, idx, StringComparison.Ordinal)) >= 0)
        {
            if (idx == 0 || !char.IsLetterOrDigit(haystackUpper[idx - 1])) return true;
            idx++;
        }
        return false;
    }

    // ── Индекс поиска ─────────────────────────────────────────────────────────
    // Раньше КАЖДЫЙ поиск заново вычитывал все fw_versions с тремя JOIN'ами и только потом считал
    // очки в памяти. На каждое нажатие «Найти», на каждое переключение режима, на каждый молчаливый
    // повтор запроса (возврат на вкладку, тик синхронизации, закрытие диалога тегов) — полный
    // проход по таблице на потоке интерфейса. Теперь снимок читается один раз и переиспользуется,
    // пока данные не поменялись: ревизия поднимается на любой записи, которая трогает fw_versions
    // или справочники (см. BumpDataRevisionIfNeeded) — то есть про инвалидацию нельзя забыть,
    // добавив новый метод записи.

    private List<FwVersionRecord>? _searchIndex;
    private int _searchIndexRevision = -1;
    private int _dataRevision;

    private string SearchRowsSql(string condition) => $"""
        SELECT fv.*,
               fv.id IN (SELECT fv.id {UnreleasedFromWhere()}) AS is_on_moderation,
               es.group_id     AS group_id,
               eg.name         AS group_name,
               es.name         AS subtype_name,
               es.hidden       AS subtype_hidden,
               es.folder_name  AS subtype_folder,
               cm.name         AS ctrl_name
        FROM fw_versions fv
        JOIN equipment_subtypes es ON fv.subtype_id  = es.id
        JOIN equipment_groups   eg ON es.group_id    = eg.id
        JOIN controller_models  cm ON fv.controller_id = cm.id
        WHERE ({condition})
              {SandboxSearchRestriction()}
        ORDER BY fv.id DESC
        """;

    // В изолированной копии непроверенная линия и выключенная текущая версия не должны
    // превращаться в выдачу предыдущей версии. Основную БД это условие не меняет.
    private static string SandboxSearchRestriction() =>
        Environment.GetEnvironmentVariable("ANTARUS_FIRMWARE_TEST_SANDBOX") != "1" ? "" : """
        AND NOT EXISTS (SELECT 1 FROM sandbox_suppressed_lines u
            WHERE u.subtype_id=fv.subtype_id AND u.controller_id=fv.controller_id AND u.hw_version=fv.hw_version
              AND u.sw_version>=fv.sw_version AND u.is_opc=fv.is_opc
              AND u.request_num=IFNULL(fv.request_num,'') COLLATE NOCASE
              AND u.cabinet_sn=IFNULL(fv.cabinet_sn,'') COLLATE NOCASE
              AND (u.execution IS NULL OR u.execution=IFNULL(fv.execution,'') COLLATE NOCASE)
              AND (u.config_name IS NULL OR u.config_name=IFNULL(fv.config_name,'') COLLATE NOCASE))
        AND NOT EXISTS (
            SELECT 1 FROM fw_versions d
            WHERE d.subtype_id=fv.subtype_id AND d.controller_id=fv.controller_id AND d.hw_version=fv.hw_version
              AND IFNULL(d.execution,'')=IFNULL(fv.execution,'') AND IFNULL(d.config_name,'')=IFNULL(fv.config_name,'') AND d.is_opc=fv.is_opc
              AND IFNULL(d.request_num,'')=IFNULL(fv.request_num,'') AND IFNULL(d.cabinet_sn,'')=IFNULL(fv.cabinet_sn,'')
              AND d.archived=0 AND d.status='disabled' AND IFNULL(d.deleted_at,'')=''
              AND (d.manual_current=1 OR (
                  NOT EXISTS (SELECT 1 FROM fw_versions m WHERE m.subtype_id=d.subtype_id AND m.controller_id=d.controller_id
                      AND m.hw_version=d.hw_version AND IFNULL(m.execution,'')=IFNULL(d.execution,'') AND IFNULL(m.config_name,'')=IFNULL(d.config_name,'') AND m.is_opc=d.is_opc
                      AND IFNULL(m.request_num,'')=IFNULL(d.request_num,'') AND IFNULL(m.cabinet_sn,'')=IFNULL(d.cabinet_sn,'')
                      AND m.archived=0 AND IFNULL(m.deleted_at,'')='' AND IFNULL(m.status,'active')!='rolled_back' AND m.manual_current=1)
                  AND NOT EXISTS (SELECT 1 FROM fw_versions n WHERE n.subtype_id=d.subtype_id AND n.controller_id=d.controller_id
                      AND n.hw_version=d.hw_version AND IFNULL(n.execution,'')=IFNULL(d.execution,'') AND IFNULL(n.config_name,'')=IFNULL(d.config_name,'') AND n.is_opc=d.is_opc
                      AND IFNULL(n.request_num,'')=IFNULL(d.request_num,'') AND IFNULL(n.cabinet_sn,'')=IFNULL(d.cabinet_sn,'')
                      AND n.archived=0 AND IFNULL(n.deleted_at,'')='' AND IFNULL(n.status,'active')!='rolled_back'
                      AND (n.sw_version>d.sw_version OR (n.sw_version=d.sw_version AND n.dt_str>d.dt_str)))
              ))
        )
        """;

    /// <summary>Таблицы, изменение которых видно поиску. Проверка по тексту запроса — намеренно
    /// грубая: лишний пересбор снимка стоит одного SELECT'а, а пропущенный означал бы выдачу,
    /// которая молча отстаёт от базы.</summary>
    private static readonly string[] SearchAffectingTables =
        { "fw_versions", "equipment_subtypes", "equipment_groups", "controller_models", "fw_attachments" };

    private void BumpDataRevisionIfNeeded(string sql)
    {
        foreach (var table in SearchAffectingTables)
            if (sql.Contains(table, StringComparison.OrdinalIgnoreCase))
            {
                _dataRevision++;
                return;
            }
    }

    private List<FwVersionRecord> ReadSearchRows(string condition, Action<Microsoft.Data.Sqlite.SqliteCommand>? bind = null)
    {
        var rows = new List<FwVersionRecord>();
        // Тот же отбор, что у страницы модерации и её счётчика; вычисляется один раз на снимок,
        // до фильтров поиска, без отдельного запроса на каждую карточку.
        using (var reader = ExecuteReader(SearchRowsSql(condition), bind))
        {
            while (reader.Read())
            {
                var rec = ReadFwVersion(reader);
                rec.IsOnModeration = GetBool(reader, "is_on_moderation");
                rec.GroupId = GetInt(reader, "group_id");
                rec.GroupName = GetString(reader, "group_name");
                rec.SubtypeHidden = GetBool(reader, "subtype_hidden");
                rec.SubtypeName = GetString(reader, "subtype_name");
                rec.SubtypeFolder = GetString(reader, "subtype_folder");
                rec.CtrlName = GetString(reader, "ctrl_name");
                rows.Add(rec);
            }
        }
        return rows;
    }

    private List<FwVersionRecord> SearchIndex()
    {
        if (_searchIndex is not null && _searchIndexRevision == _dataRevision) return _searchIndex;

        var rows = ReadSearchRows($"""
            fv.archived = 0 AND (fv.status IS NULL OR fv.status IN ('active', '{FwStatus.RolledBack}'))
            AND {NotDeleted("fv")}
            """);

        // Доп. материалы — отдельным чтением, а не JOIN'ом к запросу выше: вложений у версии может
        // быть сколько угодно, и JOIN размножил бы строки прошивок. Одно чтение на пересборку снимка,
        // а не по запросу на карточку (см. GetFwAttachmentSearchText).
        var attachments = GetFwAttachmentSearchText();
        if (attachments.Count > 0)
            foreach (var rec in rows)
                if (rec.Id is int id && attachments.TryGetValue(id, out var text))
                    rec.AttachmentsText = text;

        _searchIndex = rows;
        _searchIndexRevision = _dataRevision;
        return rows;
    }

    // ── Поиск ─────────────────────────────────────────────────────────────────

    private List<ScoredFwVersion> SearchByNumber(FwVersionNumber number, string usageQueryKey)
    {
        // Индекс общей выдачи намеренно не содержит архив и выключенные версии.
        // Отказ в релизе тоже ставит deleted_at, но это решение модерации нужно видеть.
        // Граница после номера нужна, чтобы 0005 не совпала с 00050.
        var matches = ReadSearchRows($"""
            ({NotDeleted("fv")} OR fv.status = '{ReleaseRejectedStatus}')
            AND (fv.version_raw = @raw COLLATE NOCASE
                OR substr(fv.version_raw, 1, length(@raw) + 1) = (@raw || '_') COLLATE NOCASE
                OR (@dated = 0 AND substr(fv.version_raw, 1, length(@raw) + 1) = (@raw || '.') COLLATE NOCASE))
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@raw", number.Raw);
            cmd.Parameters.AddWithValue("@dated", number.DtStr.Length > 0);
        });
        var exact = matches.Where(r => string.Equals(r.VersionRaw, number.Raw, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) matches = exact;
        else matches.RemoveAll(r => r.VersionRaw[number.Raw.Length] == '.'
            && !Regex.IsMatch(r.VersionRaw[number.Raw.Length..], @"^\.\d{8}_\d{4}(_|$)"));

        var trace = LastSearchTrace = new SearchTrace
        {
            Mode = "номер версии", QueryWords = 1, IndexRows = matches.Count,
            PassedFilters = matches.Count, PassedWords = matches.Count, MatchedQuery = matches.Count,
        };
        if (matches.Count == 0) return Shown(trace, new());

        var usage = string.IsNullOrEmpty(usageQueryKey)
            ? new Dictionary<int, (int Uses, int Weight)>()
            : GetFwUsageForQuery(usageQueryKey);
        var results = new List<ScoredFwVersion>();
        foreach (var row in matches)
        {
            // Сравниваем со всей выпущенной веткой до текстовых фильтров. ОПЦ привязана
            // к одному шкафу, подменять её серийной прошивкой нельзя.
            var execution = FwExecution.Normalize(row.Execution);
            var branch = SearchIndex().Where(r => r.Released && !FwStatus.IsHidden(r.Status)
                && r.SubtypeId == row.SubtypeId && r.ControllerId == row.ControllerId
                && r.HwVersion == row.HwVersion && FwExecution.Normalize(r.Execution) == execution
                && (row.IsOpc ? r.Id == row.Id : !r.IsOpc))
                .Select(r => new ScoredFwVersion(r, 0, 0)).ToList();
            var current = Deduplicate(branch, 1, 1).FirstOrDefault()?.Row;
            var status = row.Status == ReleaseRejectedStatus ? "Отказано в релизе"
                : FwStatus.IsRolledBack(row.Status) ? FwHistoryStatus.RolledBack
                : FwStatus.IsDisabled(row.Status) ? FwHistoryStatus.Disabled
                : row.Archived ? "Архив"
                : row.IsOnModeration ? "На модерации"
                : !row.Released || FwStatus.Normalize(row.Status) != FwStatus.Active ? "Снята"
                : current?.VersionRaw == row.VersionRaw ? FwHistoryStatus.Current
                : FwHistoryStatus.Superseded;
            results.Add(new ScoredFwVersion(row, 1, UsesOf(row, usage), WeightOf(row, usage), 1)
            {
                NumberMatch = new VersionLookup(status, current?.VersionRaw,
                    row.Archived || !row.Released || FwStatus.Normalize(row.Status) != FwStatus.Active),
            });
        }
        return Shown(trace, results);
    }

    /// <summary>Return the highest-scoring fw_version per (subtype_id, controller_id) whose group/
    /// subtype/controller/tag fields contain the query tokens (each query token is matched AGAINST
    /// the field — not the other way around — so a short query like "pixel" finds "pixel2").</summary>
    public List<FwVersionRecord> SearchFwVersionsByTokens(IReadOnlyList<string> tokens, bool exactWord = false) =>
        SearchFwVersions(tokens, exactWord).Select(x => x.Row).ToList();

    /// <summary>Полный вариант с фильтрами и счётчиком выбора. <paramref name="usageQueryKey"/> —
    /// нормализованный запрос, по которому смотрится статистика «что по такому запросу обычно
    /// ставят» (см. Database.FwUsage.cs); пустой — статистика не учитывается.
    /// <paramref name="usageThreshold"/> — сколько раз версию должны выбрать по этому запросу,
    /// прежде чем накопленная частота начнёт двигать выдачу (см. EffectiveUsage/Rank ниже и
    /// ConfigService.FwUsageThreshold); 1 по умолчанию — единственный выбор уже учитывается, ровно
    /// как было до появления настраиваемого порога.
    /// <paramref name="usageMultiplier"/> — на сколько умножать вклад счётчика открытий в ранг (см.
    /// Rank/ConfigService.FwUsageMultiplier); 1 по умолчанию — прежнее поведение. Ручной вес
    /// (Weight) множитель НЕ трогает: он и так задаётся оператором в тех же «баллах», что и потолок
    /// авто-вклада, и складывается напрямую.</summary>
    /// <paramref name="showAllVersions"/> — не схлопывать выдачу вовсе: показать КАЖДУЮ подходящую
    /// версию отдельной строкой (тикет «чекбокс отображения всего имеющегося в поиске»: модератору
    /// надо видеть, что есть и что надо подгрузить). По умолчанию выключено — схлопывание придумано
    /// ради наладчика, которому нужна одна актуальная прошивка, а не вся история.
    /// <param name="ignoreOnDemandWords">Не применять правило «слова по запросу» — то, что делает
    /// подсказка «скрыто N версий по слову „Рх“ — показать» (см. SearchView). От
    /// <paramref name="showAllVersions"/> отличается тем, что НЕ отменяет схлопывание: человек
    /// просил показать спрятанное словом, а не всю историю версий заодно. Спрятанные строки при
    /// этом всё равно отмечаются в трассе (<see cref="LastSearchTrace"/>) — иначе подсказка,
    /// однажды нажатая, исчезала бы вместе с объяснением, почему она была нужна.</param>
    public List<ScoredFwVersion> SearchFwVersions(IReadOnlyList<string> tokens, bool exactWord = false,
        FirmwareSearchFilters? filters = null, string usageQueryKey = "", string phrase = "", int usageThreshold = 1,
        double usageMultiplier = 1, bool showAllVersions = false, bool ignoreOnDemandWords = false)
    {
        filters ??= FirmwareSearchFilters.None;

        // Слова-исключения (см. FwOnDemandTerms и Database.SearchWords.cs): прошивка, у которой в
        // описании встретилось такое слово, показывается, только если это слово есть и в запросе.
        // Отсеивается ДО всего остального — ни в счёт совпадений, ни в схлопывание такая строка
        // попадать не должна, иначе спрятанная могла бы вытеснить показанную.
        //
        // Галка «показывать все версии» снимает и это: она для того и заведена, чтобы посмотреть
        // всё, что есть, — и прятать от неё что-то значило бы соврать её названием.
        //
        // Сверяемся с ЦЕЛОЙ фразой запроса, а не с разобранными словами: «Рх» в
        // «НГР-ПП-2-(2.5-4А)-Рх» не отдельное слово, разделителем там дефис.
        var askedText = string.IsNullOrWhiteSpace(phrase) ? string.Join(" ", tokens) : phrase;
        // Номер с наклейки должен найти саму сборку, даже если обычная выдача
        // скрывает её подтип или объединяет модерацию с выпущенной версией.
        if (FwVersionNumber.Parse(askedText) is { } number)
            return SearchByNumber(number, usageQueryKey);

        // Слова-исключения действуют ТОЛЬКО на текстовый запрос. Пустой запрос — это либо «покажи
        // всё по фильтрам», либо галка «показывать все версии», и в обоих случаях человек прямо
        // просит показать имеющееся: прятать от него что-то значило бы не ответить на заданный
        // вопрос. Раньше при пустом запросе пряталось всё, у чего слово нашлось, — и отбор по одним
        // фильтрам мог не найти вообще ничего. Ровно жалоба: «прошивка не ищется, когда я ничего не
        // ввёл и только указываю фильтры».
        var textAsked = !string.IsNullOrWhiteSpace(askedText);
        var onDemandWords = showAllVersions || !textAsked ? new List<string>() : GetOnDemandWords();

        // Трасса заводится ДО первого отсева и доживает до возврата: по ней потом и видно, на каком
        // шаге строка выпала (см. SearchTrace). Пишется всегда — она стоит нескольких счётчиков, —
        // а вот уезжает наружу далеко не всякая (см. SearchTraceDrop.Interesting).
        var trace = new SearchTrace
        {
            Mode = !textAsked ? "пустой запрос" : exactWord ? "точный" : "обычный",
            QueryWords = tokens.Count(t => !string.IsNullOrWhiteSpace(t)),
            Filtered = !filters.IsEmpty,
            ShowAllVersions = showAllVersions,
            OnDemandWords = onDemandWords.Count,
        };
        LastSearchTrace = trace;

        var askedName = CollapseForOrdered(askedText);
        var index = SearchIndex();
        trace.IndexRows = index.Count;

        var rows = new List<FwVersionRecord>();
        foreach (var r in index)
        {
            if (!PassesFilters(r, filters)) continue;
            if (r.SubtypeHidden && filters.SubtypeId != r.SubtypeId &&
                !NamesSubtype(askedName, r.SubtypeName)) continue;
            // По полному номеру ищут конкретную версию, в том числе после отката.
            if (FwStatus.IsRolledBack(r.Status) && !filters.ShowRolledBack &&
                !(textAsked && string.Equals(askedText.Trim(), r.VersionRaw, StringComparison.OrdinalIgnoreCase))) continue;
            trace.PassedFilters++;

            if (onDemandWords.Count > 0 &&
                FwOnDemandTerms.Explain(onDemandWords, SearchablePartsOf(r), askedText) is { } hidden)
            {
                trace.NoteHiddenByWord(TraceRowOf(r, SearchDropReasons.OnDemandWord, hidden.Word, hidden.Field));
                if (!ignoreOnDemandWords) continue;
            }

            rows.Add(r);
        }
        trace.PassedWords = rows.Count;
        if (rows.Count == 0) return Shown(trace, new());

        var usage = string.IsNullOrEmpty(usageQueryKey)
            ? new Dictionary<int, (int Uses, int Weight)>()
            : GetFwUsageForQuery(usageQueryKey);

        var qTokens = tokens.Where(t => !string.IsNullOrEmpty(t) && t.Length >= 2)
            .Select(t => t.ToUpperInvariant()).ToArray();

        // Запрос пустой, но фильтры заданы — это осмысленный «покажи всё такое»: выдаём отобранное
        // фильтрами, порядок — по частоте выбора, потом по свежести.
        //
        // Галка «показывать все версии» при ПУСТОМ запросе тоже осмысленна и означает ровно то, что
        // на ней написано: показать всё, что есть. Так её и просили — «при пустом поле поиска
        // должна показывать всё имеющееся». Без этого она молчала до первого введённого слова, то
        // есть в самом нужном случае (посмотреть, что вообще загружено) не работала вовсе.
        // Пустой запрос БЕЗ галки и без фильтров по-прежнему не выдаёт ничего: вываливать весь
        // справочник тому, кто просто открыл страницу, незачем.
        if (qTokens.Length == 0)
        {
            if (filters.IsEmpty && !showAllVersions) return Shown(trace, new());
            trace.MatchedQuery = rows.Count;
            return Shown(trace, Deduplicate(
                rows.Select(r => new ScoredFwVersion(r, 0, UsesOf(r, usage), WeightOf(r, usage))),
                usageThreshold, usageMultiplier, showAllVersions, trace, rows));
        }

        // Два принципиально разных режима, а не одно матчирование с флажком:
        //   • Точный (галочка «Точное совпадение слова») — ПОЗИЦИОННЫЙ: запрос целиком, в том же
        //     порядке и с теми же разделителями, должен непрерывно встретиться в названии/тегах —
        //     см. SearchOrdered. Это то, чего ждёт наладчик: «НГР-2» находит «НГР-2.0 SMH5», а
        //     «НГР 2 0» (пробелы вместо точки) — уже нет.
        //   • Обычный — ПО КЛЮЧЕВЫМ СЛОВАМ: каждое слово запроса ищется по отдельности в названии,
        //     типе пуска и тегах (см. SearchByKeywords). Находит шире, ранжирует по числу совпавших
        //     слов, весу и частоте выбора.
        var scored = exactWord
            ? SearchOrdered(rows, tokens, phrase, usage)
            : SearchByKeywords(rows, RepairMixedLayout(qTokens, rows), phrase, usage);
        trace.MatchedQuery = scored.Count;

        return Shown(trace, Deduplicate(scored, usageThreshold, usageMultiplier, showAllVersions, trace, rows));
    }

    /// <summary>РАЗБОР ПОСЛЕДНЕГО ПОИСКА — на каком шаге и почему строка выпала из выдачи
    /// (см. <see cref="SearchTrace"/>). Свойство, а не возвращаемое значение, по двум причинам:
    /// поиск зовут из полутора десятка мест, и менять им всем сигнатуру ради диагностики — цена
    /// выше пользы; а при поиске с починкой раскладки (SearchService.SearchWithLayoutFallback)
    /// поиск выполняется дважды, и интересен разбор именно ПОСЛЕДНЕГО — того, чью выдачу человек и
    /// увидел. Живёт до следующего поиска; читать её имеет смысл сразу после вызова.</summary>
    public SearchTrace? LastSearchTrace { get; private set; }

    /// <summary>Забыть прошлый разбор. Зовётся там, где поиск до базы не доехал вовсе (пустой
    /// запрос без фильтров, см. SearchService.SearchCore): иначе выдача показывала бы подсказку
    /// «скрыто N версий» от ПРЕДЫДУЩЕГО запроса — а это ровно то враньё, от которого подсказка и
    /// заводилась.</summary>
    public void ResetSearchTrace() => LastSearchTrace = null;

    private static List<ScoredFwVersion> Shown(SearchTrace trace, List<ScoredFwVersion> result)
    {
        trace.Shown = result.Count;
        return result;
    }

    /// <summary>Строка трассы по записи прошивки. Берётся ТОЛЬКО опознавательное: номер версии,
    /// подтип, контроллер. Ни пути, ни имени файла, ни номера заявки, ни серийника шкафа —
    /// см. «чего здесь нет» в <see cref="SearchTrace"/>.</summary>
    private static SearchTraceRow TraceRowOf(FwVersionRecord r, string reason, string? word = null, string? field = null) =>
        new(r.VersionRaw ?? "", r.SubtypeName ?? "", r.CtrlName ?? "", reason, word, field);

    /// <summary>Обычный (не «в кавычках») поиск — модель «как в Гугле»: находит широко по отдельным
    /// словам, а порядок выдачи определяют два принципа, которые и просил наладчик — «чем больше слов
    /// запроса совпало и чем ближе они к тому, как написано в запросе, тем выше».
    ///   1. Число СОВПАВШИХ СЛОВ доминирует (MatchedTokenWeight): версия, где нашлись 3 слова из 3,
    ///      всегда выше той, где нашлись 2, — сколько бы «весомых» тегов ни было у второй.
    ///   2. Внутри равного числа слов вес полей (тег > название > тип пуска) и точность фразы решают
    ///      порядок: все слова запроса совпали (AllTokensBonus), слова стоят рядом и в том же
    ///      порядке, что в запросе (PhraseAdjacencyBonus), запрос целиком равен одному тегу
    ///      (PhraseTagBonus — прямое указание на конкретную прошивку). Всё это ПОДНИМАЕТ, но НЕ
    ///      отсекает — обычный поиск остаётся широким (сужает — только галочка «в кавычках»).</summary>
    private List<ScoredFwVersion> SearchByKeywords(List<FwVersionRecord> rows, string[] qTokens, string phrase,
        IReadOnlyDictionary<int, (int Uses, int Weight)> usage)
    {
        var normalizedPhrase = string.IsNullOrEmpty(phrase) ? "" : SearchService.Normalize(phrase);
        // Фраза для проверки соседства слов — со схлопнутыми пробелами, но сохранёнными
        // дефисами/точками и порядком, ровно как в точном поиске (см. SearchOrdered).
        var orderedPhrase = CollapseForOrdered(string.IsNullOrEmpty(phrase) ? string.Join(" ", qTokens) : phrase);
        // Считается один раз на весь поиск, а не на каждую строку: подстановка в САМОМ запросе —
        // редкий случай (ищут по шаблону), а её проверка иначе повторялась бы на каждой прошивке.
        var queryHasWildcard = TagPattern.HasWildcard(normalizedPhrase) || TagPattern.HasWildcard(orderedPhrase);
        var scored = new List<ScoredFwVersion>();

        foreach (var row in rows)
        {
            var fields = new[] { row.GroupName, row.SubtypeName, row.SubtypeFolder, row.CtrlName, row.VersionRaw, row.Filename };
            var tags = TagString.Parse(row.Tags);
            var launchTypes = row.LaunchTypes ?? new List<string>();

            int matchedTokens = 0;
            int weighted = 0;
            // Запрос попал в номер заявки или в заводской номер шкафа — значит ОПЦ ищут именно так,
            // как её и ищут обычно, и опускать её в этом случае нельзя (см. OpcPenalty ниже).
            bool byOpcNumber = false;
            foreach (var token in qTokens)
            {
                bool hit = false;
                if (fields.Any(f => TokenMatches(token, f, false))) { weighted += 1; hit = true; }
                // Тег весит больше названия папки: тег проставлен человеком осознанно, совпадение в
                // названии подтипа может быть случайным.
                if (tags.Any(t => TokenMatches(token, t, false))) { weighted += 2; hit = true; }
                // Сравнение целым значением, а не подстрокой: список типов пуска закрытый
                // (ConfigService.LaunchTypes), и почти каждый короткий в нём — подстрока длинного
                // («ПЧ» в «КПЧ», «ПП» в «УПП»). Подстрочно «НГР ПЧ» поднимало ещё и шкафы с КПЧ —
                // тип пуска не то поле, где полезно угадывать.
                if (launchTypes.Any(lt => string.Equals(lt, token, StringComparison.OrdinalIgnoreCase)))
                { weighted += 2; hit = true; }
                // Вид и комментарий доп. материала: «краткое руководство для наладчика» пишут ровно
                // затем, чтобы файл потом нашли этими словами. Вес как у названия, а не как у тега:
                // комментарий — свободный текст в несколько слов, случайное пересечение в нём куда
                // вероятнее, чем в теге, который вешают осознанно и коротко.
                if (TokenMatches(token, row.AttachmentsText, false)) { weighted += 1; hit = true; }
                // НОМЕР ЗАЯВКИ и ЗАВОДСКОЙ НОМЕР ШКАФА. Без них ОПЦ была ненаходима вообще:
                // у разовой сборки под конкретный шкаф другого имени нет, искать её будут именно по номеру
                // заявки. Жалоба дословно: «по номеру заявки так и не нашлось».
                //
                // Вес как у тега, а не как у названия папки: это не описание, а точный указатель, вписанный
                // человеком осознанно. Сравнение тем же TokenMatches, что и всюду: номера пишут то с нулями
                // впереди, то без, и требовать точного совпадения значило бы не находить половину.
                if (TokenMatches(token, row.RequestNum, false)) { weighted += 2; hit = true; byOpcNumber = true; }
                if (TokenMatches(token, row.CabinetSn, false)) { weighted += 2; hit = true; byOpcNumber = true; }
                // ИСПОЛНЕНИЕ — то, чем прошивка отличается от соседней («3 насоса», «ПЧ Danfoss»). Оно уже
                // показывается на карточке первым — странно было бы показывать и не давать по этому искать.
                if (TokenMatches(token, row.Execution, false)) { weighted += 2; hit = true; }
                // Имя, под которым программист передал файл, часто известно лучше номера версии.
                if (TokenMatches(token, row.SourceName, false)) { weighted += 1; hit = true; }
                if (hit) matchedTokens++;
            }

            // Тег-шаблон, совпавший с запросом ЦЕЛИКОМ (см. AnyTagMatchesWholeQuery), — это прямое
            // попадание в конкретный шкаф, а не случайное пересечение по словам. Засчитываем его как
            // «совпали все слова запроса»: иначе строка либо не попала бы в выдачу вовсе (буквальных
            // совпадений может не быть ни одного — «(9-14А)» ни с чем в шаблоне «(*-*А)» посимвольно
            // не совпадает), либо уехала бы под «Показать ещё» как слабое совпадение.
            var wildcardTagHit = AnyTagMatchesWholeQuery(tags, queryHasWildcard, normalizedPhrase, orderedPhrase);
            if (wildcardTagHit) matchedTokens = qTokens.Length;

            if (matchedTokens == 0) continue;

            // «Больше совпавших слов → выше»: число совпавших слов доминирует над вкладом весов полей.
            int score = matchedTokens * MatchedTokenWeight + weighted;

            // «Точнее запрос → выше» — три ступени точности, каждая только поднимает:
            // (а) совпали ВСЕ слова запроса — уверенное попадание, а не случайное пересечение по одному слову;
            if (qTokens.Length > 1 && matchedTokens == qTokens.Length) score += AllTokensBonus;

            // (б) слова стоят рядом и в том же порядке, что в запросе, — самый точный из широких результатов;
            if (orderedPhrase.Length >= 2)
            {
                var tagText = CollapseForOrdered(string.Join(" ", tags));
                if (OrderedContains(orderedPhrase, tagText) || OrderedContains(orderedPhrase, BuildOrderedHaystack(row, tags)))
                    score += PhraseAdjacencyBonus;
            }

            // (в) запрос целиком равен ОДНОМУ тегу — прямое указание на конкретную прошивку: в самый
            // верх, но выдача не сужается (для «ровно одна прошивка» есть галочка «в кавычках»).
            if (wildcardTagHit ||
                (normalizedPhrase.Length > 0 && tags.Any(t => SearchService.Normalize(t) == normalizedPhrase)))
                score += PhraseTagBonus;

            score -= OpcPenaltyFor(row, byOpcNumber);

            scored.Add(new ScoredFwVersion(row, score, UsesOf(row, usage), WeightOf(row, usage), matchedTokens));
        }

        return scored;
    }

    /// <summary>Насколько опустить ОПЦ в выдаче. Дословно: «опц должны иметь ниже поисковой вес, так
    /// как они крайне редко нужны и чаще их ищут по номеру заявки или SN».
    ///
    /// ОПЦ — разовая сборка под один конкретный шкаф. На обычный запрос («НГР 2 насоса») она почти
    /// всегда лишняя: совпала она ровно теми же словами, что и обычная прошивка той же линейки,
    /// потому что это её родственник, — и в выдаче садилась рядом с ней, а то и выше, если её
    /// случайно пару раз открыли.
    ///
    /// Штраф НЕ отсекает: ОПЦ остаётся в выдаче и находится, просто ниже обычных. Величина выбрана
    /// так, чтобы при РАВНОМ совпадении обычная всегда была выше (OpcPenalty больше, чем бонус «совпали
    /// все слова»), а ОПЦ, совпавшая заметно лучше — на два слова, — всё-таки поднималась: 2 ×
    /// MatchedTokenWeight = 16 &gt; 12.
    ///
    /// Поиск по НОМЕРУ ЗАЯВКИ или SN штраф снимает целиком: это запрос «дай мне ровно ту сборку»,
    /// и ответом должна быть именно она, а не линейка, из которой её когда-то собрали.</summary>
    private const int OpcPenalty = 12;

    private static int OpcPenaltyFor(FwVersionRecord row, bool matchedByNumber) =>
        row.IsOpc && !matchedByNumber ? OpcPenalty : 0;

    /// <summary>Чинит РАСКЛАДКУ каждого слова обычного поиска по отдельности — в отличие от сплошной
    /// замены всего запроса в SearchService.SearchWithLayoutFallback, которая срабатывает, только если
    /// как есть не нашлось НИЧЕГО. Оператор пишет вперемешку: «рукея» (это «hertz», набранный на
    /// ЙЦУКЕН, не переключив раскладку), «кпч» русскими, «smh» латиницей. Сплошная замена такой запрос
    /// испортила бы («кпч»→«rgx», «smh»→«ыьр»), а как есть — «рукея» не совпадает ни с чем, и НГР
    /// находится лишь по общим «кпч»/«smh», вытаскивая заодно чужие SMH. Поэтому слово переводим в
    /// другую раскладку, только если как есть его нет в индексе, а переведённое — есть: та же гарантия
    /// «не превратит верное совпадение в ошибочное», что и у сплошной замены, но послованно.
    ///
    /// Работает ТОЛЬКО для смешанного запроса — когда хоть одно слово совпало как есть. Если как есть
    /// не совпало ни одно (вся раскладка неверная), чинить тут нечего: такой запрос вернёт пустую
    /// выдачу, и его целиком подхватит SearchService.SearchWithLayoutFallback (с вопросом «была
    /// включена не та раскладка?»), поведение которого мы не трогаем.</summary>
    private static string[] RepairMixedLayout(string[] qTokens, List<FwVersionRecord> rows)
    {
        if (qTokens.Length < 2) return qTokens;

        var hay = BuildLayoutHaystack(rows);
        // Хоть одно слово должно совпадать как есть — иначе это не «смешанная», а сплошь неверная
        // раскладка, и ею занимается сплошной фолбэк уровнем выше.
        if (!qTokens.Any(t => hay.Contains(t, StringComparison.Ordinal))) return qTokens;

        var repaired = new string[qTokens.Length];
        var changed = false;
        for (var i = 0; i < qTokens.Length; i++)
        {
            var token = qTokens[i];
            if (hay.Contains(token, StringComparison.Ordinal)) { repaired[i] = token; continue; }

            var converted = SearchService.ConvertLayout(token).ToUpperInvariant();
            if (converted != token && hay.Contains(converted, StringComparison.Ordinal))
            {
                repaired[i] = converted;
                changed = true;
            }
            else repaired[i] = token;
        }

        return changed ? repaired : qTokens;
    }

    /// <summary>Один большой «стог» из всех искомых полей индекса (uppercase), поля разделены '\n',
    /// чтобы подстрочная проверка слова из <see cref="RepairMixedLayout"/> не склеивала соседние
    /// поля в ложное совпадение. Токены поиска — минимум 2 буквенно-цифровых символа, '\n' в них не
    /// попадает.</summary>
    private static string BuildLayoutHaystack(List<FwVersionRecord> rows)
    {
        var sb = new StringBuilder();

        void Append(string? s)
        {
            if (string.IsNullOrEmpty(s)) return;
            sb.Append('\n').Append(s.ToUpperInvariant());
        }

        foreach (var row in rows)
        {
            Append(row.GroupName);
            Append(row.SubtypeName);
            Append(row.SubtypeFolder);
            Append(row.CtrlName);
            Append(row.VersionRaw);
            Append(row.Filename);
            foreach (var tag in TagString.Parse(row.Tags)) Append(tag);
            foreach (var lt in row.LaunchTypes ?? new List<string>()) Append(lt);
            Append(row.AttachmentsText);
            Append(row.SourceName);
        }

        return sb.ToString();
    }

    /// <summary>Совпал ли запрос ЦЕЛИКОМ хотя бы с одним тегом строки С УЧЁТОМ ПОДСТАНОВКИ —
    /// звёздочки в теге (или в самом запросе), см. <see cref="TagPattern"/>. Отвечает ровно за
    /// шаблоны: обычное равенство «запрос = тег» проверяется отдельно и осталось прежним.
    ///
    /// Сверяем в двух нормализациях сразу, потому что запрос доезжает сюда в обеих и обе одинаково
    /// осмысленны: <paramref name="normalizedPhrase"/> — как SearchService.Normalize (скобки и дефисы
    /// заменены пробелами: «ПЖ-ПП-2-(9-14А)» → «ПЖ ПП 2 9 14А»), <paramref name="orderedPhrase"/> —
    /// как CollapseForOrdered (разделители сохранены). Тег-шаблон «…(*-*А)…» совпадает с конкретным
    /// названием шкафа в любой из них.
    ///
    /// Быстрый отсев: если звёздочки нет ни в запросе, ни в конкретном теге — сравнение вообще не
    /// выполняется. Тегов без звёздочки подавляющее большинство, и на них поиск обязан стоить ровно
    /// столько же, сколько стоил до появления шаблонов (полного перебора всех тегов регулярками, о
    /// котором просили не делать, здесь нет вовсе — только IndexOf('*') на короткой строке).</summary>
    private static bool AnyTagMatchesWholeQuery(IReadOnlyList<string> tags, bool queryHasWildcard,
        string normalizedPhrase, string orderedPhrase)
    {
        if (tags.Count == 0) return false;
        foreach (var tag in tags)
        {
            if (!queryHasWildcard && !TagPattern.HasWildcard(tag)) continue;
            if (normalizedPhrase.Length > 0 && TagPattern.MatchesEither(SearchService.Normalize(tag), normalizedPhrase))
                return true;
            if (orderedPhrase.Length > 0 && TagPattern.MatchesEither(CollapseForOrdered(tag), orderedPhrase))
                return true;
        }
        return false;
    }

    /// <summary>Общий «стог» для позиционных проверок: название группы/подтипа/папки/контроллера +
    /// теги + типы пуска, склеенные через пробел и приведённые к CollapseForOrdered. Собран одним
    /// местом, чтобы обычный и точный поиск считали соседство слов одинаково.</summary>
    private static string BuildOrderedHaystack(FwVersionRecord row, IReadOnlyList<string> tags)
    {
        var parts = new List<string?> { row.GroupName, row.SubtypeName, row.SubtypeFolder, row.CtrlName, row.VersionRaw, row.Filename };
        parts.AddRange(tags);
        parts.AddRange(row.LaunchTypes ?? new List<string>());
        // Доп. материалы — в общем стоге наравне с остальным: в кавычках («точное совпадение») ищут
        // в том числе и точную формулировку из комментария к файлу.
        parts.Add(row.AttachmentsText);
        // Номер заявки, заводской номер шкафа и исполнение — и здесь тоже: в кавычках номер заявки
        // ищут чаще, чем без них — он для того и записан, чтобы найти ровно одну запись.
        parts.Add(row.RequestNum);
        parts.Add(row.CabinetSn);
        parts.Add(row.Execution);
        parts.Add(row.SourceName);
        return CollapseForOrdered(string.Join(" ", parts.Where(p => !string.IsNullOrEmpty(p))));
    }

    /// <summary>Точный (позиционный) поиск. Запрос как есть — со схлопнутыми пробелами, но с
    /// сохранёнными дефисами/точками и порядком слов — должен непрерывно встретиться, начиная с
    /// границы слова, либо в тегах (тогда бонус как за тег-фразу), либо в общем «стоге» из названия,
    /// типа пуска и тегов. Стог склеивается через пробел, поэтому запрос вроде «НГР 2.0» находит
    /// версию, у которой «НГР» — тип шкафа, а «2.0» — подтип (два соседних поля), даже если такого
    /// тега нет.</summary>
    private List<ScoredFwVersion> SearchOrdered(List<FwVersionRecord> rows, IReadOnlyList<string> tokens,
        string phrase, IReadOnlyDictionary<int, (int Uses, int Weight)> usage)
    {
        // SearchFwVersionsByTokens зовёт без сырой фразы — тогда собираем её из токенов.
        var phraseUpper = CollapseForOrdered(string.IsNullOrEmpty(phrase) ? string.Join(" ", tokens) : phrase);
        if (phraseUpper.Length < 2) return new();

        // Точное совпадение с тегом-ШАБЛОНОМ (см. AnyTagMatchesWholeQuery/TagPattern): наладчик
        // вводит полное название шкафа в кавычках — и находит прошивку, помеченную тегом со
        // звёздочкой вместо ампеража. Нормализованная форма запроса считается один раз на весь поиск.
        var normalizedPhrase = string.IsNullOrEmpty(phrase) ? "" : SearchService.Normalize(phrase);
        var queryHasWildcard = TagPattern.HasWildcard(normalizedPhrase) || TagPattern.HasWildcard(phraseUpper);

        var scored = new List<ScoredFwVersion>();
        foreach (var row in rows)
        {
            var tags = TagString.Parse(row.Tags);
            var tagText = CollapseForOrdered(string.Join(" ", tags));
            var haystack = BuildOrderedHaystack(row, tags);

            var inTag = OrderedContains(phraseUpper, tagText) ||
                        AnyTagMatchesWholeQuery(tags, queryHasWildcard, normalizedPhrase, phraseUpper);
            if (!inTag && !OrderedContains(phraseUpper, haystack)) continue;

            // Номер заявки/шкафа в кавычках ищут чаще, чем без них, — проверяем попадание фразы
            // именно в эти два поля, чтобы не опустить ОПЦ, которую спросили по имени.
            var opcNumbers = CollapseForOrdered(string.Join(" ",
                new[] { row.RequestNum, row.CabinetSn }.Where(x => !string.IsNullOrEmpty(x))));
            var score = (inTag ? PhraseTagBonus : 3)
                        - OpcPenaltyFor(row, OrderedContains(phraseUpper, opcNumbers));
            // Точный (позиционный) поиск: либо вся фраза совпала целиком, либо строки нет в выдаче —
            // «частичных» совпадений тут не бывает. Ставим всем одинаковое число, чтобы выдача не
            // прятала ничего под «Показать ещё» в этом режиме.
            scored.Add(new ScoredFwVersion(row, score, UsesOf(row, usage), WeightOf(row, usage), tokens.Count));
        }

        return scored;
    }

    /// <summary>Потолок вклада ОДНОГО ЛИШЬ счётчика открытий (до умножения на множитель): «десять раз
    /// ставили именно её» должно поднимать версию среди РАВНО подходящих, а не вытаскивать наверх
    /// прошивку от другого шкафа только потому, что её часто открывали. Ручной вес (Weight) этим
    /// потолком НЕ ограничен — он и есть осознанный рычаг «поставить выше»; чтобы гарантированно
    /// обойти самую популярную версию с тем же score, оператору достаточно задать вес больше
    /// MaxUsageBonus×множитель (это число показывается в Настройках как ориентир).</summary>
    private const int MaxUsageBonus = 5;

    /// <summary>Совпадение запроса с тегом целиком весит больше любого набора отдельных слов.</summary>
    private const int PhraseTagBonus = 10;

    /// <summary>Вес одного совпавшего слова запроса в обычном поиске. Держится заведомо выше суммы
    /// весов полей за одно слово (тег 2 + название 1 + тип пуска 2 = 5 максимум), чтобы «совпало
    /// больше слов запроса» почти всегда перевешивало «слово нашлось в более весомом поле» —
    /// это и есть «больше совпадений → выше».</summary>
    private const int MatchedTokenWeight = 8;

    /// <summary>Бонус за то, что совпали ВСЕ слова многословного запроса (а не часть).</summary>
    private const int AllTokensBonus = 4;

    /// <summary>Бонус за то, что слова запроса стоят в выдаче рядом и в том же порядке, что в запросе
    /// (позиционное совпадение фразы). Ниже PhraseTagBonus: точное равенство одному тегу — сильнее,
    /// чем просто соседство слов.</summary>
    private const int PhraseAdjacencyBonus = 6;

    private static int UsesOf(FwVersionRecord row, IReadOnlyDictionary<int, (int Uses, int Weight)> usage) =>
        row.Id is int id && usage.TryGetValue(id, out var e) ? e.Uses : 0;

    private static int WeightOf(FwVersionRecord row, IReadOnlyDictionary<int, (int Uses, int Weight)> usage) =>
        row.Id is int id && usage.TryGetValue(id, out var e) ? e.Weight : 0;

    /// <summary>Порог статистики (Задача «порог влияния статистики на ранжирование»): выбор,
    /// которых по этому запросу набралось МЕНЬШЕ порога, ранжирование не двигает вовсе — чтобы один
    /// случайный клик не поднимал версию наравне с той, которую ставят стабильно. Сырое
    /// ScoredFwVersion.UsageCount при этом не трогается нигде — карточка в поиске
    /// («по этому запросу выбирали N раз») продолжает показывать правду независимо от порога,
    /// обрезается только вклад в Rank/сортировку ниже. Ручного веса порог не касается — он задан
    /// осознанно и действует сразу.</summary>
    private static int EffectiveUsage(int uses, int usageThreshold) => uses >= Math.Max(1, usageThreshold) ? uses : 0;

    /// <summary>Вклад авто-счётчика открытий в ранг: обрезанный потолком MaxUsageBonus и умноженный
    /// на множитель (ConfigService.FwUsageMultiplier). Множитель 0 полностью отключает влияние
    /// популярности, оставляя ранжирование на очках релевантности и ручном весе.</summary>
    private static int AutoUsageBonus(int uses, int usageThreshold, double usageMultiplier) =>
        (int)Math.Round(Math.Min(EffectiveUsage(uses, usageThreshold), MaxUsageBonus) * Math.Max(0, usageMultiplier),
            MidpointRounding.AwayFromZero);

    /// <summary>КОНФИГУРАЦИИ шкафа (см. столбец config_name в Database.cs) — это записи одной и той же
    /// прошивки с разными наборами тегов, и схлопывает их в одну строку выдачи ровно тот же механизм,
    /// что и всегда: одна строка на пару (подтип, контроллер), с максимальным рангом. Наладчик, вбивший
    /// название своего шкафа, получает ту конфигурацию, чьи теги совпали, а не десяток одинаковых
    /// прошивок — это и требовалось.
    ///
    /// ИСПОЛНЕНИЕ (столбец execution, см. FwExecution) — другое дело и в ключ входит: это РАЗНЫЕ
    /// прошивки одного шкафа, актуальные одновременно, со своими файлами и своими папками. Их
    /// схлопывание и было тем препятствием, из-за которого «несколько актуальных прошивок для одного
    /// типа и подтипа» не работали: вторая просто не доживала до выдачи.
    ///
    /// Единственная добавка — предпочтение при РАВНОМ ранге: побеждает основная запись (config_name
    /// пуст). На «общем» запросе («НГР SMH5», пустой запрос с фильтрами) все конфигурации набирают
    /// одинаковые очки, и без этого правила наверх выходила бы произвольная из них — наладчик видел бы
    /// комплектацию соседнего шкафа там, где вопрос о конкретной комплектации вообще не стоял.</summary>
    /// <param name="showAllVersions">Схлопывание выключено целиком — в выдачу идут ВСЕ подходящие
    /// строки, в том же порядке ранга. Отбор и ранжирование при этом те же самые: галочка снимает
    /// только последний шаг «оставить по одной строке на шкаф», а не превращает поиск в перечисление
    /// базы. Порядок сортировки один на оба режима (SortByRank) — разойдись он, включённая галочка
    /// выдавала бы другие версии на первых местах, и сравнить «что показано без неё и с ней» стало бы
    /// невозможно.</param>
    /// <param name="trace">Куда записать, кто при схлопывании выбыл и почему (см.
    /// <see cref="SearchTrace"/>). null — не записывать.</param>
    private static List<ScoredFwVersion> Deduplicate(IEnumerable<ScoredFwVersion> scored, int usageThreshold,
        double usageMultiplier, bool showAllVersions = false, SearchTrace? trace = null,
        List<FwVersionRecord>? available = null)
    {

        // Ключ сравнивается ТОЧНО (Ordinal), без игнора регистра: исполнение сверяется и в SQL
        // (Database.NotSuperseded), где COLLATE NOCASE по-русски всё равно не работает, — разъехавшись,
        // две стороны считали бы «ПЧ» и «пч» то одним исполнением, то разными. Одинаковое написание
        // обеспечивается на вводе (FwExecution.Normalize + выбор из уже заведённых в форме загрузки).
        var groups = new Dictionary<(int, int, string), List<ScoredFwVersion>>();
        var picked = new List<ScoredFwVersion>();

        foreach (var entry in scored)
        {
            // Откат показываем отдельно: он не может вытеснить рабочий релиз или стать
            // предшественником сборки на модерации, даже если у него выше номер SW.
            if (FwStatus.IsRolledBack(entry.Row.Status))
            {
                picked.Add(entry);
                continue;
            }

            // ОПЦ-версия НИКОГДА не схлопывается с обычной и с другой ОПЦ.
            //
            // Схлопывание к одной строке на «подтип + контроллер» придумано для обычной линейки:
            // там свежая версия заменяет прежнюю, и показывать обе — мусор в выдаче. У ОПЦ смысл
            // ровно обратный: это разовая сборка под КОНКРЕТНЫЙ шкаф (серийный номер, номер заявки),
            // она ничего не заменяет и жить должна рядом. Общий ключ приводил к тому, что из двух
            // оставалась одна — отсюда сразу две жалобы: «ОПЦ перезаписала стандартную прошивку и
            // индексируется как текущая» и «ОПЦ в поиске не находится, видна только во вкладке
            // прошивок». Какая именно выживала, зависело от очков и порядка обхода, поэтому и
            // выглядело это по-разному в разных случаях.
            // ИСПОЛНЕНИЕ — третья часть ключа, и это то самое, чего не хватало: у одного шкафа
            // бывает несколько ОДНОВРЕМЕННО актуальных прошивок, различающихся комплектацией («3
            // насоса», «ПЧ Danfoss»), и они не заменяют друг друга. Схлопывание при этом никуда не
            // делось — версии ОДНОГО исполнения по-прежнему сворачиваются к лучшей, иначе выдача
            // превратилась бы в перечисление всей истории. У ОПЦ исполнения нет вовсе: она и так
            // никогда ни с чем не схлопывается (ключ ниже уникален по её id).
            var key = (entry.Row.SubtypeId,
                entry.Row.IsOpc ? -(entry.Row.Id ?? 0) : entry.Row.ControllerId,
                entry.Row.IsOpc ? "" : FwExecution.Normalize(entry.Row.Execution));
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = new List<ScoredFwVersion>();
            group.Add(entry);
        }

        var availableByFirmware = (available ?? new()).Where(r => !r.IsOpc && !FwStatus.IsRolledBack(r.Status))
            .ToLookup(r => (r.SubtypeId, r.ControllerId, FwExecution.Normalize(r.Execution)));
        foreach (var group in groups.Values)
        {
            var pending = group.Where(e => !e.Row.Released).ToList();
            var released = group.Where(e => e.Row.Released).ToList();
            var first = group[0];
            var family = first.Row.IsOpc ? new List<FwVersionRecord>()
                : availableByFirmware[(first.Row.SubtypeId, first.Row.ControllerId,
                    FwExecution.Normalize(first.Row.Execution))].ToList();
            // Даже запрос по тегу новой сборки показывает её под существующим релизом.
            // Предшественник берётся из строк, уже прошедших фильтры поиска.
            if (pending.Count > 0 && released.Count == 0 && !pending[0].Row.IsOpc && available is not null)
            {
                var match = pending[0];
                released = family.Where(r => r.Released)
                    .Select(r => match with { Row = r }).ToList();
            }
            // Поиск по старому тегу релиза тоже должен сообщить, что новая сборка уже проверяется.
            if (released.Count > 0 && !first.Row.IsOpc)
                pending = family.Where(r => !r.Released).Select(r => first with { Row = r }).ToList();
            if (showAllVersions && released.Count == 0)
            {
                picked.AddRange(pending);
                continue;
            }
            var candidates = released.Count > 0 ? released : pending;
            ScoredFwVersion? best = null;
            var bestRank = 0;
            // Кого из группы вообще рассматривали. Остальные выбыли «заменена более свежей» — и
            // это надо знать трассе: шаг невидимый, а именно на нём версия и исчезает целиком.
            // Сравнение по ССЫЛКЕ: ScoredFwVersion — record, и две разные строки выдачи с
            // одинаковыми числами считались бы одной.
            var considered = trace is null
                ? null
                : new HashSet<ScoredFwVersion>(ReferenceEqualityComparer.Instance);

            // Из шкафа выбираем ТОЛЬКО среди ещё актуальных версий (StillCurrent). Ранг решает уже
            // внутри них: между конфигурациями одной версии и между линейками разного железа.
            foreach (var entry in StillCurrent(candidates))
            {
                considered?.Add(entry);
                var rank = Rank(entry, usageThreshold, usageMultiplier);
                if (best is null || rank > bestRank ||
                    (rank == bestRank && entry.Row.ConfigName.Length == 0 && best.Row.ConfigName.Length > 0))
                {
                    best = entry;
                    bestRank = rank;
                }
            }

            if (best is not null)
            {
                var inline = released.Count == 0 ? Array.Empty<FwVersionRecord>()
                    : pending.Select(e => e.Row).Where(r => r.IsOnModeration)
                        .DistinctBy(r => r.DisplayVersion).ToArray();
                if (showAllVersions)
                    picked.AddRange(released.Select(e => ReferenceEquals(e, best)
                        ? e with { ModerationVersions = inline } : e));
                else picked.Add(best with { ModerationVersions = inline });
            }
            if (trace is not null && best is not null && !showAllVersions)
                NoteCollapsed(trace, candidates, best, considered!);
        }

        return SortByRank(picked, usageThreshold, usageMultiplier);
    }

    /// <summary>Кто из шкафа не доехал до выдачи и почему. Три разные причины, которые со стороны
    /// выглядят одинаково («версии нет»), а значат совершенно разное:
    ///
    /// <list type="bullet">
    /// <item><b>заменена более свежей</b> — строку даже не рассматривали (см. <see cref="StillCurrent"/>);</item>
    /// <item><b>дубль конфигурации</b> — это та же самая версия, только с другим набором тегов;
    ///   пропажей не является вовсе, но в числах её видно, и без причины она пугала бы;</item>
    /// <item><b>проиграла по рангу</b> — строка была актуальна и всё равно уступила. Вот это и есть
    ///   случай, ради которого всё затевалось.</item>
    /// </list>
    ///
    /// <see cref="SearchTrace.FresherLost"/> ставится, когда выбывшая версия собрана ПОЗЖЕ
    /// показанной. Обычное схлопывание (свежая вытеснила прежние) случается на каждом втором
    /// поиске и записи не заслуживает; «показана старая, свежая выброшена» — ровно жалоба.</summary>
    private static void NoteCollapsed(SearchTrace trace, List<ScoredFwVersion> group, ScoredFwVersion best,
        HashSet<ScoredFwVersion> considered)
    {
        foreach (var entry in group)
        {
            if (ReferenceEquals(entry, best)) continue;

            string reason;
            // «Заменена более свежей» и «вручную выбрана другая» со стороны выглядят одинаково, а
            // чинятся противоположным образом: в первом случае надо искать свежую версию, во втором —
            // снять отметку «текущая» со старой. Разбирать их по отдельности стоило трёх дней
            // разбора 28.12.2026 («пропала прошивка ПЖ 2.0»): версии 0003…0007 заливались месяц,
            // а выдача показывала 0002, потому что на ней с 6 ноября стояла ручная отметка.
            if (!considered.Contains(entry) && ManualCurrentOf(group, entry) is { } marked)
            {
                trace.ManualCurrentVersion ??= FirmwareNaming.CopyableVersionName(
                    marked.Row.VersionRaw, marked.Row.IsOpc, marked.Row.RequestNum, marked.Row.CabinetSn);
                reason = SearchDropReasons.ManualCurrent;
            }
            else if (!considered.Contains(entry)) reason = SearchDropReasons.Superseded;
            else if (entry.Row.SwVersion == best.Row.SwVersion &&
                     string.Equals(entry.Row.DtStr, best.Row.DtStr, StringComparison.Ordinal))
                reason = SearchDropReasons.DuplicateConfig;
            else reason = SearchDropReasons.LostByRank;

            trace.NoteCollapsed(TraceRowOf(entry.Row, reason));

            if (string.CompareOrdinal(entry.Row.DtStr ?? "", best.Row.DtStr ?? "") > 0)
                trace.FresherLost = true;
        }
    }

    /// <summary>Та самая версия с ручной отметкой «текущая», из-за которой выбыла
    /// <paramref name="entry"/> — или <c>null</c>, если отметка ни при чём.
    ///
    /// Линейка железа своя у каждой hw-группы (см. <see cref="StillCurrent"/>), поэтому отметка под
    /// SMH4 ничего не объясняет про версию под SMH5. И отметку на САМОЙ выбывшей строке не считаем:
    /// отмеченная вручную версия выбыть по этой причине не может.</summary>
    private static ScoredFwVersion? ManualCurrentOf(List<ScoredFwVersion> group, ScoredFwVersion entry) =>
        entry.Row.ManualCurrent ? null
            : group.FirstOrDefault(e => e.Row.ManualCurrent && e.Row.HwVersion == entry.Row.HwVersion);

    /// <summary>Версии шкафа, которые ещё актуальны, — то же правило «эту версию уже сменила более
    /// свежая», что и в SQL (<see cref="NotSuperseded"/>) и в метках истории
    /// (<see cref="FwHistoryStatus.Labels"/>): внутри каждой hw-группы живёт версия с наибольшим
    /// номером, а если оператор отметил «текущей» другую — отмеченная.
    ///
    /// Зачем это схлопыванию выдачи. Тикет от 09.11.2026 (Киселёв, NALADKA1): «поисковый запрос XL
    /// выводит в поиске устаревшую версию прошивки». «XL» — имя ПОДТИПА (НГР-XL), поэтому запросу
    /// одинаково подходят все версии этого шкафа и очки у них равны. Победителя выбирал ранг, а в
    /// ранг входят счётчик открытий и ручной вес: устаревшую версию выбирали месяцами, счётчик у неё
    /// набрался — и она обходила свежую, которую ещё никто не открывал. Свежая при этом не просто
    /// стояла ниже, её не было в выдаче вовсе: схлопывание оставляет по шкафу одну строку. Теперь
    /// популярность двигает выдачу только среди актуального и не умеет воскресить заменённую версию.
    ///
    /// Возвращаются ВСЕ строки с лучшим номером, а не одна: конфигурации шкафа (config_name) — это
    /// копии одной и той же версии с теми же sw_version/dt_str и разными тегами, и отбросить лишние
    /// значило бы выдать наладчику чужую комплектацию вместо той, чьи теги совпали с запросом.
    ///
    /// Отбор идёт среди тех строк, которые ЗАПРОСУ УЖЕ ПОДОШЛИ, а не по всей базе: если свежая
    /// версия запросу не отвечает вовсе (у старой был свой тег, которого новой не ставили), шкаф
    /// по-прежнему показывается старой строкой. Прятать единственный ответ на заданный вопрос
    /// нельзя — выдача просто опустела бы, и человек решил бы, что прошивки нет.
    ///
    /// Разное ЖЕЛЕЗО — разные линейки (версия под SMH5 не заменяет версию под другую модификацию),
    /// поэтому кандидат берётся от каждой hw-группы отдельно; какая из них покажется, решает, как и
    /// раньше, ранг. Исполнение сюда не входит: оно уже часть ключа схлопывания.</summary>
    private static IEnumerable<ScoredFwVersion> StillCurrent(List<ScoredFwVersion> group)
    {
        foreach (var hwGroup in group.GroupBy(e => e.Row.HwVersion))
        {
            // Ручная отметка «текущая» (Database.SetFwVersionManualCurrent) — единственный законный
            // способ показать не самую свежую версию: более новую забраковали, но откатывать её
            // формально не стали. В группе она не более чем одна, см. сам метод.
            var current = hwGroup.FirstOrDefault(e => e.Row.ManualCurrent)
                ?? hwGroup.OrderByDescending(e => e.Row.SwVersion)
                          .ThenByDescending(e => e.Row.DtStr, StringComparer.Ordinal)
                          .First();

            foreach (var entry in hwGroup)
                if (entry.Row.SwVersion == current.Row.SwVersion &&
                    string.Equals(entry.Row.DtStr, current.Row.DtStr, StringComparison.Ordinal))
                    yield return entry;
        }
    }

    /// <summary>Порядок выдачи — один и тот же и для схлопнутой, и для полной (галочка «показывать
    /// всё»). Вынесен отдельно ровно ради этого: два места сортировки неизбежно разъехались бы.</summary>
    private static List<ScoredFwVersion> SortByRank(IEnumerable<ScoredFwVersion> entries, int usageThreshold,
        double usageMultiplier) =>
        entries
            .OrderByDescending(e => Rank(e, usageThreshold, usageMultiplier))
            .ThenByDescending(e => AutoUsageBonus(e.UsageCount, usageThreshold, usageMultiplier) + e.Weight)
            .ThenByDescending(e => e.Row.Id ?? 0)
            .ToList();

    /// <summary>Ранг = очки релевантности + вклад счётчика открытий (с потолком и множителем) + ручной
    /// вес (напрямую, без потолка). Ручной вес живёт в тех же «баллах», что и очки/авто-вклад, — так
    /// оператор понимает, какое число ставить: больше MaxUsageBonus×множитель, чтобы обойти
    /// популярность, больше PhraseTagBonus, чтобы обойти даже точное совпадение тега.</summary>
    private static int Rank(ScoredFwVersion e, int usageThreshold, double usageMultiplier) =>
        e.Score + AutoUsageBonus(e.UsageCount, usageThreshold, usageMultiplier) + e.Weight;

    /// <summary>Всё, по чему прошивку опознают глазами, одной строкой — по ней и проверяются
    /// слова-исключения. Путь на диске сюда НЕ входит намеренно: в нём встречаются служебные куски,
    /// которых человек не видит, и совпадение по ним пряло бы строки без видимой причины.</summary>
    private static string SearchableTextOf(FwVersionRecord r) =>
        string.Join(" ", SearchablePartsOf(r).Select(p => p.Text).Where(x => !string.IsNullOrEmpty(x)));

    /// <summary>То же самое, но ПОИМЕНОВАННО: правило слов-исключений должно уметь сказать не
    /// только «спрятано», но и «нашлось в теге» (см. FwOnDemandTerms.Explain). Поля склеиваются
    /// пробелом — он граница слова, — поэтому по частям и по склейке вердикт один и тот же.
    ///
    /// Имена полей человеческие: они попадают в подсказку в выдаче и в запись диагностики, а
    /// «CabinetSn» не объясняет наладчику ничего.</summary>
    private static (string Field, string? Text)[] SearchablePartsOf(FwVersionRecord r) => new (string, string?)[]
    {
        ("тип оборудования", r.GroupName),
        ("подтип", r.SubtypeName),
        ("папка подтипа", r.SubtypeFolder),
        ("контроллер", r.CtrlName),
        ("номер версии", r.VersionRaw),
        ("имя файла", r.Filename),
        ("теги", r.Tags),
        ("исполнение", r.Execution),
        ("исходное название", r.SourceName),
        ("номер заявки", r.RequestNum),
        ("серийный номер шкафа", r.CabinetSn),
    };

    // «K6 2K» — самостоятельный подтип и начало «K6 2K + 2K». Продолжение через плюс
    // относится к тому же имени, а стоящая следом модель контроллера — уже к другому полю.
    private static bool NamesSubtype(string query, string subtype)
    {
        var name = CollapseForOrdered(subtype);
        if (name.Length == 0) return false;
        int start = 0;
        while ((start = query.IndexOf(name, start, StringComparison.Ordinal)) >= 0)
        {
            var end = start + name.Length;
            if ((start == 0 || !char.IsLetterOrDigit(query[start - 1])) &&
                (end == query.Length || !char.IsLetterOrDigit(query[end])) &&
                !query.AsSpan(end).TrimStart().StartsWith("+"))
                return true;
            start++;
        }
        return false;
    }

    private static bool PassesFilters(FwVersionRecord row, FirmwareSearchFilters f)
    {
        if (f.GroupId is int g && row.GroupId != g) return false;
        if (f.SubtypeId is int s && row.SubtypeId != s) return false;
        if (f.ControllerId is int c && row.ControllerId != c) return false;
        if (f.Opc is bool opc && row.IsOpc != opc) return false;
        if (!string.IsNullOrWhiteSpace(f.LaunchType) &&
            !(row.LaunchTypes ?? new List<string>()).Any(lt => string.Equals(lt, f.LaunchType, StringComparison.OrdinalIgnoreCase)))
            return false;
        return true;
    }

    /// <summary>Все теги, реально проставленные на непустых (не удалённых, активных) версиях —
    /// для выпадающего списка тегов в фильтрах поиска. Отличается от GetAllTags(): тот отдаёт
    /// справочник целиком, включая теги, которые ещё никому не поставили.</summary>
    public List<string> GetTagsInUse()
    {
        var tags = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var row in SearchIndex().Where(r => !FwStatus.IsRolledBack(r.Status)))
            foreach (var tag in TagString.Parse(row.Tags))
                tags.Add(tag);
        return tags.ToList();
    }

    /// <summary>Same token-matching approach as <see cref="SearchFwVersionsByTokens"/>, applied to
    /// uploaded parameter files (matched by group/subtype/manufacturer/filename/tags).</summary>
    public List<ParamFile> SearchParamFilesByTokens(IReadOnlyList<string> tokens, bool exactWord = false)
    {
        var qTokens = tokens.Where(t => !string.IsNullOrEmpty(t) && t.Length >= 2)
            .Select(t => t.ToUpperInvariant()).ToArray();
        if (qTokens.Length == 0) return new();

        var files = GetParamFiles();

        int Score(ParamFile f)
        {
            var fields = new[] { f.GroupName, f.SubtypeName, f.FolderName, f.Manufacturer, f.Filename };
            var tags = TagString.Parse(f.Tags);

            int score = qTokens.Count(token => fields.Any(field => TokenMatches(token, field, exactWord)));
            score += qTokens.Count(token => tags.Any(t => TokenMatches(token, t, exactWord))) * 2;
            return score;
        }

        return files.Select(f => (File: f, Score: Score(f)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Select(x => x.File)
            .ToList();
    }

    /// <summary>Найденный ДОКУМЕНТ-таблица параметров.
    ///
    /// <paramref name="Rows"/> — те строки последней живой редакции, которые совпали с запросом. Они
    /// нужны не для красоты: наладчик ищет «P0-10» или «максимальная частота», и ответ «нашёлся
    /// документ „Задание Modbus“» без строки, из-за которой он нашёлся, заставляет открывать документ
    /// и искать глазами заново.</summary>
    public record ParamTableHit(ParamTable Table, int Score, List<ParamTableRow> Rows, string Subtypes);

    /// <summary>Поиск по документам-таблицам параметров: название, теги, производитель, имя файла —
    /// и СОДЕРЖИМОЕ последней живой редакции (код настройки, название параметра, описание).
    ///
    /// Содержимое здесь главное. Просьба владельца была дословной: «наладчик на объекте должен
    /// находить нужную таблицу», а ищет он не по названию документа (его он не помнит), а по коду
    /// параметра или по тому, как параметр называется в аппарате.
    ///
    /// Ищем по ПОСЛЕДНЕЙ живой редакции, а не по всем сразу: прежние редакции — прошлое, и находка
    /// в снятом два года назад значении сбивала бы с толку. Какая редакция последняя, решает
    /// ParamTableNumbering (по времени, а не по хранимому номеру — тот присвоила чужая машина).</summary>
    public List<ParamTableHit> SearchParamTablesByTokens(IReadOnlyList<string> tokens, bool exactWord = false)
    {
        var qTokens = tokens.Where(t => !string.IsNullOrEmpty(t) && t.Length >= 2)
            .Select(t => t.ToUpperInvariant()).ToArray();
        if (qTokens.Length == 0) return new();

        var hits = new List<ParamTableHit>();
        foreach (var table in GetParamTables())
        {
            if (table.Id is not int tableId) continue;

            // Привязка к шкафам — ЧЕРЕЗ ParamTableBinding.Of, а не по файлу: у свободной таблицы
            // (в бете такие и заводятся) файла нет, и привязка живёт её собственным полем. Раньше
            // здесь стоял разбор по файлу, и у свободных таблиц колонка «Шкафы» в выдаче была
            // пустой всегда — ровно то, из-за чего таблица «не находится там, где её ищут».
            var links = Services.ParamTableBinding.Of(this, table).Links;
            var subtypes = string.Join(", ", links.Select(l => l.Display));

            // Тип и подтип шкафа ищутся наравне с названием и производителем: наладчик спрашивает
            // «параметры ПЧ на ПЖ 2.0», а не «документ по имени». Поиск по прошивкам по этим же
            // полям и идёт (см. SearchableTextOf), и расходиться с ним здесь незачем.
            var head = new[] { table.Name, table.Manufacturer, table.Filename }
                .Concat(links.Select(l => l.GroupName))
                .Concat(links.Select(l => l.SubtypeName))
                .ToArray();
            var tags = TagString.Parse(table.Tags);

            // Веса: название/производитель/имя файла — 2, теги — 3, содержимое — 1. Документ,
            // НАЗВАННЫЙ искомым словом, обязан стоять выше документа, где это слово просто
            // встречается в сорока строках; тег ставят руками, и он точнее всего остального.
            var score = qTokens.Count(token => head.Any(field => TokenMatches(token, field, exactWord))) * 2;
            score += qTokens.Count(token => tags.Any(t => TokenMatches(token, t, exactWord))) * 3;

            var matched = BestMatchingRows(LatestParamTableRows(tableId), qTokens, exactWord);
            // Счёт по строкам — ОДИН РАЗ НА СЛОВО, а не по числу совпавших строк: иначе таблица на
            // сорок строк перебивала бы точное попадание в название просто своим размером.
            score += qTokens.Count(token => matched.Any(r => RowMatches(r, token, exactWord)));

            if (score == 0) continue;

            hits.Add(new ParamTableHit(table, score, matched, subtypes));
        }

        return hits
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.Table.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private bool RowMatches(ParamTableRow row, string token, bool exactWord) =>
        TokenMatches(token, row.Code, exactWord)
        || TokenMatches(token, row.Title, exactWord)
        || TokenMatches(token, row.Description, exactWord);

    /// <summary>Какие строки показать как «вот из-за чего нашлось».
    ///
    /// ⚠️ <b>Код настройки разбивается на слова.</b> SearchService.Normalize считает дефис
    /// разделителем (иначе не нашлись бы «НГР-2.0» и «НГР 2 0» одним запросом), поэтому «P0-10»
    /// приходит сюда двумя словами — «P0» и «10». Отдай мы все строки, где встретилось хоть одно,
    /// и на запрос «P0-10» человек получил бы весь блок P0-xx.
    ///
    /// Правило: если есть строки, совпавшие со ВСЕМИ словами запроса, показываем только их. Нет
    /// таких — берём те, что совпали с наибольшим числом слов.</summary>
    private List<ParamTableRow> BestMatchingRows(List<ParamTableRow> rows, string[] tokens, bool exactWord)
    {
        var scored = rows
            .Select(r => (Row: r, Hits: tokens.Count(t => RowMatches(r, t, exactWord))))
            .Where(x => x.Hits > 0)
            .ToList();
        if (scored.Count == 0) return new();

        var best = scored.Max(x => x.Hits);
        return scored.Where(x => x.Hits == best).Select(x => x.Row).ToList();
    }

    /// <summary>Строки последней ЖИВОЙ редакции документа — то, что документ означает сегодня.</summary>
    public List<ParamTableRow> LatestParamTableRows(int tableId)
    {
        var latest = Services.ParamTableNumbering.LiveRevisions(this, tableId).FirstOrDefault();
        return latest?.Id is int revisionId ? GetParamTableRows(revisionId) : new();
    }
}
