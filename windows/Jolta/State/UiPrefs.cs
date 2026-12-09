using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jolta.State;

/// <summary>
/// Persists UI-only preferences to <c>&lt;DataDir&gt;\ui-prefs.json</c> using atomic
/// temp-file writes so dev/test <c>--data-dir</c> folders remain isolated from real prefs.
/// </summary>
public sealed class UiPrefs
{
    public const string FileName = "ui-prefs.json";
    public const double DefaultListWidth = 468.0;
    public const double MinListWidth = 320.0;
    public const double MaxListWidth = 900.0;
    public const int DefaultWindowWidth = 1340;
    public const int DefaultWindowHeight = 840;
    public const int MinWindowWidth = 640;
    public const int MinWindowHeight = 480;
    public const int MaxWindowWidth = 7680;
    public const int MaxWindowHeight = 4320;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters = { new JsonStringEnumConverter() },
    };

    private double _listWidth = DefaultListWidth;
    private Dictionary<string, string> _listSorts = new(StringComparer.Ordinal);

    public ThemeModePreference ThemePreference { get; set; } = ThemeModePreference.Dark;
    public string DarkPaletteId { get; set; } = GraphiteTheme.Dark.Id;
    public string LightPaletteId { get; set; } = GraphiteTheme.Light.Id;
    public ReadingSize TextSize { get; set; } = ReadingSize.Standard;
    public MarkReadDelay MarkReadMode { get; set; } = MarkReadDelay.AfterOneSecond;
    public DefaultReplyMode DefaultReplyMode { get; set; } = DefaultReplyMode.Reply;
    public bool SidebarCollapsed { get; set; }
    public bool ShowsDayPanel { get; set; }

    public double ListWidth
    {
        get => _listWidth;
        set => _listWidth = ClampListWidth(value);
    }

    public Dictionary<string, string> ListSorts
    {
        get => _listSorts;
        set => _listSorts = value is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(value, StringComparer.Ordinal);
    }

    public int WindowWidth { get; set; } = DefaultWindowWidth;
    public int WindowHeight { get; set; } = DefaultWindowHeight;

    /// <summary>
    /// Loads UI preferences from <c>&lt;dataDir&gt;\ui-prefs.json</c>.
    /// Never throws; returns defaults if the file is missing, unreadable, or corrupt.
    /// </summary>
    public static UiPrefs Load(string dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return new UiPrefs();
        }

        try
        {
            string path = Path.Combine(dataDir, FileName);
            if (!File.Exists(path))
            {
                return new UiPrefs();
            }

            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new UiPrefs();
            }

            var prefs = JsonSerializer.Deserialize<UiPrefs>(json, SerializerOptions) ?? new UiPrefs();
            prefs.Normalize();
            return prefs;
        }
        catch
        {
            return new UiPrefs();
        }
    }

    /// <summary>
    /// Best-effort atomic save to <c>&lt;dataDir&gt;\ui-prefs.json</c> via a sibling temp file.
    /// Never throws.
    /// </summary>
    public void Save(string dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return;
        }

        string? tempPath = null;
        try
        {
            Normalize();
            Directory.CreateDirectory(dataDir);

            string targetPath = Path.Combine(dataDir, FileName);
            tempPath = Path.Combine(dataDir, $"{FileName}.{Guid.NewGuid():N}.tmp");

            string json = JsonSerializer.Serialize(this, SerializerOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;
        }
        catch
        {
            // Best-effort persistence: never crash UI interactions on disk/permission failures.
        }
        finally
        {
            if (tempPath is not null)
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private void Normalize()
    {
        if (!Enum.IsDefined(ThemePreference))
        {
            ThemePreference = ThemeModePreference.Dark;
        }

        if (string.IsNullOrWhiteSpace(DarkPaletteId))
        {
            DarkPaletteId = GraphiteTheme.Dark.Id;
        }

        if (string.IsNullOrWhiteSpace(LightPaletteId))
        {
            LightPaletteId = GraphiteTheme.Light.Id;
        }

        if (!Enum.IsDefined(TextSize))
        {
            TextSize = ReadingSize.Standard;
        }

        if (!Enum.IsDefined(MarkReadMode))
        {
            MarkReadMode = MarkReadDelay.AfterOneSecond;
        }

        _listWidth = ClampListWidth(_listWidth);
        _listSorts ??= new Dictionary<string, string>(StringComparer.Ordinal);

        WindowWidth = WindowWidth <= 0
            ? DefaultWindowWidth
            : Math.Clamp(WindowWidth, MinWindowWidth, MaxWindowWidth);

        WindowHeight = WindowHeight <= 0
            ? DefaultWindowHeight
            : Math.Clamp(WindowHeight, MinWindowHeight, MaxWindowHeight);
    }

    private static double ClampListWidth(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
        {
            return DefaultListWidth;
        }
        return Math.Clamp(value, MinListWidth, MaxListWidth);
    }
}
