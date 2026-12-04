using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AccessReview.Core.Audit;

/// <summary>
/// <c>hash = SHA-256(prev_hash || canonical JSON of the event)</c> (decision 9). The canonical
/// form has to come out the same from the writer's input and from the row read back later, and
/// jsonb reorders keys and reformats values, so this fixes key order, spacing and value forms.
/// </summary>
public static class AuditHash
{
    public const int Size = 32;

    /// <summary>The prev_hash of the first event.</summary>
    public static byte[] Genesis() => new byte[Size];

    /// <summary>
    /// The data object in canonical form: keys sorted by ordinal, no spaces, whole numbers only.
    /// Throws <see cref="ArgumentException"/> for anything that wouldn't survive jsonb unchanged.
    /// </summary>
    public static string CanonicalData(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException e)
        {
            throw new ArgumentException("Audit data must be valid JSON without duplicate keys.", nameof(json), e);
        }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Audit data must be a JSON object.", nameof(json));
            }
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                Write(writer, document.RootElement);
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }

    public static byte[] Compute(AuditEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.PrevHash.Length != Size)
        {
            throw new ArgumentException("prev_hash must be 32 bytes.", nameof(e));
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            // Fixed key order, so the bytes don't depend on property order in this class.
            writer.WriteStartObject();
            writer.WriteString("action", e.Action);
            WriteGuid(writer, "actor", e.ActorUserId);
            writer.WriteString("at", Timestamp(e.At));
            writer.WritePropertyName("data");
            writer.WriteRawValue(CanonicalData(e.Data), skipInputValidation: true);
            writer.WriteString("id", e.Id.ToString("D"));
            WriteGuid(writer, "target_id", e.TargetId);
            writer.WriteString("target_type", e.TargetType);
            writer.WriteEndObject();
        }
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(e.PrevHash);
        sha.AppendData(buffer.GetBuffer(), 0, (int)buffer.Length);
        return sha.GetHashAndReset();
    }

    /// <summary>Postgres keeps microseconds; anything finer would hash differently after a round trip.</summary>
    public static DateTimeOffset Truncate(DateTimeOffset at) =>
        new(at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);

    private static string Timestamp(DateTimeOffset at) =>
        Truncate(at).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    private static void WriteGuid(Utf8JsonWriter writer, string name, Guid? value)
    {
        if (value is { } id)
        {
            writer.WriteString(name, id.ToString("D"));
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    RefuseNul(property.Name);
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    Write(writer, item);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                var text = element.GetString()!;
                RefuseNul(text);
                writer.WriteStringValue(text);
                break;
            case JsonValueKind.Number:
                // jsonb rewrites 1e2 as 100 and keeps 1.50 as typed; whole numbers are the only
                // form that's certain to come back the same.
                if (!element.TryGetInt64(out var number))
                {
                    throw new ArgumentException("Audit data numbers must be whole numbers.", nameof(element));
                }
                writer.WriteNumberValue(number);
                break;
            case JsonValueKind.True:
            case JsonValueKind.False:
                writer.WriteBooleanValue(element.GetBoolean());
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }

    // jsonb refuses \u0000, which would fail the whole transaction later, far from the cause.
    private static void RefuseNul(string text)
    {
        if (text.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("Audit data can't contain a null character.", nameof(text));
        }
    }
}
