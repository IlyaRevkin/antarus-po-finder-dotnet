using System;
using System.Linq;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class ControllerConfigurationTests
{
    [Fact]
    public void BuildsControllerAndExpansionChannelsWithoutGuessingSignals()
    {
        var config = new ControllerConfiguration { Devices = new() {
            new() { Name = "ПЛК", IsController = true, AnalogInputs = 2, DigitalOutputs = 1, ComPorts = 1 },
            new() { Name = "FMR", DigitalInputs = 2, AnalogOutputs = 1 } } };
        var old = new[] { new InstructionDraft.Signal { Device = "ПЛК", Channel = "AI1", Type = "4–20 мА", Name = "Датчик давления" } };
        var rows = config.MakeSignals(old);
        Assert.Equal(7, rows.Count);
        Assert.Contains(rows, r => r.Device == "ПЛК" && r.Channel == "AI1" && r.Type == "4–20 мА" && r.Name == "Датчик давления");
        Assert.Contains(rows, r => r.Device == "FMR" && r.Channel == "DI2" && r.Type == "" && r.Name == "");
        Assert.Contains(rows, r => r.Device == "ПЛК" && r.Channel == "COM1" && r.Type == "");
    }

    [Fact]
    public void RejectsDuplicateDevicesAndInvalidCounts()
    {
        var config = new ControllerConfiguration { Devices = new() { new() { Name = "A", IsController = true }, new() { Name = "a" } } };
        Assert.Throws<ArgumentException>(() => config.Validate());
        config.Devices[1].Name = "B"; config.Devices[1].AnalogInputs = -1;
        Assert.Throws<ArgumentException>(() => config.Validate());
        config.Devices[1].AnalogInputs = 257;
        Assert.Throws<ArgumentException>(() => config.Validate());
    }

    [Fact]
    public void DoesNotSilentlyDiscardDuplicateChannelData()
    {
        var config = new ControllerConfiguration { Devices = new() { new() { Name = "PLC", IsController = true, AnalogInputs = 1 } } };
        var duplicate = new[] { new InstructionDraft.Signal { Device = "PLC", Channel = "AI1", Name = "A" }, new InstructionDraft.Signal { Device = "plc", Channel = "ai1", Name = "B" } };
        Assert.Throws<ArgumentException>(() => config.MakeSignals(duplicate));
    }

    [Fact]
    public void ReusableTemplateAndOldDraftRoundTrip()
    {
        var template = new ControllerTemplate { Configuration = new ControllerConfiguration { Devices = new() { new() { Name = "SMH", IsController = true, AnalogInputs = 1 } } }, Signals = new() { new() { Device = "SMH", Channel = "AI1", Type = "0–10 В", Name = "Датчик" } } };
        var loaded = ControllerTemplate.Load(template.Save());
        Assert.Equal("0–10 В", loaded.Configuration.MakeSignals(loaded.Signals).Single().Type);
        var old = InstructionDraft.Load("{\"Firmware\":\"A\",\"Blocks\":[]}");
        Assert.NotNull(old.Hardware);
        Assert.NotNull(InstructionDraft.Load(old.Save()).Hardware);
    }
}
