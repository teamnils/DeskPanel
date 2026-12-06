using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeckAgent.Core.Plugins;

/// <summary>
/// A text in plugin.json: either a plain string or {"de": "...", "en": "..."}. The text is chosen when the manifest
/// is read; changing the language reloads the plugins.
/// </summary>
public static class Localized
{
    /// <returns>the text for the language; else English; else any text; else "".</returns>
    public static string Pick(JsonElement value, string language)
    {
        if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? "";
        if (value.ValueKind != JsonValueKind.Object) return "";
        foreach (var wanted in new[] { language, "en" })
            if (value.TryGetProperty(wanted, out var text) && text.ValueKind == JsonValueKind.String) return text.GetString() ?? "";
        foreach (var property in value.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String) return property.Value.GetString() ?? "";
        return "";
    }
}

public sealed class LocalizedTextConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType is JsonTokenType.String) return reader.GetString() ?? "";
        if (reader.TokenType is JsonTokenType.StartObject)
            return Localized.Pick(JsonElement.ParseValue(ref reader), Lang.Current);
        throw new JsonException(Lang.T("Text oder Sprachobjekt (de/en) erwartet."));
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}
