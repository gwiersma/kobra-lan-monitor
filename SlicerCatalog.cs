namespace KobraLanMonitor;

/// <summary>The selectable Anycubic Slicer Next profiles, as the slicer sidecar lists them (GET /catalog).</summary>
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

internal record CatalogMachine(string Name, string? Model, string? Nozzle);

internal record CatalogProfile(string Name, string[] Compatible, string? LayerHeight = null, string? Type = null, string? Vendor = null);
