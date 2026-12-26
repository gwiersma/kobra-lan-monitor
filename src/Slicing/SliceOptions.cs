namespace Kobracharmer;

/// <summary>
/// Slice options on top of the chosen profile (#24). Null means "keep the profile's value". The slicer
/// sidecar checks the same rules again (docker/slicer/server.py, OPTIONS).
/// </summary>
public record SliceOptions(
    double? LayerHeight = null,
    int? WallLoops = null,
    int? TopShellLayers = null,
    int? BottomShellLayers = null,
    int? InfillDensity = null,
    string? InfillPattern = null,
    bool? Supports = null,
    string? SupportType = null,
    bool? SupportsOnBuildPlateOnly = null,
    string? BrimType = null,
    double? BrimWidth = null,
    bool? AutoOrient = null)
{
    internal static readonly string[] InfillPatterns =
    [
        "rectilinear", "alignedrectilinear", "grid", "line", "cubic", "triangles", "tri-hexagon", "gyroid",
        "honeycomb", "3dhoneycomb", "adaptivecubic", "lightning", "concentric", "crosshatch", "supportcubic",
        "hilbertcurve", "archimedeanchords", "octagramspiral",
    ];
    internal static readonly string[] SupportTypes = ["normal(auto)", "tree(auto)"];
    internal static readonly string[] BrimTypes = ["auto_brim", "no_brim", "outer_only", "inner_only", "outer_and_inner", "brim_ears"];

    /// <summary>True when no option changes anything.</summary>
    public bool IsEmpty => this == new SliceOptions();

    /// <summary>True when an option changes the profile settings (not just orient).</summary>
    public bool ChangesSettings => this with { AutoOrient = null } != new SliceOptions();

    public string? Validate()
    {
        if (LayerHeight is < 0.04 or > 1.2) return "Layer height must be 0.04–1.2 mm.";
        if (WallLoops is < 0 or > 20) return "Walls must be 0–20.";
        if (TopShellLayers is < 0 or > 100 || BottomShellLayers is < 0 or > 100) return "Top and bottom layers must be 0–100.";
        if (InfillDensity is < 0 or > 100) return "Infill density must be 0–100 %.";
        if (InfillPattern != null && !InfillPatterns.Contains(InfillPattern)) return "Unknown infill pattern.";
        if (SupportType != null && !SupportTypes.Contains(SupportType)) return "Unknown support type.";
        if (BrimType != null && !BrimTypes.Contains(BrimType)) return "Unknown brim type.";
        if (BrimWidth is < 0 or > 50) return "Brim width must be 0–50 mm.";
        if (double.IsNaN(LayerHeight ?? 0) || double.IsNaN(BrimWidth ?? 0)) return "Invalid number.";
        return null;
    }

    /// <summary>The options.json the slicer sidecar expects.</summary>
    internal object ToSidecar()
    {
        var settings = new Dictionary<string, object>();
        void Add(string key, object? value) { if (value != null) settings[key] = value; }
        Add("layer_height", LayerHeight is double layer ? Math.Round(layer, 3) : null);
        Add("wall_loops", WallLoops);
        Add("top_shell_layers", TopShellLayers);
        Add("bottom_shell_layers", BottomShellLayers);
        Add("sparse_infill_density", InfillDensity);
        Add("sparse_infill_pattern", InfillPattern);
        Add("enable_support", Supports);
        Add("support_type", SupportType);
        Add("support_on_build_plate_only", SupportsOnBuildPlateOnly);
        Add("brim_type", BrimType);
        Add("brim_width", BrimWidth is double brim ? Math.Round(brim, 2) : null);
        // Always arranged: without it the model stays at its own coordinates, mostly the corner of the bed (#179).
        return new { settings, arrange = true, orient = AutoOrient ?? false };
    }
}

/// <summary>A named set of slice options the user saved.</summary>
public record SliceOptionPreset(string Id, string Name, SliceOptions Options);
