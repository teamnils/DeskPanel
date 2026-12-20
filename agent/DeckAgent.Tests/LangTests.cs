using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Text.Json;
using DeckAgent.Core;
using DeckAgent.Core.Plugins;
using Xunit;

namespace DeckAgent.Tests;

/// <summary>Every test runs in German unless it switches itself: the older tests compare German texts.</summary>
internal static class GermanByDefault
{
    [ModuleInitializer]
    internal static void Init() => Lang.Force("de");
}

public sealed partial class LangTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "DeckAgent.Core"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new DirectoryNotFoundException("agent folder not found");
    }

    private static Dictionary<string, string> Table(string language)
    {
        using var stream = typeof(Lang).Assembly.GetManifestResourceStream($"i18n.{language}.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    [Fact]
    public void German_and_English_tables_have_the_same_keys_and_no_empty_text()
    {
        var de = Table("de");
        var en = Table("en");
        Assert.Empty(de.Keys.Except(en.Keys));
        Assert.Empty(en.Keys.Except(de.Keys));
        Assert.All(en, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), pair.Key));
        // Same placeholders on both sides, or a message would lose a value.
        foreach (var (key, value) in en)
            Assert.Equal(Placeholders(key), Placeholders(value));
    }

    [Fact]
    public void English_never_repeats_a_German_text()
    {
        // Words and technical terms that read the same in both languages.
        var same = new HashSet<string> { "Browser", "Button", "Editor", "Icon", "Test", "Text", "Widget", "Play/Pause", "Play / Pause", "DeskPanel Editor", "{0}: {1}", "https://…/panel.json (optional)", "Status: {0}", "Widget: {0}" };
        foreach (var (key, value) in Table("en"))
            if (key == value) Assert.True(same.Contains(key) || !Regex.IsMatch(key, "[äöüÄÖÜß]"), $"not translated: {key}");
    }

    [Fact]
    public void Every_text_of_the_setup_assistant_exists_in_the_table()
    {
        var table = Table("en");
        var code = File.ReadAllText(Path.Combine(Root, "DeckAgent.Core", "Editor", "wwwroot", "setup.js"));
        var keys = Regex.Matches(code, @"\bt\('((?:[^'\\]|\\.)*)'\)").Select(m => m.Groups[1].Value).ToList();
        foreach (Match m in Regex.Matches(code, @"\bt`([^`]*)`"))
        {
            var i = 0;
            keys.Add(Regex.Replace(m.Groups[1].Value, @"\$\{(?:[^{}]|\{[^{}]*\})*\}", _ => "{" + i++ + "}"));
        }
        Assert.True(keys.Count > 60, "the pattern no longer finds the texts");
        Assert.Empty(keys.Where(k => !table.ContainsKey(k)));
    }

    [Fact]
    public void Every_text_used_in_the_code_exists_in_the_table()
    {
        var table = Table("en");
        var missing = new List<string>();
        var sep = Path.DirectorySeparatorChar;
        foreach (var file in Directory.EnumerateFiles(Root, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}bin{sep}") && !f.EndsWith("Lang.cs") && !f.Contains("DeckAgent.Tests")))
        {
            var code = File.ReadAllText(file);
            foreach (Match m in SimpleKey().Matches(code)) Check(m.Groups[1].Value, false);
            foreach (Match m in FormatKey().Matches(code)) Check(m.Groups[1].Value, true);
        }
        Assert.Empty(missing);

        void Check(string raw, bool format)
        {
            var key = Regex.Unescape(raw);
            if (format)
            {
                var i = 0;
                key = Regex.Replace(key, @"\{(?:[^{}]|\{[^{}]*\})*\}", _ => "{" + i++ + "}");
            }
            if (!table.ContainsKey(key)) missing.Add(key);
        }
    }

    [Fact]
    public void The_language_switch_changes_the_text_and_formats_values()
    {
        try
        {
            Lang.Force("en");
            Assert.Equal("Lock PC", Lang.T("PC sperren"));
            Assert.Equal("Page “x”: invalid ID.", Lang.F($"Seite „{"x"}“: ungültige ID."));
            Lang.Force("de");
            Assert.Equal("PC sperren", Lang.T("PC sperren"));
        }
        finally { Lang.Force("de"); }
    }

    [Theory]
    [InlineData("de_DE.UTF-8", "de")]
    [InlineData("de", "de")]
    [InlineData("en_US.UTF-8", "en")]
    [InlineData("fr_FR.UTF-8", "en")]
    public void The_system_language_decides_in_auto_mode(string env, string expected) =>
        Assert.Equal(expected, Lang.Detect(env));

    [Fact]
    public void The_choice_is_saved_and_read_back()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dp-lang-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Lang.Init(dir);
            Lang.SetSetting("en");
            Assert.Contains("\"en\"", File.ReadAllText(Path.Combine(dir, "settings.json")));
            Lang.Init(dir);
            Assert.Equal("en", Lang.Setting);
            Assert.Throws<ArgumentException>(() => Lang.SetSetting("xx"));
        }
        finally
        {
            Lang.SetSetting("auto");
            Lang.Force("de");
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Plugin_text_may_be_a_plain_string_or_a_language_object()
    {
        Assert.Equal("Hallo", Localized.Pick(JsonSerializer.Deserialize<JsonElement>("\"Hallo\""), "de"));
        var both = JsonSerializer.Deserialize<JsonElement>("{\"de\":\"Hallo\",\"en\":\"Hello\"}");
        Assert.Equal("Hello", Localized.Pick(both, "en"));
        Assert.Equal("Hallo", Localized.Pick(both, "de"));
        // A language that is missing falls back to English, then to any text, never to nothing.
        Assert.Equal("Hello", Localized.Pick(JsonSerializer.Deserialize<JsonElement>("{\"en\":\"Hello\"}"), "de"));
    }

    private static string Placeholders(string text) =>
        string.Join(",", Regex.Matches(text, @"\{\d+\}").Select(m => m.Value).Order());

    [GeneratedRegex("Lang\\.T\\(\"((?:[^\"\\\\]|\\\\.)*)\"\\)")]
    private static partial Regex SimpleKey();

    [GeneratedRegex("Lang\\.F\\(\\$\"((?:[^\"\\\\]|\\\\.)*)\"\\)")]
    private static partial Regex FormatKey();
}
