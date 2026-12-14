using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace AntarusPoFinder.Core.Services;

/// <summary>Конфигурация оборудования черновика. Значения каналов и сигналы задаёт пользователь.</summary>
public sealed class ControllerConfiguration
{
    public sealed class Device
    {
        public string Name { get; set; } = "";
        public bool IsController { get; set; }
        public int AnalogInputs { get; set; }
        public int AnalogOutputs { get; set; }
        public int DigitalInputs { get; set; }
        public int DigitalOutputs { get; set; }
        public int ComPorts { get; set; }
    }

    public List<Device> Devices { get; set; } = new();
    public static ControllerConfiguration Create() => new() { Devices = new() { new Device { IsController = true } } };

    public void Validate()
    {
        if (Devices is null || Devices.Count == 0 || Devices.Any(d => d is null))
            throw new ArgumentException("Добавьте ПЛК и укажите его название.");
        if (Devices.Count(d => d.IsController) != 1)
            throw new ArgumentException("Укажите ровно один основной ПЛК.");
        if (Devices.Any(d => string.IsNullOrWhiteSpace(d.Name)))
            throw new ArgumentException("Укажите название каждого устройства.");
        if (Devices.Select(d => d.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Devices.Count)
            throw new ArgumentException("Названия устройств должны различаться.");
        if (Devices.Any(d => new[] { d.AnalogInputs, d.AnalogOutputs, d.DigitalInputs, d.DigitalOutputs, d.ComPorts }.Any(n => n < 0 || n > 256)))
            throw new ArgumentException("Количество каналов должно быть от 0 до 256.");
    }

    /// <summary>Сохраняет введённые данные совпадающих каналов; не предполагает тип сигнала или адрес.</summary>
    public List<InstructionDraft.Signal> MakeSignals(IEnumerable<InstructionDraft.Signal> existing)
    {
        Validate();
        ArgumentNullException.ThrowIfNull(existing);
        var old = existing.ToList();
        if (old.Any(s => s is null) || old.GroupBy(s => (s.Device?.Trim().ToUpperInvariant(), s.Channel?.Trim().ToUpperInvariant())).Any(g => g.Count() > 1))
            throw new ArgumentException("В таблице несколько строк одного канала. Сначала устраните дубликаты.");
        var result = new List<InstructionDraft.Signal>();
        foreach (var device in Devices)
            foreach (var (prefix, count) in new[] { ("AI", device.AnalogInputs), ("AO", device.AnalogOutputs), ("DI", device.DigitalInputs), ("DO", device.DigitalOutputs), ("COM", device.ComPorts) })
                for (var i = 1; i <= count; i++)
                {
                    var name = device.Name.Trim(); var channel = prefix + i;
                    var match = old.FirstOrDefault(s => string.Equals(s.Device, name, StringComparison.OrdinalIgnoreCase) && string.Equals(s.Channel, channel, StringComparison.OrdinalIgnoreCase));
                    result.Add(new InstructionDraft.Signal { Device = name, Channel = channel, Type = match?.Type ?? "", Name = match?.Name ?? "" });
                }
        return result;
    }

    public string Save() { Validate(); return JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }); }
    public static ControllerConfiguration Load(string json)
    {
        var value = JsonSerializer.Deserialize<ControllerConfiguration>(json) ?? throw new FormatException("Пустой шаблон оборудования.");
        value.Validate(); return value;
    }
}

/// <summary>Переиспользуемый блок оборудования без данных о шкафе и прошивке.</summary>
public sealed class ControllerTemplate
{
    public ControllerConfiguration Configuration { get; set; } = new();
    public List<InstructionDraft.Signal> Signals { get; set; } = new();
    public string Save()
    {
        Configuration.Validate();
        return JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
    }
    public static ControllerTemplate Load(string json)
    {
        var value = JsonSerializer.Deserialize<ControllerTemplate>(json) ?? throw new FormatException("Пустой шаблон.");
        if (value.Configuration is null || value.Signals is null || value.Signals.Any(s => s is null))
            throw new FormatException("Некорректный шаблон оборудования.");
        value.Configuration.Validate();
        return value;
    }
}
