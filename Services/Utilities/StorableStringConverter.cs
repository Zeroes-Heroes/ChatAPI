using System.Text.Json;
using System.Text.Json.Serialization;

namespace Services.Utilities;

/// <summary>
/// Refuses U+0000 in every text of a request: JSON allows it, but PostgreSQL holds it in no text column, so
/// even a lookup by it fails. The JSON reader itself refuses the other such text, a lone surrogate.
/// </summary>
public sealed class StorableStringConverter : JsonConverter<string>
{
	public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
	{
		string? text = reader.GetString();
		return text?.Contains('\0') == true ? throw new JsonException("U+0000 is not allowed in a text.") : text;
	}

	public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
		writer.WriteStringValue(value);
}
