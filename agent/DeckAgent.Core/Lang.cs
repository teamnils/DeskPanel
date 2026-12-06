using System.Globalization;
using System.Text.Json;

namespace DeckAgent.Core;

/// <summary>
/// UI language of the PC side. German is the source language: the German text is the key, so the code stays readable.
/// Resources/i18n/en.json maps every German text to its English one; de.json lists the same keys (checked by a test).
/// "auto" follows the system language: German for de, English for everything else.
/// </summary>
public static class Lang
{
    public static readonly string[] Supported = ["de", "en"];

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, string> En = Load("en");
    private static string _setting = "auto";
    private static string? _override;
    private static string? _file;

    public static event Action? Changed;

    // "auto", "de" or "en": the user's pick.
    public static string Setting { get { lock (Gate) return _setting; } }

    // "de" or "en": in use right now.
    public static string Current => _override ?? (Setting == "auto" ? Detect() : Setting);

    // English texts that had no translation; stays empty, a test checks the sources.
    public static readonly HashSet<string> Missing = [];

    public static void Init(string dataDir)
    {
        lock (Gate)
        {
            _file = Path.Combine(dataDir, "settings.json");
            try
            {
                if (File.Exists(_file))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(_file));
                    if (doc.RootElement.TryGetProperty("language", out var v) && v.GetString() is "auto" or "de" or "en")
                        _setting = v.GetString()!;
                }
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        }
    }

    public static void SetSetting(string value)
    {
        if (value is not ("auto" or "de" or "en")) throw new ArgumentException("language must be auto, de or en");
        lock (Gate)
        {
            _setting = value;
            if (_file is not null)
            {
                try { File.WriteAllText(_file, JsonSerializer.Serialize(new { language = value })); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write($"could not save the language: {e.Message}"); }
            }
        }
        Changed?.Invoke();
    }

    // For tests: pins the language; null releases it.
    public static void Force(string? language) { _override = language; Changed?.Invoke(); }

    public static string T(string german) => Current == "de" ? german : English(german);

    /// <summary>For interpolated strings: <c>Lang.F($"Seite „{name}“ fehlt")</c>; the text with {0} is the key.</summary>
    public static string F(FormattableString text) =>
        string.Format(CultureInfo.InvariantCulture, T(text.Format), text.GetArguments());

    public static string English(string german)
    {
        if (En.TryGetValue(german, out var english)) return english;
        lock (Gate) Missing.Add(german);
        return german;
    }

    public static IReadOnlyDictionary<string, string> EnglishTable => En;

    public static string Detect(string? env = null)
    {
        var name = env ?? Environment.GetEnvironmentVariable("LC_ALL") ?? Environment.GetEnvironmentVariable("LC_MESSAGES")
            ?? Environment.GetEnvironmentVariable("LANGUAGE") ?? Environment.GetEnvironmentVariable("LANG");
        if (OperatingSystem.IsWindows() && env is null || string.IsNullOrWhiteSpace(name) || name is "C" or "POSIX") name = CultureInfo.CurrentUICulture.Name;
        return name.StartsWith("de", StringComparison.OrdinalIgnoreCase) ? "de" : "en";
    }

    internal static Dictionary<string, string> Load(string language)
    {
        using var stream = typeof(Lang).Assembly.GetManifestResourceStream($"i18n.{language}.json")
            ?? throw new InvalidOperationException($"i18n.{language}.json is not embedded");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }
}
