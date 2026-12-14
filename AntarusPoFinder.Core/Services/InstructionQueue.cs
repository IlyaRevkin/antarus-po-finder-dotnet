using System;
using System.Collections.Generic;
using System.Linq;
using AntarusPoFinder.Core.Domain;

namespace AntarusPoFinder.Core.Services;

/// <summary>Состояние документа определено только после успешной проверки доступного диска.</summary>
public static class InstructionQueue
{
    public const string SkipKeyPrefix = "instruction_queue_skip_";

    public static string? SkipKey(FwVersionRecord version)
    {
        var id = version.SyncId?.Trim();
        return string.IsNullOrEmpty(id) || id.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_')
            ? null : SkipKeyPrefix + id;
    }

    public static string State(bool diskAvailable, bool hasDocument, bool skipped) =>
        !diskAvailable ? "Диск недоступен" : hasDocument ? "Есть инструкция" : skipped ? "Пропущено" : "Нужно написать";
}
