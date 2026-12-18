using AntarusPoFinder.Core.Data;
using AntarusPoFinder.Core.Domain;

internal sealed record ReleasePlan(ModerationQueueItem Item, List<int> DeliveryIds)
{
    public string Title
    {
        get
        {
            var v = Item.Primary;
            return $"{v.VersionRaw} {v.GroupName} {v.SubtypeName} {v.CtrlName}";
        }
    }

    public static List<ReleasePlan> Build(Database db, bool? opc, int limit, out int errors)
    {
        var plan = new List<ReleasePlan>();
        errors = 0;
        foreach (var item in db.GetModerationQueue())
        {
            if (plan.Count == limit) break;
            if (opc.HasValue && item.Records.All(r => r.IsOpc != opc.Value)) continue;
            try
            {
                var ids = db.GetModerationGroupDeliveryIds(item.Ids);
                // За пределами очереди тоже могут оказаться родичи. Нельзя молча выпустить
                // их вопреки фильтру или показать в плане меньше записей, чем изменится.
                var related = ids.Except(item.Ids).Select(id => db.GetFwVersionById(id)
                    ?? throw new InvalidOperationException($"Не найдена связанная запись {id}.")).ToList();
                if (related.Any(r => !r.Released))
                    throw new InvalidOperationException("Есть невыпущенные родичи вне группы очереди.");
                if (opc.HasValue && item.Records.Any(r => r.IsOpc != opc.Value))
                    throw new InvalidOperationException("В одной группе есть ОПЦ и серийные. Разделить выпуск нельзя.");
                plan.Add(new ReleasePlan(item, ids));
            }
            catch (Exception ex)
            {
                errors++;
                Console.Error.WriteLine($"Пропуск {item.Primary.VersionRaw} (id {item.Primary.Id}): {ex.Message}");
            }
        }
        return plan;
    }

    public static void Print(List<ReleasePlan> plan)
    {
        var rows = plan.SelectMany(p => p.Item.Records).ToList();
        Console.WriteLine($"План: групп {plan.Count}, записей {rows.Count}, из них ОПЦ {rows.Count(r => r.IsOpc)}.");
        foreach (var equipment in rows.GroupBy(r => r.GroupName).OrderBy(g => g.Key))
            Console.WriteLine($"  {equipment.Key}: записей {equipment.Count()}, ОПЦ {equipment.Count(r => r.IsOpc)}");
        foreach (var p in plan)
        {
            var ids = string.Join(",", p.Item.Records.Select(r => r.IsOpc ? $"{r.Id} ОПЦ" : $"{r.Id} сер."));
            Console.WriteLine($"  {p.Title} [{ids}]");
            if (p.DeliveryIds.Count > p.Item.Ids.Count)
                Console.WriteLine($"    Также для доставки (уже выпущены): {string.Join(",", p.DeliveryIds.Except(p.Item.Ids))}");
        }
    }
}
