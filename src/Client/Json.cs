using System.Text.Json;
using System.Text.Json.Serialization;

namespace GearEnhance;

// The game has no managed Newtonsoft any more (its Newtonsoft.Json is the game's own copy, unusable from here),
// so the client speaks System.Text.Json. Field names stay as written, reads ignore case and accept enum names or numbers.
internal static class Json
{
    private static readonly JsonSerializerOptions Write = new JsonSerializerOptions { IncludeFields = true };
    private static readonly JsonSerializerOptions Read = new JsonSerializerOptions
    {
        IncludeFields = true,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter() },
    };

    internal static string Serialize(object value) => JsonSerializer.Serialize(value, value?.GetType() ?? typeof(object), Write);
    internal static T Deserialize<T>(string json) => string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, Read);
}
