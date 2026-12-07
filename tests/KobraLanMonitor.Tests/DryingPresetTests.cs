using System.Text.Json;
using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

public class DryingPresetTests
{
    [Theory]
    [InlineData("PLA", "PLA")]
    [InlineData("pla+", "PLA")]
    [InlineData("PLA Silk", "PLA")]
    [InlineData("PLA-CF", "PLA")]
    [InlineData("PETG", "PETG")]
    [InlineData("PETG-CF", "PETG")]
    [InlineData("PET", "PETG")]
    [InlineData("ABS", "ABS")]
    [InlineData("ASA", "ASA")]
    [InlineData("TPU 95A", "TPU")]
    [InlineData("PA6-CF", "PA")]
    [InlineData("Nylon", "PA")]
    [InlineData("PC", "PC")]
    [InlineData("PVA", "PVA")]
    public void Matches_a_slot_material_to_its_preset(string type, string expected)
    {
        Assert.Equal(expected, DryingPresets.Match(type)?.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("?")]
    [InlineData("Wood")]
    public void Unknown_materials_have_no_preset(string? type)
    {
        Assert.Null(DryingPresets.Match(type));
    }

    [Fact]
    public void Every_preset_fits_the_ace_drying_range()
    {
        Assert.NotEmpty(DryingPresets.All);
        Assert.All(DryingPresets.All, p =>
        {
            Assert.InRange(p.TargetTemp, 35, 55);
            Assert.InRange(p.TemperatureFor(DryingPresets.Ace2ProMaxTemp), 35, 65);
            Assert.InRange(p.Hours, 1, 24);
        });
        Assert.Equal(DryingPresets.All.Count, DryingPresets.All.Select(p => p.Id).Distinct().Count());
    }

    [Theory]
    [InlineData("PETG", 55, 60)]
    [InlineData("ASA", 55, 65)]
    [InlineData("ABS", 55, 65)]
    [InlineData("PLA", 45, 45)]
    public void Home_assistant_uses_the_preset_for_the_detected_model(string material, int aceProTemp, int ace2ProTemp)
    {
        var box = new AceBox(0, null, null, [new(0, material, "#000000", null)], null, null, null, null, ModelId: 40001);
        Assert.Equal(aceProTemp, HaDiscovery.DryingSettings(box).TargetTemp);
        Assert.Equal(ace2ProTemp, HaDiscovery.DryingSettings(box with { ModelId = 40002 }).TargetTemp);
    }

    [Fact]
    public void Suggests_the_most_heat_sensitive_loaded_material()
    {
        // PLA softens at the PETG temperature, so a mixed unit dries at the PLA setting.
        Assert.Equal("PLA", DryingPresets.Suggest(["PETG", "PLA+", null, "ABS"])?.Id);
        Assert.Equal("TPU", DryingPresets.Suggest(["PETG", "TPU"])?.Id);
        Assert.Equal("PETG", DryingPresets.Suggest(["PETG", "", "PETG"])?.Id);
    }

    [Fact]
    public void Suggests_nothing_without_a_known_material()
    {
        Assert.Null(DryingPresets.Suggest([]));
        Assert.Null(DryingPresets.Suggest([null, "", "Wood"]));
    }

    [Fact]
    public void The_ace_status_carries_the_suggestion_for_its_loaded_materials()
    {
        using var report = JsonDocument.Parse("""
            {"action":"getInfo","data":{"multi_color_box":[{"id":0,"slots":[
              {"index":0,"type":"PETG","color":[255,0,0],"status":5},
              {"index":1,"type":"PLA","color":[0,0,0],"status":5}
            ]}]}}
            """);
        var state = new PrinterState();
        state.ApplyMessage("multiColorBox", report.RootElement);

        var json = JsonSerializer.SerializeToElement(state.AceBoxes[0], JsonSerializerOptions.Web);
        Assert.Equal("PLA", json.GetProperty("suggestedDryingPreset").GetString());
    }
}
