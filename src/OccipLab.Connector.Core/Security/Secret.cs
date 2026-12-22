using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OccipLab.Connector.Security;

/// <summary>
/// A value that must never reach a log line, an exception message or a screen: the connector credential, a run token, a bundle key.
/// <see cref="ToString"/> and the default record printing show nothing; the value is read only by calling <see cref="Reveal"/>, so every
/// place that uses one is easy to find and to review.
/// </summary>
[JsonConverter(typeof(SecretJsonConverter))]
public readonly struct Secret : IEquatable<Secret>
{
    private readonly string? _value;

    public Secret(string value) => _value = value;

    public bool IsEmpty => string.IsNullOrEmpty(_value);

    /// <summary>The value. Call this only where it is sent or stored, never to format a message.</summary>
    public string Reveal() => _value ?? string.Empty;

    public override string ToString() => "<hidden>";

    public bool Equals(Secret other) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Reveal()), Encoding.UTF8.GetBytes(other.Reveal()));

    public override bool Equals(object? obj) => obj is Secret other && Equals(other);

    public override int GetHashCode() => 0; // never a function of the value

    public static bool operator ==(Secret left, Secret right) => left.Equals(right);

    public static bool operator !=(Secret left, Secret right) => !left.Equals(right);
}

/// <summary>Reads and writes a <see cref="Secret"/> as the plain JSON string the API uses.</summary>
public sealed class SecretJsonConverter : JsonConverter<Secret>
{
    public override Secret Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? default : new Secret(reader.GetString() ?? string.Empty);

    public override void Write(Utf8JsonWriter writer, Secret value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Reveal());
}
