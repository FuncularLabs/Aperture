namespace Aperture.Core.Settings;

/// <summary>One level of a multi-level sort: a token to sort by and a direction.</summary>
public sealed class SortLevel
{
    public string Token { get; set; } = "date";
    public bool Descending { get; set; }

    public SortLevel() { }

    public SortLevel(string token, bool descending)
    {
        Token = token;
        Descending = descending;
    }
}

/// <summary>
/// User-tunable settings, persisted as JSON. Defaults are chosen so the app is
/// usable out of the box with no configuration.
/// </summary>
public sealed class ApertureSettings
{
    /// <summary>Index and show video files (thumbnail from the OS shell). On by default.</summary>
    public bool IncludeVideos { get; set; } = true;

    /// <summary>Zoom stop index (0..4) the grid opens at.</summary>
    public int DefaultZoom { get; set; } = 2;

    /// <summary>Tile caption format string. See <c>CaptionFormatter</c> for tokens.</summary>
    public string CaptionFormat { get; set; } = "{date:yyyy-MM-dd HH.mm} · {alias}";

    /// <summary>Active sort, by preset label (see MainViewModel.SortOptions).</summary>
    public string SortPreset { get; set; } = "Newest first";

    /// <summary>Group the grid into collapsible date sections (only applies to date sorts). On by default.</summary>
    public bool GroupByDate { get; set; } = true;

    /// <summary>Soft cap on the on-disk thumbnail cache, in megabytes.</summary>
    public long ThumbnailCacheCapMb { get; set; } = 2048;

    // --- Window / layout persistence ---

    /// <summary>
    /// Native WINDOWPLACEMENT as [normalLeft, normalTop, normalRight, normalBottom, showCmd].
    /// Restored with Set/GetWindowPlacement so size, position, monitor and maximized state
    /// survive across launches even on a multi-monitor / mixed-DPI setup.
    /// </summary>
    public int[]? WindowPlacement { get; set; }

    /// <summary>Width, in DIPs, of the left folder pane.</summary>
    public double? NavWidth { get; set; }

    /// <summary>Set once the first-run folder detection has been offered.</summary>
    public bool FirstRunDone { get; set; }

    /// <summary>
    /// Folder-tree nodes the user left expanded, as "rootId|relDir" keys, so the tree comes back the
    /// way they left it. <c>null</c> means "never saved" (a fresh install expands the root folders);
    /// an empty array is a real state — the user collapsed everything — and is respected.
    /// </summary>
    public string[]? ExpandedFolders { get; set; }

    /// <summary>
    /// Folders whose grid shows everything inside them, at every level (0.9.4 item 10), as "rootId|relDir" keys like
    /// <see cref="ExpandedFolders"/>; <c>null</c> or empty: none (every folder starts off).
    /// </summary>
    public string[]? SubtreeFolders { get; set; }

    /// <summary>
    /// The order the user dragged the library's top-level folders into, by root id; <c>null</c> until they first do
    /// (the folders are then alphabetical). Read leniently: a value that isn't a list of ids is ignored, never costing
    /// the other settings.
    /// </summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(LenientIdListConverter))]
    public long[]? RootOrder { get; set; }

    /// <summary>
    /// What to do with each folder's online-only files, kept when the user ticked Remember or chose from the folder's
    /// menu (0.9.2 C5–C6): root id → "Skip", "Background" or "Now". Read leniently, as <see cref="RootOrder"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(LenientStringMapConverter))]
    public Dictionary<string, string>? OnlineOnlyChoices { get; set; }
}

/// <summary>
/// Reads a map of strings leniently: an object's string-valued members; anything else in it is skipped, and a value
/// that isn't an object reads as none, never costing the other settings. Writes a plain object.
/// </summary>
public sealed class LenientStringMapConverter : System.Text.Json.Serialization.JsonConverter<Dictionary<string, string>?>
{
    public override bool HandleNull => true;

    public override Dictionary<string, string>? Read(
        ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        using var doc = System.Text.Json.JsonDocument.ParseValue(ref reader);
        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            return null;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var member in doc.RootElement.EnumerateObject())
            if (member.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                map[member.Name] = member.Value.GetString()!;
        return map;
    }

    public override void Write(
        System.Text.Json.Utf8JsonWriter writer, Dictionary<string, string>? value, System.Text.Json.JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartObject();
        foreach (var (key, text) in value)
            writer.WriteString(key, text);
        writer.WriteEndObject();
    }
}

/// <summary>
/// Reads a list of ids leniently: the whole numbers in a JSON array, each once, in order; anything else (a string, an
/// object, a fraction, a null) is skipped, and a value that isn't an array reads as none. Writes a plain array.
/// </summary>
public sealed class LenientIdListConverter : System.Text.Json.Serialization.JsonConverter<long[]?>
{
    // A null in the file comes here too, so it reads as none rather than failing the whole file.
    public override bool HandleNull => true;

    public override long[]? Read(
        ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        using var doc = System.Text.Json.JsonDocument.ParseValue(ref reader);
        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            return null;
        var ids = new List<long>();
        foreach (var e in doc.RootElement.EnumerateArray())
            if (e.ValueKind == System.Text.Json.JsonValueKind.Number && e.TryGetInt64(out var id) && !ids.Contains(id))
                ids.Add(id);
        return [.. ids];
    }

    public override void Write(
        System.Text.Json.Utf8JsonWriter writer, long[]? value, System.Text.Json.JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartArray();
        foreach (var id in value)
            writer.WriteNumberValue(id);
        writer.WriteEndArray();
    }
}
