#if !WINDOWS
using System.Text.Json;
using DeckAgent.Core;

namespace DeckAgent.Core;

/// <summary>
/// Linux build: the bundled Lucide icons work. Your own images and icons taken from programs need System.Drawing
/// (Windows only), so they answer "Windows only for now" until a cross platform decoder is added.
/// </summary>
public sealed class IconStore(string dataDir)
{
    public const string ExtractSwitch = "--extract-icon";

    public static byte[] SetJson { get; } = ReadResource("icons.lucide.json");

    private static readonly HashSet<string> Names =
        JsonSerializer.Deserialize<Dictionary<string, string>>(SetJson)!.Keys.ToHashSet();

    public static bool IsBundled(string? name) => name is not null && Names.Contains(name);

    public bool Exists(string reference) =>
        reference.StartsWith("set:", StringComparison.Ordinal) && Names.Contains(reference[4..]);

    public string? ImagePath(string reference) => null;

    public string AddImage(byte[] data) => throw Platform.Unsupported.Feature(Lang.T("Eigene Icon-Bilder"));

    public string AddFromProgram(string path) => throw Platform.Unsupported.Feature(Lang.T("Icons aus Programmen"));

    private static byte[] ReadResource(string name)
    {
        using var stream = typeof(IconStore).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"resource {name} missing");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private string Folder => Path.Combine(dataDir, "icons");
}
#endif
