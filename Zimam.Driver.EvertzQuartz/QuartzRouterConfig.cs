using System.Text.Json;

namespace Zimam.Driver.EvertzQuartz;

/// <summary>
/// Local router layout and naming database for one Quartz router.
/// Lives next to the host executable as quartz_{DeviceId}.json.
/// Editing it never sends anything to the router hardware.
/// </summary>
public class QuartzRouterConfig
{
    public const int MaxSize = 1024;

    public int Sources { get; set; } = 32;
    public int Destinations { get; set; } = 32;

    /// <summary>Quartz level letters in use, e.g. "V" or "VAB".</summary>
    public string Levels { get; set; } = "V";

    /// <summary>Optional display names per level letter, e.g. V → "HD-SDI".</summary>
    public Dictionary<string, string> LevelNames { get; set; } = new() { ["V"] = "Video" };

    /// <summary>Index 0 = source/destination 1. Empty string = unnamed.</summary>
    public List<string> SourceNames { get; set; } = new();
    public List<string> DestinationNames { get; set; } = new();

    public string? ImportedFrom { get; set; }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string Normalize(string levels)
    {
        var letters = new string(levels.ToUpperInvariant().Where(char.IsAsciiLetterUpper).Distinct().ToArray());
        return letters.Length == 0 ? "V" : letters;
    }

    public void Sanitize()
    {
        Sources = Math.Clamp(Sources, 1, MaxSize);
        Destinations = Math.Clamp(Destinations, 1, MaxSize);
        Levels = Normalize(Levels);
        LevelNames ??= new();
        SourceNames = Resize(SourceNames, Sources);
        DestinationNames = Resize(DestinationNames, Destinations);
    }

    private static List<string> Resize(List<string>? list, int size)
    {
        var result = (list ?? new()).Take(size).Select(n => (n ?? string.Empty).Trim()).ToList();
        while (result.Count < size) result.Add(string.Empty);
        return result;
    }

    public static QuartzRouterConfig Load(string path)
    {
        QuartzRouterConfig cfg;
        try
        {
            cfg = File.Exists(path)
                ? JsonSerializer.Deserialize<QuartzRouterConfig>(File.ReadAllText(path)) ?? new()
                : new();
        }
        catch
        {
            // A corrupt names file must never stop the router driver from starting.
            cfg = new();
        }
        cfg.Sanitize();
        return cfg;
    }

    public void Save(string path)
    {
        Sanitize();
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }

    public string ToJson() => JsonSerializer.Serialize(this);
}
