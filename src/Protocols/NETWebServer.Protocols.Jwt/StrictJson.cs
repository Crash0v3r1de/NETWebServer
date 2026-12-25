using System.Buffers;
using System.Buffers.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace NETWebServer.Protocols.Jwt;

/// <summary>Reads input that must have only one meaning.</summary>
internal static class StrictJson
{
    private static readonly SearchValues<byte> Alphabet = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"u8);

    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    /// <summary>Decodes base64url. Padding, spaces and spare bits are errors, because then two texts would mean the same.</summary>
    public static byte[]? Decode(ReadOnlySpan<byte> text)
    {
        if (text.IsEmpty || text.ContainsAnyExcept(Alphabet) || text.Length % 4 == 1)
        {
            return null;
        }

        byte[] result = new byte[Base64Url.GetMaxDecodedLength(text.Length)];
        if (Base64Url.DecodeFromUtf8(text, result, out _, out int length) != OperationStatus.Done)
        {
            return null;
        }

        Array.Resize(ref result, length);
        return Base64Url.EncodeToUtf8(result).AsSpan().SequenceEqual(text) ? result : null;
    }

    /// <summary>Decodes a member of a key. Returns null if it is missing or not valid.</summary>
    public static byte[]? Decode(JsonElement key, string name) =>
        GetString(key, name) is { } text ? Decode(System.Text.Encoding.UTF8.GetBytes(text)) : null;

    /// <summary>Reads an object. Returns null if it is anything else, not valid, or has a name twice.</summary>
    public static JsonElement? ReadObject(ReadOnlyMemory<byte> json)
    {
        if (!Utf8.IsValid(json.Span))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json, Options);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A member that is a string, or null.</summary>
    public static string? GetString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out JsonElement value) ? TextOf(value) : null;

    /// <summary>The text of a string, or null if it is something else or has half of a character pair.</summary>
    public static string? TextOf(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
