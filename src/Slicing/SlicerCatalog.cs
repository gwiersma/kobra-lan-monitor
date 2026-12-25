namespace Kobracharmer;

/// <summary>The selectable Anycubic profiles in OrcaSlicer, as the slicer sidecar lists them (GET /catalog).</summary>
internal record SlicerCatalog(string Version, CatalogMachine[] Machines, CatalogProfile[] Processes, CatalogProfile[] Filaments)
{
    /// <summary>
    /// Checks a profile selection against the catalog. Every name must exist, and every process and
    /// filament profile must suit at least one of the selected machines. Returns an error or null.
    /// </summary>
    public string? Validate(SliceProfileSelection selection)
    {
        if (selection.Machines.Length == 0) return "Choose at least one printer profile (nozzle).";
        if (selection.Processes.Length == 0) return "Choose at least one process profile.";
        if (selection.Filaments.Length == 0) return "Choose at least one filament profile.";
        if (selection.Machines.Length > 20 || selection.Processes.Length > 500 || selection.Filaments.Length > 1000)
            return "Too many profiles selected.";

        var machines = Machines.Select(machine => machine.Name).ToHashSet(StringComparer.Ordinal);
        if (selection.Machines.FirstOrDefault(name => !machines.Contains(name)) is { } unknownMachine)
            return $"Unknown printer profile: {unknownMachine}";
        var chosen = selection.Machines.ToHashSet(StringComparer.Ordinal);
        return Check("process", selection.Processes, Processes, chosen)
            ?? Check("filament", selection.Filaments, Filaments, chosen);
    }

    private static string? Check(string kind, string[] names, CatalogProfile[] profiles, HashSet<string> machines)
    {
        var byName = profiles.ToDictionary(profile => profile.Name, StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (!byName.TryGetValue(name, out var profile)) return $"Unknown {kind} profile: {name}";
            if (!profile.Compatible.Any(machines.Contains)) return $"The {kind} profile {name} doesn't suit the selected printer profiles.";
        }
        return null;
    }

    /// <summary>
    /// The catalog with imported presets (#27) added. An import whose base profile is no longer in the bundle is
    /// left out, like a removed profile. What suits a printer profile also suits the imports based on it.
    /// </summary>
    public SlicerCatalog WithImports(IEnumerable<ImportedProfile> imports)
    {
        var list = imports.ToArray();
        CatalogProfile[] Add(string kind, CatalogProfile[] profiles)
        {
            var names = profiles.Select(profile => profile.Name).ToHashSet(StringComparer.Ordinal);
            var machines = Machines.Select(machine => machine.Name).ToHashSet(StringComparer.Ordinal);
            return profiles.Concat(list
                    .Where(item => item.Kind == kind && names.Contains(item.Base) && !names.Contains(item.Name))
                    .Select(item => new CatalogProfile(item.Name, item.Compatible.Where(machines.Contains).ToArray(),
                        item.LayerHeight, item.Type, item.Vendor, Imported: true)))
                .Where(profile => !profile.Imported || profile.Compatible.Length > 0)
                .ToArray();
        }
        var builtIn = Machines.ToDictionary(machine => machine.Name, StringComparer.Ordinal);
        var own = list.Where(item => item.Kind == "machine" && builtIn.ContainsKey(item.Base) && !builtIn.ContainsKey(item.Name)).ToArray();
        CatalogProfile[] ForOwn(CatalogProfile[] profiles) => own.Length == 0 ? profiles : profiles.Select(profile => profile with
        {
            Compatible = [.. profile.Compatible, .. own.Where(item => profile.Compatible.Contains(item.Base)).Select(item => item.Name)],
        }).ToArray();
        return this with
        {
            Machines = [.. Machines, .. own.Select(item => new CatalogMachine(item.Name, builtIn[item.Base].Model, item.Nozzle, Imported: true))],
            Processes = ForOwn(Add("process", Processes)),
            Filaments = ForOwn(Add("filament", Filaments)),
        };
    }

    /// <summary>
    /// Normalizes a selection for storage: duplicates removed, and the last used combination kept
    /// only while all three of its profiles are still selected.
    /// </summary>
    public static SliceProfileSelection Normalize(SliceProfileSelection selection, SliceChoice? last) => new(
        selection.Machines.Distinct().ToArray(),
        selection.Processes.Distinct().ToArray(),
        selection.Filaments.Distinct().ToArray(),
        last != null && IsEnabled(selection, last) ? last : null);

    /// <summary>True when the machine, process and filament of a choice are all enabled in the selection.</summary>
    public static bool IsEnabled(SliceProfileSelection selection, SliceChoice choice) =>
        selection.Machines.Contains(choice.Machine) && selection.Processes.Contains(choice.Process)
            && selection.Filaments.Contains(choice.Filament);
}

internal record CatalogMachine(string Name, string? Model, string? Nozzle, bool Imported = false);

internal record CatalogProfile(string Name, string[] Compatible, string? LayerHeight = null, string? Type = null,
    string? Vendor = null, bool Imported = false);
