using IPAHub.Application.Publication.PrivateFeed;
using Serilog.Core;
using Serilog.Events;

namespace IPAHub.Host.Shared;

/// <summary>
/// Keeps private feed tokens out of the logs (spec §10). Runs in the host's logger pipeline (Program.cs), so it sees every
/// event of every source: the request-completion line, the hosting scope's <c>RequestPath</c> carried by each event logged
/// during a request, and any other property. For each property, recursively through scalar, sequence, structure and
/// dictionary values:
/// <list type="bullet">
/// <item>a string under a property named <c>RequestPath</c> or <c>Path</c> that is a private path
/// (<see cref="PrivateFeedRoutes.IsPrivatePath"/>) becomes <c>/private/[redacted]/...</c>
/// (<see cref="PrivateFeedRoutes.RedactPath"/>), whatever the token segment holds;</item>
/// <item>every string is passed through <see cref="PrivateFeedToken.Redact"/>, which replaces anything token-shaped with
/// <see cref="PrivateFeedToken.Redacted"/>.</item>
/// </list>
/// Values that are not strings but print as text a path or URL can be in (<see cref="Uri"/>, <see cref="PathString"/> and
/// other objects captured as scalars) are compared by their text and replaced by the redacted string when it differs. The
/// message template and an attached exception cannot be changed by an enricher: no code builds either from a token.
/// </summary>
public sealed class PrivateFeedLogRedactor : ILogEventEnricher
{
    private static readonly string[] PathProperties = ["RequestPath", "Path"];

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        List<LogEventProperty>? changed = null;
        foreach (var (name, value) in logEvent.Properties)
        {
            var redacted = Redact(name, value);
            if (!ReferenceEquals(redacted, value)) (changed ??= []).Add(new LogEventProperty(name, redacted));
        }

        if (changed is null) return;
        foreach (var p in changed) logEvent.AddOrUpdateProperty(p);
    }

    /// <summary><paramref name="value"/> with every secret removed, or the same instance when nothing changed.</summary>
    internal static LogEventPropertyValue Redact(string? name, LogEventPropertyValue value)
    {
        switch (value)
        {
            case ScalarValue scalar:
                return RedactScalar(name, scalar);
            case SequenceValue sequence:
            {
                LogEventPropertyValue[]? items = null;
                var i = 0;
                foreach (var element in sequence.Elements)
                {
                    var r = Redact(null, element);
                    if (!ReferenceEquals(r, element) && items is null)
                    {
                        items = new LogEventPropertyValue[sequence.Elements.Count];
                        for (var k = 0; k < i; k++) items[k] = sequence.Elements[k];
                    }

                    if (items is not null) items[i] = r;
                    i++;
                }

                return items is null ? sequence : new SequenceValue(items);
            }
            case StructureValue structure:
            {
                LogEventProperty[]? props = null;
                var i = 0;
                foreach (var p in structure.Properties)
                {
                    var r = Redact(p.Name, p.Value);
                    if (!ReferenceEquals(r, p.Value) && props is null)
                    {
                        props = new LogEventProperty[structure.Properties.Count];
                        for (var k = 0; k < i; k++) props[k] = structure.Properties[k];
                    }

                    if (props is not null) props[i] = ReferenceEquals(r, p.Value) ? p : new LogEventProperty(p.Name, r);
                    i++;
                }

                return props is null ? structure : new StructureValue(props, structure.TypeTag);
            }
            case DictionaryValue dictionary:
            {
                var any = false;
                // Keyed by the redacted key: two keys that redact alike keep the last value instead of failing.
                var entries = new Dictionary<ScalarValue, LogEventPropertyValue>(dictionary.Elements.Count);
                foreach (var (key, element) in dictionary.Elements)
                {
                    var newKey = RedactScalar(null, key);
                    var newValue = Redact(key.Value as string, element);
                    any |= !ReferenceEquals(newKey, key) || !ReferenceEquals(newValue, element);
                    entries[newKey] = newValue;
                }

                return any ? new DictionaryValue(entries) : dictionary;
            }
            default:
                return value;
        }
    }

    private static ScalarValue RedactScalar(string? name, ScalarValue scalar)
    {
        var text = scalar.Value switch
        {
            null => null,
            string s => s,
            // Numbers, dates, booleans, enums and the like cannot hold a token.
            bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
                or DateTime or DateTimeOffset or TimeSpan or Guid or DateOnly or TimeOnly or Enum => null,
            var other => other.ToString(),
        };
        if (text is null) return scalar;

        var redacted = RedactText(name, text);
        return string.Equals(redacted, text, StringComparison.Ordinal) ? scalar : new ScalarValue(redacted);
    }

    /// <summary>The text with the private path segment (for a path property) and every token-shaped run replaced.</summary>
    internal static string RedactText(string? propertyName, string text)
    {
        var result = text;
        if (propertyName is not null && Array.IndexOf(PathProperties, propertyName) >= 0 && PrivateFeedRoutes.IsPrivatePath(result))
            result = PrivateFeedRoutes.RedactPath(result);
        return PrivateFeedToken.Redact(result);
    }
}
