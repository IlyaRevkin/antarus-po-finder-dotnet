using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>План сопоставления копии с реальными записями снимка БД. Ничего не изменяет.</summary>
public static class FirmwareSandboxMatchPlan
{
    public sealed record Entry(FwDiskCandidate Candidate, FirmwareTestContentMatch.Result Match);
    public sealed record Plan(IReadOnlyList<Entry> Entries, IReadOnlyList<string> Errors);

    public static Plan Create(Database snapshot, string localPo, CancellationToken cancellationToken = default,
        Action<int, int>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPo));
        var hierarchy = new HierarchyService(snapshot);
        var plan = FirmwareTestScan.CreatePlan(hierarchy, root);
        var audit = FirmwareTestTreeAudit.Inspect(root, plan, cancellationToken);
        if (!audit.Complete) throw new IOException("Не удалось полностью проверить локальную копию ПО.");
        var scan = HierarchyService.ScanFwDisk(plan);
        if (scan.Errors.Count != 0) throw new IOException("Ошибка чтения локальной копии: " + scan.Errors[0]);
        var source = snapshot.GetAllFwVersionsWithNames(includeArchived: true);
        var result = new List<Entry>();
        var comparison = new FirmwareTestContentMatch.Session();
        progress?.Invoke(0, scan.Candidates.Count);
        foreach (var candidate in scan.Candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (request, serial) = candidate.IsOpc
                ? candidate.OpcMarkers ?? FirmwareNaming.ParseOpcMarkers(candidate.Filename)
                : ("", "");
            var scope = new FirmwareTestContentMatch.Scope(candidate.Target.SubtypeId, candidate.Target.ControllerId,
                candidate.Version.HwVersion, candidate.IsOpc, request, serial, "", "");
            var possible = source.Where(r => r.SubtypeId == scope.SubtypeId && r.ControllerId == scope.ControllerId &&
                r.HwVersion == scope.HwVersion && r.IsOpc == scope.IsOpc &&
                string.Equals(r.RequestNum.Trim(), request.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.CabinetSn.Trim(), serial.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
            FirmwareTestContentMatch.Result match;
            var matches = new List<FwVersionRecord>();
            var primaryMatches = new List<FwVersionRecord>();
            var incomplete = false;
            var ambiguous = false;
            var primaryIncomplete = false;
            var primaryAmbiguous = false;
            foreach (var group in possible.GroupBy(r => (Execution: r.Execution.Trim().ToUpperInvariant(), Config: r.ConfigName.Trim().ToUpperInvariant())))
            {
                var candidates = group.Select(r => new FirmwareTestContentMatch.Candidate(r, r.DiskPath,
                    HasExternalReferences(snapshot, r))).ToArray();
                var checkedScope = scope with { Execution = group.Key.Execution, ConfigName = group.Key.Config };
                var resultForScope = comparison.Find(checkedScope, candidate.VersionDir, candidates);
                if (resultForScope.Kind == FirmwareTestContentMatch.MatchKind.Verified && resultForScope.Record is not null)
                    matches.Add(resultForScope.Record);
                else if (resultForScope.Kind == FirmwareTestContentMatch.MatchKind.Ambiguous) ambiguous = true;
                else if (resultForScope.Reason != "Полное совпадение не найдено.") incomplete = true;
                var primary = comparison.FindPrimary(checkedScope, candidate.VersionDir, candidate.Filename, candidates);
                if (primary.Kind == FirmwareTestContentMatch.MatchKind.PrimaryOnly && primary.Record is not null)
                    primaryMatches.Add(primary.Record);
                else if (primary.Kind == FirmwareTestContentMatch.MatchKind.Ambiguous) primaryAmbiguous = true;
                else if (primary.Reason != "Совпадение главного файла не найдено.") primaryIncomplete = true;
            }
            if (ambiguous || matches.Count > 1)
                match = new(FirmwareTestContentMatch.MatchKind.Ambiguous, null, "Совпало несколько исполнений или конфигураций.");
            else if (matches.Count == 1)
                match = incomplete
                    ? new(FirmwareTestContentMatch.MatchKind.Unknown, null, "Не удалось проверить все исполнения и конфигурации.")
                    : new(FirmwareTestContentMatch.MatchKind.Verified, matches[0], "Полное совпадение единственной записи.");
            else if (primaryAmbiguous || primaryMatches.Count > 1)
                match = new(FirmwareTestContentMatch.MatchKind.Ambiguous, null, "Главный файл совпал с несколькими исходными записями или исполнениями.");
            else if (!primaryIncomplete && primaryMatches.Count == 1)
                match = new(FirmwareTestContentMatch.MatchKind.PrimaryOnly, primaryMatches[0], "Совпал главный файл; сопутствующий комплект не подтверждён.");
            else if (incomplete || primaryIncomplete)
                match = new(FirmwareTestContentMatch.MatchKind.Unknown, null, "Не удалось проверить все исполнения и конфигурации.");
            else
                match = new(FirmwareTestContentMatch.MatchKind.Unknown, null, "Полное совпадение не найдено.");
            // Полный каталог может совпадать, хотя в нём несколько прошивок, а сканер
            // выбрал иной файл, чем запись базы. Совпадение набора не даёт ему чужой статус.
            if (match.Kind == FirmwareTestContentMatch.MatchKind.Verified && match.Record is not null &&
                !FirmwareTestContentMatch.SameUnambiguousPrimary(candidate.VersionDir, candidate.Filename,
                    match.Record.DiskPath, match.Record.Filename))
                match = new(FirmwareTestContentMatch.MatchKind.Unknown, null, "Основной файл не определён однозначно или отличается от записи.");
            // Одинаковое содержимое встречается в разных релизах. Без доказанной карты
            // перенумерации не переносим статус между разными именами версии.
            if (match.Record is not null && !string.Equals(candidate.Version.Raw?.Trim(), match.Record.VersionRaw?.Trim(), StringComparison.OrdinalIgnoreCase))
                match = new(FirmwareTestContentMatch.MatchKind.Unknown, null, "Номер исходной версии отличается; перенумерация не подтверждена.");
            result.Add(new(candidate, match));
            if (result.Count % 20 == 0 || result.Count == scan.Candidates.Count) progress?.Invoke(result.Count, scan.Candidates.Count);
        }
        // Одна исходная запись не может доказать идентичность сразу нескольких папок новой
        // структуры. Иначе разные версии получили бы один SyncId и общий постоянный QR.
        var reused = result.Where(e => (e.Match.Kind is FirmwareTestContentMatch.MatchKind.Verified or FirmwareTestContentMatch.MatchKind.PrimaryOnly) && e.Match.Record?.Id is not null)
            .GroupBy(e => e.Match.Record!.Id!.Value).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        for (var i = 0; i < result.Count; i++)
        {
            var entry = result[i];
            if (entry.Match.Record?.Id is int sourceId && reused.Contains(sourceId))
                result[i] = new Entry(entry.Candidate, new FirmwareTestContentMatch.Result(
                    FirmwareTestContentMatch.MatchKind.Ambiguous, null, "Одна исходная версия совпала с несколькими папками."));
        }
        return new Plan(result, audit.Issues.Select(i => $"{i.Reason}: {i.Path}").ToArray());
    }

    private static bool HasExternalReferences(Database db, FwVersionRecord record)
    {
        // Пока внешние документы и файлы из соседних папок не сопоставлены, статус нельзя переносить.
        if (record.Id is int id && db.CountFwAttachments(id) > 0) return true;
        // Карты и инструкции не являются файлом ПЛК и не определяют его статус. В тестовой БД
        // их пути отдельно привязываются только к существующим файлам зеркала.
        return !string.IsNullOrWhiteSpace(record.HmiPath);
    }
}
