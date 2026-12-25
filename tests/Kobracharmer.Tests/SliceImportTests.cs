using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

public class SliceImportTests
{
    private static readonly SlicerCatalog Catalog = new("1.0",
        [new CatalogMachine("K3M 0.4", "Kobra 3 Max", "0.4"), new CatalogMachine("K3M 0.6", "Kobra 3 Max", "0.6")],
        [new CatalogProfile("0.20 @K3M 0.4", ["K3M 0.4"], "0.2")],
        [new CatalogProfile("PLA @K3M 0.4", ["K3M 0.4"], Type: "PLA", Vendor: "Anycubic")]);

    private static ImportedProfile Import(string kind, string name, string baseName, params string[] compatible) =>
        new(Guid.NewGuid(), kind, name, baseName, compatible, "0.12", null, null, DateTimeOffset.UtcNow,
            JsonDocument.Parse("{}").RootElement);

    [Fact]
    public void Catalog_lists_imports_whose_base_profile_still_exists()
    {
        var merged = Catalog.WithImports([
            Import("process", "My fine", "0.20 @K3M 0.4", "K3M 0.4"),
            Import("process", "Orphan", "0.16 @Removed", "K3M 0.4"),
            Import("filament", "Silk", "PLA @K3M 0.4", "K3M 0.4", "Unknown printer"),
            Import("filament", "Nowhere", "PLA @K3M 0.4", "Unknown printer"),
        ]);

        var fine = Assert.Single(merged.Processes, profile => profile.Imported);
        Assert.Equal(("My fine", "0.12"), (fine.Name, fine.LayerHeight));
        var silk = Assert.Single(merged.Filaments, profile => profile.Imported);
        Assert.Equal(["K3M 0.4"], silk.Compatible);
        Assert.Null(merged.Validate(new SliceProfileSelection(["K3M 0.4"], ["My fine"], ["Silk"])));
        Assert.NotNull(Catalog.Validate(new SliceProfileSelection(["K3M 0.4"], ["My fine"], ["Silk"])));
    }

    [Fact]
    public void An_imported_printer_offers_what_suits_its_base()
    {
        var merged = Catalog.WithImports([
            Import("machine", "My K3M", "K3M 0.4") with { Nozzle = "0.4" },
            Import("machine", "Orphan", "Removed 0.4"),
            Import("process", "My fine", "0.20 @K3M 0.4", "K3M 0.4"),
        ]);
        var own = Assert.Single(merged.Machines, machine => machine.Imported);
        Assert.Equal(("My K3M", "Kobra 3 Max", "0.4"), (own.Name, own.Model, own.Nozzle));
        Assert.Null(merged.Validate(new SliceProfileSelection(["My K3M"], ["0.20 @K3M 0.4", "My fine"], ["PLA @K3M 0.4"])));
        Assert.NotNull(merged.Validate(new SliceProfileSelection(["K3M 0.6"], ["My fine"], ["PLA @K3M 0.4"])));
    }

    [Fact]
    public void The_address_and_key_of_the_printer_are_not_kept()
    {
        var directory = Directory.CreateTempSubdirectory("kobra-imports-test-");
        try
        {
            var store = new SliceImports(directory.FullName);
            var printer = store.Prepare(JsonDocument.Parse("""{"name":"Mine","inherits":"K3M 0.4","print_host":"192.0.2.1","print_host_webui":"x","printhost_apikey":"secret","printhost_password":"secret","machine_start_gcode":"G28"}""").RootElement);
            Assert.Equal(["name", "inherits", "machine_start_gcode"], printer.EnumerateObject().Select(item => item.Name));
            store.Save(new ImportCheck("machine", "Mine", "K3M 0.4", [], [], Model: "Kobra 3 Max", Nozzle: "0.4"), printer);
            Assert.Equal("0.4", store.Find("machine", "Mine")!.Nozzle);

            // A process made for that printer: the slicer only knows its base.
            var process = store.Prepare(JsonDocument.Parse("""{"name":"P","compatible_printers":["Mine"]}""").RootElement);
            Assert.Equal(["Mine", "K3M 0.4"], process.GetProperty("compatible_printers").EnumerateArray().Select(item => item.GetString()));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Imports_are_kept_on_disk_and_replaced_by_name()
    {
        var directory = Directory.CreateTempSubdirectory("kobra-imports-test-");
        try
        {
            var profile = JsonDocument.Parse("""{"name":"My fine","inherits":"0.20 @K3M 0.4","wall_loops":"3"}""").RootElement;
            var check = new ImportCheck("process", "My fine", "0.20 @K3M 0.4", ["K3M 0.4"], [], "0.2");
            var first = new SliceImports(directory.FullName).Save(check, profile)!;
            var second = new SliceImports(directory.FullName).Save(check with { LayerHeight = "0.12" }, profile)!;

            var store = new SliceImports(directory.FullName);
            var saved = Assert.Single(store.List());
            Assert.Equal(first.Id, second.Id);
            Assert.Equal("0.12", saved.LayerHeight);
            Assert.Equal("3", store.Find("process", "My fine")!.Profile.GetProperty("wall_loops").GetString());
            Assert.Null(store.Find("filament", "My fine"));
            Assert.Equal("My fine", store.Delete(saved.Id)?.Name);
            Assert.Empty(store.List());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Reads_a_single_json_or_the_profiles_in_a_zip()
    {
        using var json = new MemoryStream(Encoding.UTF8.GetBytes("""{"name":"A"}"""));
        var single = Assert.Single(SliceImports.ReadUpload("a.json", json));
        Assert.Equal("A", single.Profile!.Value.GetProperty("name").GetString());

        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string content)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(content);
            }
            Add("bundle_structure.json", """{"bundle_type":"filament config bundle"}""");
            Add("filament/Silk.json", """{"name":"Silk"}""");
            Add("filament/broken.json", "{");
            Add("filament/list.json", "[]");
            Add("readme.txt", "ignored");
            Add("filament/big.json", "{\"x\":\"" + new string('a', SlicerClient.MaxProfileBytes) + "\"}");
        }
        zip.Position = 0;
        var entries = SliceImports.ReadUpload("bundle.zip", zip);

        Assert.Equal(["filament/Silk.json", "filament/broken.json", "filament/list.json", "filament/big.json"],
            entries.Select(entry => entry.File));
        Assert.Null(entries[0].Error);
        Assert.Equal("The file is not valid JSON.", entries[1].Error);
        Assert.Contains("JSON object", entries[2].Error);
        Assert.Contains("256 KB", entries[3].Error);
    }

    [Fact]
    public void Zip_without_profiles_is_refused()
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            archive.CreateEntry("readme.txt");
        zip.Position = 0;
        Assert.Throws<InvalidDataException>(() => SliceImports.ReadUpload("empty.zip", zip));
    }
}
