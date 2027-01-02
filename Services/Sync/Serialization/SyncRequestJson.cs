using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Services.Sync.Contracts;
using Services.Utilities;

namespace Services.Sync.Serialization;

/// <summary>Reads a v1 request, from the hub and over HTTP alike.</summary>
public static class SyncRequestJson
{
	private static readonly JsonSerializerOptions Options = CreateOptions();

	/// <summary>False for malformed JSON: the caller answers <see cref="SyncErrorCode.InvalidRequest"/> instead of failing opaquely.</summary>
	public static bool TryRead<T>(string? json, [NotNullWhen(true)] out T? request) where T : class
	{
		try
		{
			request = json is null ? null : JsonSerializer.Deserialize<T>(json, Options);
			return request is not null;
		}
		catch (JsonException)
		{
			request = null;
			return false;
		}
	}

	private static JsonSerializerOptions CreateOptions()
	{
		JsonSerializerOptions options = SyncProtocol.CreateJsonOptions();
		options.Converters.Add(new StorableStringConverter());
		return options;
	}
}
