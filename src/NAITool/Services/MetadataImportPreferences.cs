namespace NAITool.Services;

// Last checkbox choices, independent of what any particular image contains.
public sealed class MetadataImportPreferences
{
    public bool Image { get; set; } = true;
    public bool Prompt { get; set; } = true;
    public bool NegativePrompt { get; set; } = true;
    public bool Characters { get; set; } = true;
    public bool AppendCharacters { get; set; }
    public bool Model { get; set; } = true;
    public bool Settings { get; set; } = true;
    public bool Size { get; set; } = true;
    public bool Seed { get; set; }
    public bool References { get; set; } = true;
    public bool ActualPrompt { get; set; }
}
