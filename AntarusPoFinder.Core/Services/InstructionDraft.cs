using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AntarusPoFinder.Core.Services;

/// <summary>Редактируемый черновик. Экспорт Markdown не является готовым DOCX/PDF.</summary>
public sealed class InstructionDraft
{
    public sealed class Signal
    {
        public string Device { get; set; } = "";
        public string Channel { get; set; } = "";
        public string Type { get; set; } = "";
        public string Name { get; set; } = "";
    }
    public sealed class Block
    {
        public string Title { get; set; } = "";
        public string Text { get; set; } = "";
        public List<Signal> Signals { get; set; } = new();
    }
    public string Firmware { get; set; } = "";
    public List<Block> Blocks { get; set; } = new();
    public ControllerConfiguration Hardware { get; set; } = new();

    public static InstructionDraft Create(string equipment, string version) => new() {
        Firmware = $"{equipment} — {version}",
        Blocks = new[] { "Титульный лист", "Общие сведения", "Описание контроллера", "Входы и выходы ПЛК / FMR", "Экраны и управление", "Настройки", "Аварии", "Опции", "Обслуживание" }
            .Select(title => new Block { Title = title }).ToList()
    };

    public string Save() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
    public static InstructionDraft Load(string json)
    {
        var result = JsonSerializer.Deserialize<InstructionDraft>(json) ?? throw new FormatException("Пустой черновик.");
        if (result.Blocks is null || result.Blocks.Any(b => b is null)) throw new FormatException("Некорректный список блоков.");
        result.Hardware ??= new();
        foreach (var b in result.Blocks) b.Signals ??= new();
        return result;
    }
    public string Markdown()
    {
        var text = new StringBuilder().AppendLine("# Черновик инструкции").AppendLine().AppendLine(Firmware).AppendLine();
        foreach (var b in Blocks)
        {
            text.AppendLine("## " + b.Title).AppendLine().AppendLine(b.Text).AppendLine();
            if (b.Signals.Count == 0) continue;
            text.AppendLine("| Устройство | Канал | Тип сигнала | Назначение |").AppendLine("| --- | --- | --- | --- |");
            foreach (var signal in b.Signals)
                text.AppendLine($"| {Escape(signal.Device)} | {Escape(signal.Channel)} | {Escape(signal.Type)} | {Escape(signal.Name)} |");
            text.AppendLine();
        }
        return text.ToString();
    }
    private static string Escape(string value) => (value ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}
