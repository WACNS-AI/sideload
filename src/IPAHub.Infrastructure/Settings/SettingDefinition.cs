using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using IPAHub.Contracts.Admin;

namespace IPAHub.Infrastructure.Settings;

public enum SettingType
{
    Int,
    Long,
    Double,
    Bool,
    String,
    Enum,
    DurationSeconds,
}

/// <summary>
/// One setting the owner may change from the admin UI. The value is stored in the SystemSettings row named
/// <see cref="Key"/> and layered on top of appsettings/environment by <see cref="SystemSettingsConfigurationProvider"/>.
/// Build definitions with <see cref="SettingDefinitions"/>, which reads the default from the options class.
/// </summary>
public sealed record SettingDefinition
{
    public required string Key { get; init; }
    public required string Group { get; init; }
    public required string Label { get; init; }
    public required string Description { get; init; }
    public required SettingType Type { get; init; }

    /// <summary>The options class default, formatted like a stored value (invariant culture, lowercase booleans).</summary>
    public required string DefaultValue { get; init; }

    /// <summary>Inclusive bounds of a numeric setting (invariant culture), null for other types.</summary>
    public string? Min { get; init; }

    public string? Max { get; init; }

    /// <summary>Choices of an <see cref="SettingType.Enum"/> setting, in their canonical spelling.</summary>
    public IReadOnlyList<string>? AllowedValues { get; init; }

    /// <summary>True when every consumer re-reads the value per use (IOptionsMonitor/IOptionsSnapshot or the
    /// SystemSettings row itself); otherwise a change takes effect after a restart.</summary>
    public bool Live { get; init; }

    /// <summary>The value is never shown or audited.</summary>
    public bool Sensitive { get; init; }

    /// <summary>Only a signed-in owner may change it, not an API key with <c>admin.settings</c>: it concerns sign-in or API
    /// keys, or it does what an owner-only action does (ADR 0018). Always true for a <see cref="Sensitive"/> one.</summary>
    public bool OwnerOnly { get => field || Sensitive; init; }

    /// <summary>Longest accepted text (strings and lists).</summary>
    public int MaxLength { get; init; } = SettingDefinitions.DefaultMaxLength;

    /// <summary>A string that must not be empty.</summary>
    public bool Required { get; init; }

    /// <summary>A nullable string option: an empty stored value means "not set" (null), not the empty string.</summary>
    public bool EmptyMeansNull { get; init; }

    /// <summary>A list bound as an array (<c>Key:0</c>, <c>Key:1</c>…); stored and shown comma-separated.</summary>
    public bool IsList { get; init; }

    /// <summary>Extra rule for a string or list item after trimming: returns an error message or null.</summary>
    public Func<string, string?>? Check { get; init; }

    /// <summary>Wire name of <see cref="Type"/> (<see cref="SettingTypes"/>).</summary>
    public string TypeName => Type switch
    {
        SettingType.Int => SettingTypes.Int,
        SettingType.Long => SettingTypes.Long,
        SettingType.Double => SettingTypes.Double,
        SettingType.Bool => SettingTypes.Bool,
        SettingType.Enum => SettingTypes.Enum,
        SettingType.DurationSeconds => SettingTypes.DurationSeconds,
        _ => SettingTypes.String,
    };

    public string Applies => Live ? SettingApplies.Live : SettingApplies.Restart;
}

/// <summary>Cross-setting rule checked when a value is saved: <c>Lower</c> must be below (or, unless
/// <see cref="Strict"/>, equal to) <c>Upper</c>.</summary>
public sealed record SettingRelation(string LowerKey, string UpperKey, bool Strict);

/// <summary>
/// Factories for <see cref="SettingDefinition"/>. The key is the options section plus the property name, and the
/// default is read from a fresh instance of the options class, so neither is ever typed twice.
/// </summary>
public static class SettingDefinitions
{
    public const int DefaultMaxLength = 1000;

    public static SettingDefinition Int<T>(string section, Expression<Func<T, int>> property, string group, string label, string description,
        int min, int max, bool live = false) where T : class, new() =>
        Number(section, property, SettingType.Int, group, label, description, min, max, live);

    /// <summary>An int number of seconds (<see cref="SettingType.DurationSeconds"/>).</summary>
    public static SettingDefinition Seconds<T>(string section, Expression<Func<T, int>> property, string group, string label, string description,
        int min, int max, bool live = false) where T : class, new() =>
        Number(section, property, SettingType.DurationSeconds, group, label, description, min, max, live);

    public static SettingDefinition Long<T>(string section, Expression<Func<T, long>> property, string group, string label, string description,
        long min, long max, bool live = false) where T : class, new() =>
        Number(section, property, SettingType.Long, group, label, description, min, max, live);

    public static SettingDefinition Double<T>(string section, Expression<Func<T, double>> property, string group, string label, string description,
        double min, double max, bool live = false) where T : class, new() =>
        new()
        {
            Key = KeyOf(section, property),
            Group = group,
            Label = label,
            Description = description,
            Type = SettingType.Double,
            DefaultValue = Format(property.Compile()(new T())),
            Min = Format(min),
            Max = Format(max),
            Live = live,
        };

    public static SettingDefinition Bool<T>(string section, Expression<Func<T, bool>> property, string group, string label, string description,
        bool live = false) where T : class, new() =>
        new()
        {
            Key = KeyOf(section, property),
            Group = group,
            Label = label,
            Description = description,
            Type = SettingType.Bool,
            DefaultValue = property.Compile()(new T()) ? "true" : "false",
            Live = live,
        };

    /// <summary>A text setting. A nullable property (<c>string?</c>) treats an empty value as "not set".</summary>
    public static SettingDefinition Text<T>(string section, Expression<Func<T, string?>> property, string group, string label, string description,
        int maxLength, bool required, Func<string, string?>? check = null, bool live = false) where T : class, new() =>
        new()
        {
            Key = KeyOf(section, property),
            Group = group,
            Label = label,
            Description = description,
            Type = SettingType.String,
            DefaultValue = property.Compile()(new T()) ?? "",
            MaxLength = maxLength,
            Required = required,
            EmptyMeansNull = IsNullable(property),
            Check = check,
            Live = live,
        };

    /// <summary>One of a few fixed words.</summary>
    public static SettingDefinition Choice<T>(string section, Expression<Func<T, string>> property, string group, string label, string description,
        IReadOnlyList<string> choices, bool live = false) where T : class, new() =>
        new()
        {
            Key = KeyOf(section, property),
            Group = group,
            Label = label,
            Description = description,
            Type = SettingType.Enum,
            DefaultValue = property.Compile()(new T()),
            AllowedValues = choices,
            Live = live,
        };

    /// <summary>A string array, edited as a comma-separated list; <paramref name="check"/> validates each item.</summary>
    public static SettingDefinition List<T>(string section, Expression<Func<T, string[]>> property, string group, string label, string description,
        int maxLength, Func<string, string?>? check = null, bool live = false) where T : class, new() =>
        new()
        {
            Key = KeyOf(section, property),
            Group = group,
            Label = label,
            Description = description,
            Type = SettingType.String,
            DefaultValue = string.Join(",", property.Compile()(new T()) ?? []),
            MaxLength = maxLength,
            IsList = true,
            Check = check,
            Live = live,
        };

    private static SettingDefinition Number<T, TValue>(string section, Expression<Func<T, TValue>> property, SettingType type, string group, string label,
        string description, long min, long max, bool live) where T : class, new() where TValue : IFormattable =>
        new()
        {
            Key = KeyOf(section, property),
            Group = group,
            Label = label,
            Description = description,
            Type = type,
            DefaultValue = property.Compile()(new T()).ToString(null, CultureInfo.InvariantCulture),
            Min = min.ToString(CultureInfo.InvariantCulture),
            Max = max.ToString(CultureInfo.InvariantCulture),
            Live = live,
        };

    public static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary><paramref name="section"/>:PropertyName of a simple member access such as <c>o =&gt; o.MaxJsonDepth</c>.</summary>
    public static string KeyOf(string section, LambdaExpression property) => section + ":" + Member(property).Name;

    private static PropertyInfo Member(LambdaExpression property)
    {
        var body = property.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : property.Body;
        return body is MemberExpression { Member: PropertyInfo p }
            ? p
            : throw new ArgumentException("The setting must be a property access such as o => o.Name.", nameof(property));
    }

    private static bool IsNullable(LambdaExpression property) =>
        new NullabilityInfoContext().Create(Member(property)).WriteState == NullabilityState.Nullable;
}
