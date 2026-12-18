using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arbeidstilsynet.MeldingerReceiver.Domain.Data;

/// <summary>
/// The melding only has a human-readable main content document (e.g. a PDF form).
/// </summary>
public sealed record MainContentOnly<T>(T MainContent);

/// <summary>
/// The melding only has a structured data document (JSON).
/// </summary>
public sealed record StructuredDataOnly<T>(T StructuredData);

/// <summary>
/// The melding has both a main content document and a structured data document.
/// </summary>
public sealed record MainContentAndStructuredData<T>(T MainContent, T StructuredData);

/// <summary>
/// The content of a melding: a main content document, a structured data document, or both — never neither.
/// </summary>
[JsonConverter(typeof(MeldingContentJsonConverter))]
public union MeldingContent<T>(
    MainContentOnly<T>,
    StructuredDataOnly<T>,
    MainContentAndStructuredData<T>
)
{
    public bool TryGetMainContent([MaybeNullWhen(false)] out T mainContent)
    {
        (var found, mainContent) = Value switch
        {
            MainContentOnly<T> m => (true, m.MainContent),
            MainContentAndStructuredData<T> b => (true, b.MainContent),
            _ => (false, default),
        };
        return found;
    }

    public bool TryGetStructuredData([MaybeNullWhen(false)] out T structuredData)
    {
        (var found, structuredData) = Value switch
        {
            StructuredDataOnly<T> s => (true, s.StructuredData),
            MainContentAndStructuredData<T> b => (true, b.StructuredData),
            _ => (false, default),
        };
        return found;
    }

    public IEnumerable<T> All()
    {
        if (TryGetMainContent(out var mainContent))
        {
            yield return mainContent;
        }
        if (TryGetStructuredData(out var structuredData))
        {
            yield return structuredData;
        }
    }

    public MeldingContent<TOut> Select<TOut>(Func<T, TOut> selector) =>
        Value switch
        {
            MainContentOnly<T> m => new MainContentOnly<TOut>(selector(m.MainContent)),
            StructuredDataOnly<T> s => new StructuredDataOnly<TOut>(selector(s.StructuredData)),
            MainContentAndStructuredData<T> b => new MainContentAndStructuredData<TOut>(
                selector(b.MainContent),
                selector(b.StructuredData)
            ),
            _ => throw MeldingContent.Uninitialized(),
        };

    public async Task<MeldingContent<TOut>> SelectAsync<TOut>(Func<T, Task<TOut>> selector) =>
        Value switch
        {
            MainContentOnly<T> m => new MainContentOnly<TOut>(await selector(m.MainContent)),
            StructuredDataOnly<T> s => new StructuredDataOnly<TOut>(
                await selector(s.StructuredData)
            ),
            MainContentAndStructuredData<T> b => new MainContentAndStructuredData<TOut>(
                await selector(b.MainContent),
                await selector(b.StructuredData)
            ),
            _ => throw MeldingContent.Uninitialized(),
        };
}

public static class MeldingContent
{
    /// <summary>
    /// Creates the content from two optional documents, or returns null if both are missing.
    /// </summary>
    public static MeldingContent<T>? From<T>(T? mainContent, T? structuredData)
        where T : class =>
        (mainContent, structuredData) switch
        {
            ({ } m, { } s) => new MainContentAndStructuredData<T>(m, s),
            ({ } m, null) => new MainContentOnly<T>(m),
            (null, { } s) => new StructuredDataOnly<T>(s),
            (null, null) => null,
        };

    /// <inheritdoc cref="From{T}(T, T)"/>
    public static MeldingContent<Guid>? From(Guid? mainContentId, Guid? structuredDataId) =>
        (mainContentId, structuredDataId) switch
        {
            ({ } m, { } s) => new MainContentAndStructuredData<Guid>(m, s),
            ({ } m, null) => new MainContentOnly<Guid>(m),
            (null, { } s) => new StructuredDataOnly<Guid>(s),
            (null, null) => null,
        };

    internal static InvalidOperationException Uninitialized() =>
        new("The melding content is uninitialized (default).");

    extension(MeldingContent<Guid> content)
    {
        public Guid? MainContentId => content.TryGetMainContent(out var id) ? id : null;

        public Guid? StructuredDataId => content.TryGetStructuredData(out var id) ? id : null;
    }

    extension<T>(MeldingContent<T> content)
        where T : class
    {
        public T? MainContent => content.TryGetMainContent(out var m) ? m : null;

        public T? StructuredData => content.TryGetStructuredData(out var s) ? s : null;
    }
}

/// <summary>
/// Serializes <see cref="MeldingContent{T}"/> of <see cref="Guid"/> as <c>{ mainContentId?, structuredDataId? }</c>,
/// identically on every target framework (System.Text.Json only understands unions natively from .NET 11).
/// </summary>
public sealed class MeldingContentJsonConverter : JsonConverter<MeldingContent<Guid>>
{
    private const string MainContentIdName = "MainContentId";
    private const string StructuredDataIdName = "StructuredDataId";

    public override MeldingContent<Guid> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected melding content to be a JSON object.");
        }

        Guid? mainContentId = null;
        Guid? structuredDataId = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            reader.Read();
            if (string.Equals(name, MainContentIdName, StringComparison.OrdinalIgnoreCase))
            {
                mainContentId = ReadGuid(ref reader);
            }
            else if (string.Equals(name, StructuredDataIdName, StringComparison.OrdinalIgnoreCase))
            {
                structuredDataId = ReadGuid(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return MeldingContent.From(mainContentId, structuredDataId)
            ?? throw new JsonException(
                "Melding content must have a main content document, a structured data document, or both."
            );
    }

    private static Guid? ReadGuid(ref Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.Null ? null : reader.GetGuid();

    public override void Write(
        Utf8JsonWriter writer,
        MeldingContent<Guid> value,
        JsonSerializerOptions options
    )
    {
        writer.WriteStartObject();
        if (value.MainContentId is { } mainContentId)
        {
            writer.WriteString(ConvertName(MainContentIdName, options), mainContentId);
        }
        if (value.StructuredDataId is { } structuredDataId)
        {
            writer.WriteString(ConvertName(StructuredDataIdName, options), structuredDataId);
        }
        writer.WriteEndObject();
    }

    private static string ConvertName(string name, JsonSerializerOptions options) =>
        options.PropertyNamingPolicy?.ConvertName(name) ?? name;
}
