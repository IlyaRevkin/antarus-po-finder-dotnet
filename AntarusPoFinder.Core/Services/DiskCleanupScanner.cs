using System.Collections.Generic;
using System.IO;
using System.Linq;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Поиск мусора и неправильно лежащих файлов на диске прошивок. Просьба была такая:
/// «надо сделать чистильщика который будет искать мусорные файлы не подходящие под структуру и
/// предлагать переименовать как они должны быть или удалить»; его же пример — файл
/// <c>пж_smh5_4.36.psl</c> в папке <c>…\SMH5\1.0.0005.0001\Прошивка</c> должен предлагаться к
/// переименованию в <c>1.0.0005.0001.psl</c>, а лежащий рядом файл инструкции — убираться оттуда.
///
/// <b>Чем это отличается от <see cref="DiskLayoutMigrator"/>.</b> Мигратор — разовая операция «привести
/// весь диск к правилам», она работает ПАПКАМИ и включается галочками. Здесь наоборот: пофайловый
/// список находок, каждая со своим объяснением и своим действием, которое человек подтверждает или
/// меняет по строке. Общее у них — архитектура (<see cref="Plan"/> ничего не трогает,
/// <see cref="Apply"/> идемпотентен и продолжаем) и переименование файла прошивки: каноническое имя
/// строит <see cref="FirmwareNaming.BuildFirmwareFilename"/>, а само переименование делает
/// <see cref="DiskLayoutMigrator.Apply"/> — второй реализации ни того, ни другого в проекте быть не
/// должно (см. <see cref="PlanRename"/>).
///
/// <b>Главное свойство — не съесть нужное.</b> отдельно оговаривалось продумать, «чтобы svg или какие-то
/// файлы для работы плк которые шьются не бинарником как кинко или овен в мусор не улетели». Отсюда
/// четыре правила, и они важнее полноты находок:
/// <list type="number">
/// <item><description>расширение из любого белого списка БД (ПЛК, HMI, схемы) — НИКОГДА не мусор;</description></item>
/// <item><description>файл, на который ссылается запись в базе, — не мусор и не переименовывается
/// «вслепую»: переименование такого файла обязано идти вместе с правкой filename/executable_hint
/// (см. <see cref="Finding.RecordPaths"/> и колбэк <c>renamed</c> у <see cref="Apply"/>);</description></item>
/// <item><description>всё внутри папки проекта (подпапки в «Прошивка\») не разбирается по файлам
/// вовсе — проект это единое целое, и лежащий в нём .svg или ресурс KINCO нас не касается;</description></item>
/// <item><description>«удалить» предлагается ТОЛЬКО по закрытому списку служебного мусора
/// (<see cref="JunkNames"/>/<see cref="JunkExtensions"/>). Всё незнакомое уходит в
/// <see cref="Issue.NeedsDecision"/> без предложенного действия: ошибка в сторону «оставить» здесь
/// всегда дешевле.</description></item>
/// </list>
///
/// По умолчанию отмечены галочкой только безвредные операции — переименование и перенос; «удалить»
/// человек отмечает сам (<see cref="Finding.Selected"/>).</summary>
public static class DiskCleanupScanner
{
    /// <summary>Что не так с файлом.</summary>
    public enum Issue
    {
        /// <summary>Файл прошивки назван не по правилу «имя файла = имя папки версии».</summary>
        FirmwareName,

        /// <summary>Файл (или папка проекта) лежит не там, где положено раскладке версии.</summary>
        WrongFolder,

        /// <summary>Служебный мусор по закрытому списку — к структуре диска отношения не имеет.</summary>
        Junk,

        /// <summary>Непонятный файл: ни в белых списках, ни в базе. Действие не предлагается —
        /// решает человек.</summary>
        NeedsDecision,
    }

    public enum Act { None, Rename, Move, Delete }


    public sealed class Finding
    {
        public Issue Issue { get; init; }

        /// <summary>Полный путь находки. Для <see cref="IsFolder"/> — папка проекта целиком.</summary>
        public string Path { get; init; } = "";

        /// <summary>Куда переименовать/перенести. Пусто у удаления и у «нужно решить».</summary>
        public string Target { get; init; } = "";

        public bool IsFolder { get; init; }

        /// <summary>Папка версии, к которой относится находка — нужна интерфейсу для группировки и
        /// журналу, чтобы по строке было понятно, о какой версии речь.</summary>
        public string VersionDir { get; init; } = "";
        public string VersionRaw { get; init; } = "";

        /// <summary>По-русски: ПОЧЕМУ предложено именно это. Показывается в колонке «что не так» —
        /// человек подтверждает операцию, а не гадает, что программа задумала.</summary>
        public string Reason { get; init; } = "";

        /// <summary>Что предлагается сделать. Изменяемое: человек вправе поменять действие по
        /// строке (например, решить, что незнакомый файл всё-таки мусор).</summary>
        public Act Action { get; set; }

        /// <summary>Отмечена ли строка к выполнению. По умолчанию true только у переименования и
        /// переноса — удаление отмечает человек.</summary>
        public bool Selected { get; set; }

        /// <summary>Какие действия вообще допустимы для этой находки — из чего интерфейс собирает
        /// выпадающий список. Перенос «куда-нибудь ещё» здесь не предлагается: цель вычислена
        /// правилами раскладки, и выбирать её вручную было бы уже не чисткой, а файловым менеджером.</summary>
        public IReadOnlyList<Act> AllowedActions => Issue switch
        {
            Issue.FirmwareName => new[] { Act.Rename, Act.None },
            Issue.WrongFolder => new[] { Act.Move, Act.None },
            Issue.Junk => new[] { Act.Delete, Act.None },
            _ => new[] { Act.None, Act.Delete },
        };

        /// <summary>ok / skip / error — заполняется в <see cref="Apply"/>.</summary>
        public string Status { get; set; } = "";
        public string Error { get; set; } = "";

        /// <summary>Операция мигратора, стоящая за переименованием прошивки. Само переименование
        /// выполняет он же — здесь мы только показываем и подтверждаем (см. док класса).</summary>
        internal DiskLayoutMigrator.Op? Rename { get; init; }

        /// <summary>Значения <c>disk_path</c>, которыми папка версии записана в базе: по ним
        /// вызывающий правит filename/executable_hint после удавшегося переименования. Пусто —
        /// правка базы этой находке не нужна.</summary>
        public IReadOnlyList<string> RecordPaths => Rename?.RecordPaths ?? Array.Empty<string>();

        public string OldName => System.IO.Path.GetFileName(Path);
        public string NewName => Target.Length > 0 ? System.IO.Path.GetFileName(Target) : "";

        public string IssueLabel => Issue switch
        {
            Issue.FirmwareName => "Имя не по правилу",
            Issue.WrongFolder => "Не в своей папке",
            Issue.Junk => "Служебный мусор",
            _ => "Нужно решить",
        };

        public static string ActionLabel(Act action) => action switch
        {
            Act.Rename => "Переименовать",
            Act.Move => "Перенести",
            Act.Delete => "Удалить",
            _ => "Ничего не делать",
        };
    }

    /// <param name="Versions">Те же записи, что показывает вкладка «Прошивки» (вместе с архивными) —
    /// именно они задают, где папки версий и какое имя у файла должно быть каноническим. Обход идёт
    /// по ним, а не по всему дереву диска: папка, о которой база не знает, — это находка для досмотра
    /// диска (HierarchyService), а не для чистильщика.</param>
    /// <param name="PlcExtensions">allowed_extensions — расширения проектов/прошивок ПЛК.</param>
    /// <param name="HmiExtensions">allowed_extensions_hmi.</param>
    /// <param name="SchematicExtensions">allowed_extensions_schematic.</param>
    /// <param name="ReferencedPaths">Пути, на которые ссылается база помимо самих версий (файлы
    /// параметров ПЧ/УПП и т.п.). Папка в этом списке защищает всё своё содержимое.</param>
    public sealed record CleanupInput(
        string Root,
        IReadOnlyList<FwVersionRecord> Versions,
        IReadOnlyCollection<string> PlcExtensions,
        IReadOnlyCollection<string> HmiExtensions,
        IReadOnlyCollection<string> SchematicExtensions,
        IReadOnlyCollection<string> ReferencedPaths);

    /// <param name="Skipped">Почему часть диска осталась неразобранной — то же назначение, что и у
    /// <see cref="DiskLayoutMigrator.MigrationPlan.Skipped"/>: человек должен видеть не только
    /// находки, но и места, куда чистильщик сознательно не полез.</param>
    public sealed record CleanupPlan(IReadOnlyList<Finding> Findings, IReadOnlyList<string> Skipped)
    {
        /// <summary>Корень диска прошивок, по которому план построен. Нужен не для показа, а для
        /// <see cref="Apply"/>: чистка УДАЛЯЕТ файлы, и перед каждой операцией она обязана ещё раз
        /// убедиться, что путь лежит внутри этого корня — см. <see cref="Inside"/>. Пусто (план
        /// собран не через <see cref="Plan"/>) — проверка не делается, поведение как было.</summary>
        public string Root { get; init; } = "";

        public int Count => Findings.Count;
    }

    // ── Планирование (сухой прогон) ──────────────────────────────────────────

    /// <summary>Обход диска без единой правки. Ходит на сетевую шару — звать только из фонового
    /// потока.</summary>
    public static CleanupPlan Plan(CleanupInput input)
    {
        var findings = new List<Finding>();
        var skipped = new List<string>();
        var ctx = new Scope(input);
        var outside = 0;
        // СОСЕДИ ПО ПАПКЕ. У ОПЦ папка названа заявкой и заводским номером шкафа, номер версии в её
        // имя не входит (OpcLayout.FolderName), и несколько сборок под один шкаф записаны одной и
        // той же disk_path. Обход идёт по ПАПКАМ и берёт первую запись (DiskLayoutMigrator.VersionDirs),
        // поэтому файл соседней сборки выглядел бы для чистильщика либо прошивкой с неправильным
        // именем, либо незнакомым файлом — и попадал в список предложений. Он там не нужен: имя ему
        // дала сама программа (см. VersionFileMatch).
        var neighbours = NeighbourVersions(input.Versions);

        // Папки версий берём тем же обходом, что и перестройка диска (DiskLayoutMigrator.VersionDirs):
        // одна папка на несколько записей, переименованная папка находится соседом.
        foreach (var (dir, record, dbPaths) in DiskLayoutMigrator.VersionDirs(
                     new DiskLayoutMigrator.MigrationInput(input.Root, input.Versions,
                         new DiskLayoutMigrator.MigrationOptions(false))))
        {
            // Обход идёт по disk_path из базы, а он туда попадает в том числе синхронизацией с чужих
            // машин — то есть значение это не наше и указывать может куда угодно, хоть в «Мои
            // документы», хоть в системную папку. Мигратор от этого не страдает (он только двигает
            // файлы внутри самой папки версии), а чистильщик ПРЕДЛАГАЕТ УДАЛЯТЬ, и предложить он
            // должен только то, что лежит на диске прошивок. Заодно это ловит и обычную опечатку в
            // пути, которую иначе видно не было бы.
            if (!Inside(input.Root, dir)) { outside++; continue; }
            ScanVersion(dir, record, dbPaths, ctx, findings, skipped,
                neighbours.TryGetValue(dir, out var sameFolder) ? sameFolder : Array.Empty<string>());
        }

        if (outside > 0)
            skipped.Add($"Папок версий вне диска прошивок: {outside} — не разбирались. " +
                        "У этих записей путь в базе указывает мимо корня диска (Настройки → Сетевые диски).");

        return new CleanupPlan(findings, skipped) { Root = input.Root };
    }

    /// <summary>Какие номера версий записаны в каждую папку диска. Одна папка на несколько записей —
    /// обычное дело: конфигурации шкафа делят файлы, а у ОПЦ в одной папке лежат разные сборки под
    /// один шкаф. Ключ — та же папка, по которой идёт обход (<see cref="FirmwareDiskPresence.ResolveVersionDir"/>).</summary>
    private static Dictionary<string, List<string>> NeighbourVersions(IEnumerable<FwVersionRecord> versions)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in versions)
        {
            var dir = FirmwareDiskPresence.ResolveVersionDir(v.DiskPath, v.VersionRaw);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrWhiteSpace(v.VersionRaw)) continue;
            if (!map.TryGetValue(dir, out var list)) map[dir] = list = new List<string>();
            if (!list.Contains(v.VersionRaw, StringComparer.OrdinalIgnoreCase)) list.Add(v.VersionRaw);
        }
        return map;
    }

    /// <summary>Путь лежит внутри корня диска прошивок (или это сам корень). Сравнение по полному
    /// пути и без учёта регистра — Windows. Пустой корень означает «проверять нечем»: так ведёт себя
    /// план, собранный не через <see cref="Plan"/> (тесты), и запрещать ему всё подряд нельзя.</summary>
    private static bool Inside(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(root)) return true;
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            var rooted = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            return string.Equals(full, rooted, StringComparison.OrdinalIgnoreCase)
                   || full.StartsWith(rooted + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            // Путь не разбирается (недопустимые символы пришли из базы) — трогать такое нельзя.
            return false;
        }
    }

    /// <summary>Переименование файла прошивки в каноническое имя. Само правило не переписывается —
    /// имя строит <see cref="FirmwareNaming.BuildFirmwareFilename"/>, а выполняет операцию
    /// <see cref="DiskLayoutMigrator.Apply"/> (там разобран случай «различие только в регистре»,
    /// который на Windows обычным File.Move не делается), поэтому здесь и рождается его
    /// <see cref="DiskLayoutMigrator.Op"/>.
    ///
    /// <b>Чем предохранитель отличается от мигратора.</b> Мигратор отказывается переименовывать в
    /// любой папке, где больше одного файла: он в базу не ходит и отличить прошивку от лежащего
    /// рядом документа не может. Чистильщик белые списки расширений знает, поэтому «прошивка +
    /// забытая рядом инструкция» для него не многофайловая папка, а один файл прошивки и одна
    /// находка «не в своей папке» — ровно тот случай, с которого просьба и началась. Смысл самого
    /// предохранителя сохранён: два РАЗНЫХ файла с расширениями из белых списков (ПЛК рядом с
    /// панелью) — по-прежнему отказ, потому что какой из них «главный», знает только
    /// executable_hint, а он у коллег импортом не обновляется.</summary>
    private static DiskLayoutMigrator.Op? PlanRename(string dir, FwVersionRecord record,
        IReadOnlyList<string> dbPaths, VersionScope ctx, List<string> skipped,
        IReadOnlyList<string> neighbourVersions)
    {
        var folder = VersionLayout.IsNewLayout(dir) ? VersionLayout.FirmwareFolder(dir) : dir;
        var candidates = TopLevelFiles(folder)
            .Where(f => !ctx.Untouchable(f) && !LooksLikeInstruction(f) && ctx.Whitelisted(f))
            // Файл СОСЕДНЕЙ сборки того же шкафа — не кандидат: он назван по своей версии, и это
            // правильное имя, а не ошибка (см. VersionFileMatch). Без этого папка ОПЦ с двумя
            // сборками либо уходила в «файлов прошивки 2 — имя не трогаем», либо, что хуже, файл
            // соседа получал имя разбираемой версии.
            .Where(f => !VersionFileMatch.BelongsToAnotherVersion(f, record.VersionRaw, neighbourVersions))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidates.Count == 0) return null;
        if (candidates.Count > 1)
        {
            skipped.Add($"{record.DisplayVersion}: файлов прошивки {candidates.Count} — имя не трогаем " +
                        "(в многофайловой папке оно привязано к подсказке «чем открывать»)");
            return null;
        }

        // ⚠️ Рядом лежат подпапки — это не одинокий файл, а ДЕРЕВО проекта: исполняемый файл плюс
        // драйверы, библиотеки и ресурсы. Среда разработки связывает их по имени исполняемого файла
        // (папка «<имя>_files», ссылки внутри проекта и т.п.), и переименование в каноническое имя
        // эту связь рвёт: проект открывается, а дополнений и драйверов не находит.
        //
        // Прежняя защита считала только ФАЙЛЫ верхнего уровня, поэтому дерево проекта — один файл
        // плюс подпапки — под неё не попадало, и имя менялось. Отсюда жалоба: «переименовывание
        // исполняемого ломает логику, что HMI, что ПЛК не могут найти дополнения и драйвера».
        //
        // Служебные папки раскладки («Прошивка», «Инструкция», «HMI»…) не в счёт: они наши, а не
        // часть проекта, и к имени файла отношения не имеют.
        //
        // Второй признак того же правила — «файл назван так же, как папка». Он появился позже, по
        // жалобе про KINCO: «ты переименовываешь файл, а папка старой остаётся, и он из-за
        // расхождения названий не может найти расширения». Оба признака живут одним местом —
        // ProjectTree, — чтобы чистильщик, перестройка диска и копия версии отвечали одинаково.
        var why = ProjectTree.WhyRenameWouldBreak(candidates[0]);
        if (why is not null)
        {
            skipped.Add($"{record.DisplayVersion}: {why}");
            return null;
        }

        var number = FwVersionNumber.Parse(record.VersionRaw);
        if (number is null)
        {
            skipped.Add($"{record.DisplayVersion}: номер версии не разбирается — каноническое имя не построить");
            return null;
        }

        var current = candidates[0];
        var canonical = FirmwareNaming.BuildFirmwareFilename(
            number, Path.GetExtension(current), record.RequestNum, record.CabinetSn);
        if (string.Equals(Path.GetFileName(current), canonical, StringComparison.Ordinal)) return null;

        return new DiskLayoutMigrator.Op
        {
            Kind = DiskLayoutMigrator.OpKind.RenameFirmware,
            Source = current,
            Target = Path.Combine(folder, canonical),
            VersionDir = dir,
            RecordPaths = dbPaths.Count > 0 ? dbPaths : new List<string> { dir },
            Note = $"{Path.GetFileName(current)} → {canonical}",
        };
    }

    private static void ScanVersion(string dir, FwVersionRecord record, IReadOnlyList<string> dbPaths,
        Scope scope, List<Finding> findings, List<string> skipped, IReadOnlyList<string> neighbourVersions)
    {
        var ctx = scope.For(dbPaths);
        var rename = PlanRename(dir, record, dbPaths, ctx, skipped, neighbourVersions);
        var renames = new Dictionary<string, DiskLayoutMigrator.Op>(StringComparer.OrdinalIgnoreCase);
        if (rename is not null) renames[rename.Source] = rename;

        var newLayout = VersionLayout.IsNewLayout(dir);
        var firmwareFolder = VersionLayout.FirmwareFolder(dir);

        // Корень папки версии. У неперестроенной версии файлы прошивки лежат именно здесь и это
        // нормально (режим совместимости VersionLayout) — переносить их некуда, пока «Прошивка\» нет.
        foreach (var file in TopLevelFiles(dir))
        {
            if (ctx.Untouchable(file)) continue;
            if (VersionFileMatch.BelongsToAnotherVersion(file, record.VersionRaw, neighbourVersions)) continue;
            var finding = ClassifyRoot(file, dir, record, ctx, renames, newLayout, firmwareFolder);
            if (finding is not null) findings.Add(finding);
        }

        // Папки в корне версии: «Прошивка» и четыре папки документов — свои, всё остальное похоже на
        // проект ПЛК, оставленный в корне (тот самый «plc» рядом с файлом прошивки). Спорную «hmi»
        // (так называется подпапка проектов, где программа ПЛК и панель лежат вместе) разбирает
        // VersionLayout — одно правило и для перестройки диска, и для чистильщика.
        // IsLink и здесь: символическая ссылка/junction ВЫГЛЯДИТ подпапкой версии, а ведёт куда
        // угодно — предложить «перенести» её значит предложить утащить чужое дерево.
        if (newLayout && !IsLink(dir))
            foreach (var sub in VersionLayout.StrayProjectFolders(dir))
            {
                var name = Path.GetFileName(sub);
                if (IsLink(sub) || ctx.Referenced(sub)) continue;
                findings.Add(new Finding
                {
                    Issue = Issue.WrongFolder,
                    Path = sub,
                    Target = Path.Combine(firmwareFolder, name),
                    IsFolder = true,
                    VersionDir = dir,
                    VersionRaw = record.VersionRaw,
                    Action = Act.Move,
                    Selected = true,
                    Reason = $"Папка «{name}» в корне версии похожа на проект ПЛК. Все файлы прошивки " +
                             $"версии живут в «{VersionLayout.FirmwareFolderName}» — там их ищет программа."
                             + (string.Equals(name, HierarchyFolders.Hmi, StringComparison.OrdinalIgnoreCase)
                                 ? " Это подпапка проекта, а не папка панели версии: рядом лежит вторая его " +
                                   "половина, а свою копию проекта панели программа кладёт папкой " +
                                   $"«{record.VersionRaw}{HmiProjectFormat.StoredFolderSuffix}»."
                                 : ""),
                });
            }

        // «Прошивка\»: файлы верхнего уровня. Внутрь подпапок не заходим вовсе — проект это единое
        // целое, и разбирать его по файлам чистильщик не вправе.
        if (newLayout)
            foreach (var file in TopLevelFiles(firmwareFolder))
            {
                if (ctx.Untouchable(file)) continue;
                // Файл соседней сборки того же шкафа разбирает ЕЁ запись, а не эта.
                if (VersionFileMatch.BelongsToAnotherVersion(file, record.VersionRaw, neighbourVersions)) continue;
                var finding = ClassifyFirmwareFolder(file, dir, record, ctx, renames);
                if (finding is not null) findings.Add(finding);
            }

        // Папки документов: только явный служебный мусор. Что за документ лежит в «Карта ВВ» —
        // не наше дело: там законно оказывается что угодно, от .xlsx до скана, и объявлять всё это
        // «нужно решить» значило бы завалить список строками, на которые нечего ответить.
        foreach (var slot in VersionLayout.SlotFolderNames)
            foreach (var file in TopLevelFiles(VersionLayout.SlotFolder(dir, slot)))
            {
                if (ctx.Untouchable(file) || ctx.Referenced(file) || ctx.Whitelisted(file)) continue;
                if (JunkReason(file) is not { } reason) continue;
                findings.Add(Junk(file, dir, record, reason));
            }
    }

    private static Finding? ClassifyRoot(string file, string dir, FwVersionRecord record, VersionScope ctx,
        Dictionary<string, DiskLayoutMigrator.Op> renames, bool newLayout, string firmwareFolder)
    {
        if (renames.TryGetValue(file, out var op)) return Rename(op, dir, record);

        // Файл прошивки остался в корне уже перестроенной версии: программа его найдёт (VersionLayout
        // смотрит в обе папки), но лежать ему полагается в «Прошивка».
        if (newLayout && (ctx.Whitelisted(file) || ctx.Referenced(file)))
            return new Finding
            {
                Issue = Issue.WrongFolder,
                Path = file,
                Target = Path.Combine(firmwareFolder, Path.GetFileName(file)),
                VersionDir = dir,
                VersionRaw = record.VersionRaw,
                Action = Act.Move,
                Selected = true,
                Reason = $"Файл прошивки лежит в корне папки версии. После перестройки диска все они " +
                         $"собираются в «{VersionLayout.FirmwareFolderName}».",
            };

        if (ctx.Whitelisted(file) || ctx.Referenced(file)) return null;
        if (JunkReason(file) is { } reason) return Junk(file, dir, record, reason);
        return NeedsDecision(file, dir, record);
    }

    private static Finding? ClassifyFirmwareFolder(string file, string dir, FwVersionRecord record,
        VersionScope ctx, Dictionary<string, DiskLayoutMigrator.Op> renames)
    {
        if (renames.TryGetValue(file, out var op)) return Rename(op, dir, record);

        // Инструкция среди файлов прошивки — ровно второй случай из жалобы. Не удаляем: документ
        // нужный, он просто не на своём месте, и место это в раскладке версии уже есть.
        if (LooksLikeInstruction(file))
        {
            var folder = VersionLayout.SlotFolder(dir, HierarchyFolders.Instructions);
            var canonical = InstructionNaming.BuildFileName(record.VersionRaw, Path.GetExtension(file));
            return new Finding
            {
                Issue = Issue.WrongFolder,
                Path = file,
                Target = Path.Combine(folder, canonical.Length > 0 ? canonical : Path.GetFileName(file)),
                VersionDir = dir,
                VersionRaw = record.VersionRaw,
                Action = Act.Move,
                Selected = true,
                Reason = $"Документ инструкции лежит среди файлов прошивки. Его место — папка " +
                         $"«{HierarchyFolders.Instructions}» версии, откуда его берут карточка выдачи, печать и QR.",
            };
        }

        if (ctx.Whitelisted(file) || ctx.Referenced(file)) return null;
        if (JunkReason(file) is { } reason) return Junk(file, dir, record, reason);
        return NeedsDecision(file, dir, record);
    }

    private static Finding Rename(DiskLayoutMigrator.Op op, string dir, FwVersionRecord record) => new()
    {
        Issue = Issue.FirmwareName,
        Path = op.Source,
        Target = op.Target,
        VersionDir = dir,
        VersionRaw = record.VersionRaw,
        Action = Act.Rename,
        Selected = true,
        Rename = op,
        Reason = $"Имя файла прошивки должно совпадать с именем папки версии: «{op.OldName}» → «{op.NewName}». " +
                 "Тогда по файлу, вырванному из контекста (переслали почтой, скинули на флешку), видно, " +
                 "какой версии он принадлежит.",
    };

    private static Finding Junk(string file, string dir, FwVersionRecord record, string reason) => new()
    {
        Issue = Issue.Junk,
        Path = file,
        VersionDir = dir,
        VersionRaw = record.VersionRaw,
        Action = Act.Delete,
        // Удаление НЕ отмечается по умолчанию — даже опознанный мусор человек подтверждает сам.
        Selected = false,
        Reason = reason,
    };

    private static Finding NeedsDecision(string file, string dir, FwVersionRecord record) => new()
    {
        Issue = Issue.NeedsDecision,
        Path = file,
        VersionDir = dir,
        VersionRaw = record.VersionRaw,
        Action = Act.None,
        Selected = false,
        Reason = $"Расширение «{Ext(file)}» не входит ни в один белый список (ПЛК, HMI, схемы), и в базе " +
                 "на этот файл никто не ссылается. Мусором он от этого не становится: так выглядит и " +
                 "файл ПЛК, который шьётся не бинарником. Решите сами — оставить или удалить.",
    };

    /// <summary>Файл опознан как служебный мусор — возвращается объяснение, иначе null. Проверка
    /// идёт ПОСЛЕ белых списков и ссылок из базы (см. вызовы), поэтому расширение, добавленное
    /// оператором в настройках, всегда перевешивает этот список.</summary>
    /// <summary>Файл опознан как служебный мусор — возвращается объяснение, иначе null. Список
    /// общий с тем, по которому программа решает «это не документ» (см. JunkFiles): разъедься эти
    /// два ответа — и чистильщик предлагал бы удалить файл, который сам же считается инструкцией.
    /// Проверка идёт ПОСЛЕ белых списков и ссылок из базы (см. вызовы), поэтому расширение,
    /// добавленное оператором в настройках, всегда перевешивает.</summary>
    private static string? JunkReason(string file)
    {
        if (JunkFiles.Reason(file) is { } reason) return reason;

        try
        {
            if (new FileInfo(file).Length == 0)
                return $"«{Path.GetFileName(file)}» — пустой файл (0 байт): при копировании на шару оборвалась запись.";
        }
        catch (Exception)
        {
            // Файл не прочитался (шара отвалилась, файл занят) — мусором его не объявляем.
        }
        return null;
    }

    /// <summary>Файл, чьё имя само говорит, что это инструкция. Список признаков закрытый и узкий:
    /// «какой-то .pdf в папке прошивки» инструкцией не считается и уезжает в «нужно решить» — вдруг
    /// это схема или паспорт, приложенный к сборке намеренно.</summary>
    private static bool LooksLikeInstruction(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        return name.Contains("инструкц", StringComparison.OrdinalIgnoreCase)
               || name.Contains("руководств", StringComparison.OrdinalIgnoreCase);
    }

    private static string Ext(string file)
    {
        var ext = Path.GetExtension(file);
        return ext.Length > 0 ? ext : "без расширения";
    }

    // ── Что трогать нельзя ───────────────────────────────────────────────────

    /// <summary>Белые списки расширений и пути, занятые базой, — посчитанные один раз на весь прогон.
    ///
    /// <b>Ни одного обращения к диску.</b> Соблазн есть: проверить <c>Directory.Exists</c> у каждого
    /// пути из базы и защищать папки целиком по префиксу. Но записей о прошивках тысячи, диск сетевой,
    /// и это была бы тысяча лишних round-trip'ов ЕЩЁ ДО того, как чистильщик начнёт работать —
    /// проверка диска и так идёт минуты. Поэтому «файл под защищённой папкой» узнаётся подъёмом по
    /// родителям (папка-вложение сама лежит в этом же множестве), а имена файлов из
    /// <c>filename/executable_hint</c> сверяются в пределах своей папки версии — см.
    /// <see cref="For"/>.</summary>
    private sealed class Scope
    {
        private readonly HashSet<string> _extensions = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Абсолютные пути, занятые базой: вложения версий (HMI-проект, карты, инструкция)
        /// и файлы параметров ПЧ/УПП. Путь может оказаться и файлом, и папкой — разбирать это по
        /// диску не нужно, см. <see cref="ReferencedPath"/>.</summary>
        private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Имена файлов, на которые ссылаются записи, — по значению их <c>disk_path</c>.
        /// В базе имя хранится без пути, а лежать файл может и в «Прошивка\», и в корне версии
        /// (режим совместимости), поэтому сверяем именно имя, а не собранный путь.</summary>
        private readonly Dictionary<string, HashSet<string>> _namesByDiskPath = new(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> NoNames = new(StringComparer.OrdinalIgnoreCase);

        public Scope(CleanupInput input)
        {
            foreach (var ext in input.PlcExtensions.Concat(input.HmiExtensions).Concat(input.SchematicExtensions))
            {
                var e = (ext ?? "").Trim().TrimStart('.');
                if (e.Length > 0) _extensions.Add("." + e);
            }

            foreach (var v in input.Versions)
            {
                foreach (var name in new[] { v.Filename, v.ExecutableHint, v.HmiExecutableHint })
                    AddName(v.DiskPath, name);
                foreach (var path in new[] { v.HmiPath, v.InstructionsPath, v.IoMapPath, v.ModbusMapPath })
                    AddPath(path);
            }

            foreach (var path in input.ReferencedPaths) AddPath(path);
        }

        private void AddName(string? diskPath, string? name)
        {
            if (string.IsNullOrWhiteSpace(diskPath) || string.IsNullOrWhiteSpace(name)) return;
            var key = Full(diskPath);
            if (key is null) return;
            if (!_namesByDiskPath.TryGetValue(key, out var names))
                _namesByDiskPath[key] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            names.Add(Path.GetFileName(name!));
        }

        private void AddPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (Full(path) is { } full) _paths.Add(full);
        }

        /// <summary>Взгляд на защиту с точки зрения ОДНОЙ папки версии: к общим спискам добавляются
        /// имена файлов, записанные у всех строк базы, которые указывают на эту папку. Путей у одной
        /// папки бывает несколько — конфигурации шкафа делят файлы, а у части строк disk_path успел
        /// устареть (см. DiskLayoutMigrator.VersionDirs).</summary>
        public VersionScope For(IReadOnlyList<string> diskPaths)
        {
            HashSet<string>? names = null;
            foreach (var path in diskPaths)
            {
                if (Full(path) is not { } key) continue;
                if (!_namesByDiskPath.TryGetValue(key, out var found)) continue;
                if (names is null) names = new HashSet<string>(found, StringComparer.OrdinalIgnoreCase);
                else names.UnionWith(found);
            }
            return new VersionScope(this, names ?? NoNames);
        }

        /// <summary>Расширение файла есть в одном из белых списков БД.</summary>
        public bool Whitelisted(string file) => _extensions.Contains(Path.GetExtension(file));

        /// <summary>Путь занят базой — сам или любым из своих родителей. Подъём по родителям и
        /// заменяет проверку «а это папка?»: вложение папкой (HMI-проект, сканы инструкции) лежит в
        /// том же множестве, и файл внутри него находит его как своего предка.</summary>
        public bool ReferencedPath(string path)
        {
            var full = Full(path);
            while (!string.IsNullOrEmpty(full))
            {
                if (_paths.Contains(full!)) return true;
                full = Path.GetDirectoryName(full);
            }
            return false;
        }

        /// <summary>Файл, который чистильщик не рассматривает вообще: CHANGELOG.md (его читает досмотр
        /// диска по фиксированному пути), ярлыки (их кладут для коллег со старым клиентом) и заглушка
        /// «Инструкция в разработке» — у неё своё имя и свой смысл, убирает её появление настоящего
        /// документа, а не чистка.</summary>
        public bool Untouchable(string file) =>
            VersionLayout.IsServiceFile(file) || InstructionStub.IsStub(file);

        private static string? Full(string path)
        {
            try { return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar); }
            catch (Exception) { return null; }
        }
    }

    /// <summary>Защита в пределах одной папки версии — то, чем пользуется разбор файлов.</summary>
    private readonly struct VersionScope
    {
        private readonly Scope _scope;
        private readonly HashSet<string> _names;

        public VersionScope(Scope scope, HashSet<string> names)
        {
            _scope = scope;
            _names = names;
        }

        public bool Whitelisted(string file) => _scope.Whitelisted(file);
        public bool Untouchable(string file) => _scope.Untouchable(file);

        /// <summary>На путь ссылается запись в базе: по имени файла внутри этой папки версии либо по
        /// абсолютному пути вложения.</summary>
        public bool Referenced(string path) =>
            _names.Contains(Path.GetFileName(path)) || _scope.ReferencedPath(path);
    }

    // ── Выполнение ──────────────────────────────────────────────────────────

    /// <summary>Выполняет отмеченные находки. Свойства те же, что у <see cref="DiskLayoutMigrator.Apply"/>,
    /// и по тем же причинам: занятая цель не перезаписывается, ошибка на одном файле не роняет
    /// остальные, повторный прогон <see cref="Plan"/> после этого не находит ничего.</summary>
    /// <param name="renamed">Зовётся после КАЖДОГО удавшегося переименования файла прошивки —
    /// вызывающий правит filename/executable_hint у всех записей этой папки (Finding.RecordPaths,
    /// OldName, NewName). Без этого база осталась бы с именем файла, которого на диске уже нет.</param>
    /// <param name="progress">Сколько операций выполнено — для индикатора; зовётся из рабочего потока.</param>
    public static CleanupPlan Apply(CleanupPlan plan, Action<Finding>? renamed, Action<int, int>? progress = null)
    {
        var todo = plan.Findings.Where(f => f.Selected && f.Action != Act.None).ToList();
        var total = todo.Count;
        var done = 0;

        // Переименования отдаём мигратору целиком, одним подпланом: там уже разобран случай
        // «различие только в регистре» (старые имена писались заглавными), который на Windows
        // обычным File.Move не делается.
        var renames = todo.Where(f => f.Action == Act.Rename && f.Rename is not null).ToList();
        if (renames.Count > 0)
        {
            var byOp = renames.ToDictionary(f => f.Rename!, f => f);
            DiskLayoutMigrator.Apply(
                new DiskLayoutMigrator.MigrationPlan(renames.Select(f => f.Rename!).ToList(), Array.Empty<string>()),
                op => renamed?.Invoke(byOp[op]));
            foreach (var f in renames)
            {
                f.Status = f.Rename!.Status;
                f.Error = f.Rename!.Error;
                progress?.Invoke(++done, total);
            }
        }

        foreach (var f in todo.Where(f => f.Action != Act.Rename))
        {
            try
            {
                // Последняя проверка перед необратимым действием. План строит Plan(), и там путь уже
                // проверен — но между «проверить диск» и «применить отмеченное» проходит время, план
                // публичный, а цена ошибки здесь — удалённый файл вне диска прошивок. Проверка стоит
                // одного разбора пути на операцию.
                f.Status = !Inside(plan.Root, f.Path) || (f.Target.Length > 0 && !Inside(plan.Root, f.Target))
                    ? "skip"
                    : f.Action switch
                    {
                        Act.Move => Move(f) ? "ok" : "skip",
                        Act.Delete => Delete(f.Path) ? "ok" : "skip",
                        _ => "skip",
                    };
            }
            catch (Exception ex)
            {
                f.Status = "error";
                f.Error = ex.Message;
            }
            progress?.Invoke(++done, total);
        }

        return plan;
    }

    private static bool Move(Finding f)
    {
        var targetDir = Path.GetDirectoryName(f.Target);
        if (string.IsNullOrEmpty(targetDir)) return false;

        if (f.IsFolder)
        {
            if (!Directory.Exists(f.Path)) return false;
            if (Directory.Exists(f.Target)) return false; // цель занята — чужое не трогаем
            Directory.CreateDirectory(targetDir);
            Directory.Move(f.Path, f.Target);
            return true;
        }

        if (!File.Exists(f.Path)) return false;
        Directory.CreateDirectory(targetDir);

        // Настоящая инструкция едет под каноническим именем, а его в папке уже занимает заглушка
        // «Инструкция в разработке» — она уходит первой, иначе документу под это имя не встать
        // (тот же порядок, что и в DiskLayoutMigrator.RenameInstructionsIn).
        if (LooksLikeInstruction(f.Path)) InstructionStub.RemoveFrom(targetDir);

        if (File.Exists(f.Target)) return false;
        File.Move(f.Path, f.Target);
        return true;
    }

    private static bool Delete(string path)
    {
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    // ── Обход диска ─────────────────────────────────────────────────────────

    private static List<string> TopLevelFiles(string dir)
    {
        try
        {
            if (IsLink(dir)) return new List<string>();
            return Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly).ToList();
        }
        catch (Exception) { return new List<string>(); }
    }

    /// <summary>Папка на самом деле символическая ссылка или junction. Такие обходить нельзя: пути
    /// под ними ВЫГЛЯДЯТ лежащими на диске прошивок (проверка <see cref="Inside"/> их пропускает —
    /// она сравнивает строки, а не то, куда ссылка ведёт), а файлы за ними лежат где угодно.
    /// Символическую ссылку внутри папки версии никто не заводит осознанно, поэтому пропустить её
    /// целиком дешевле и честнее, чем разрешать ссылки на «правильные» цели: цель ссылки проверяется
    /// один раз, а поменять её могут в любой момент после проверки.</summary>
    private static bool IsLink(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch (Exception) { return false; } // не прочитались атрибуты — пусть решает обычный обход
    }
}
