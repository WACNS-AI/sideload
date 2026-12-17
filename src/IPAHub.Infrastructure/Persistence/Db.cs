using System.Data;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace IPAHub.Infrastructure.Persistence;

public sealed class DatabaseOptions
{
    public const string Section = "Database";
    /// <summary>MySQL connection string. Environment: Database__ConnectionString.</summary>
    public string ConnectionString { get; set; } = string.Empty;
    public int CommandTimeoutSeconds { get; set; } = 60;
}

/// <summary>Opens MySQL connections. All SQL is parameterized Dapper (spec §7); no string-built values.</summary>
public sealed class Db
{
    private readonly string _cs;

    static Db()
    {
        DapperSetup.Configure();
    }

    public Db(IOptions<DatabaseOptions> options)
    {
        var o = options.Value;
        if (string.IsNullOrWhiteSpace(o.ConnectionString))
            throw new InvalidOperationException("Database:ConnectionString is not set.");
        var b = new MySqlConnectionStringBuilder(o.ConnectionString)
        {
            DefaultCommandTimeout = (uint)Math.Max(5, o.CommandTimeoutSeconds),
            // UTC everywhere: DATETIME values are read back as DateTimeKind.Utc.
            DateTimeKind = MySqlDateTimeKind.Utc,
            AllowUserVariables = true,
            UseAffectedRows = false,
            CharacterSet = "utf8mb4",
        };
        _cs = b.ConnectionString;
    }

    public string ConnectionString => _cs;

    public async Task<MySqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new MySqlConnection(_cs);
        await c.OpenAsync(ct);
        return c;
    }

    public async Task<T> InTransactionAsync<T>(Func<MySqlConnection, MySqlTransaction, Task<T>> work, CancellationToken ct,
        IsolationLevel isolation = IsolationLevel.ReadCommitted)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(isolation, ct);
        try
        {
            var result = await work(c, tx);
            await tx.CommitAsync(ct);
            return result;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}

internal static class DapperSetup
{
    private static int _done;

    public static void Configure()
    {
        if (Interlocked.Exchange(ref _done, 1) == 1) return;
        SqlMapper.AddTypeHandler(new DateTimeOffsetHandler());
        SqlMapper.AddTypeHandler(new NullableDateTimeOffsetHandler());
        DefaultTypeMap.MatchNamesWithUnderscores = false;
    }

    /// <summary>Stores DateTimeOffset as UTC DATETIME(6).</summary>
    private sealed class DateTimeOffsetHandler : SqlMapper.TypeHandler<DateTimeOffset>
    {
        public override void SetValue(IDbDataParameter parameter, DateTimeOffset value)
        {
            parameter.DbType = DbType.DateTime;
            parameter.Value = value.UtcDateTime;
        }

        public override DateTimeOffset Parse(object value) => value switch
        {
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            DateTimeOffset dto => dto,
            _ => DateTimeOffset.Parse(value.ToString()!, System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    private sealed class NullableDateTimeOffsetHandler : SqlMapper.TypeHandler<DateTimeOffset?>
    {
        public override void SetValue(IDbDataParameter parameter, DateTimeOffset? value)
        {
            parameter.DbType = DbType.DateTime;
            parameter.Value = value is { } v ? v.UtcDateTime : DBNull.Value;
        }

        public override DateTimeOffset? Parse(object value) => value is null or DBNull ? null : value switch
        {
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            DateTimeOffset dto => dto,
            _ => DateTimeOffset.Parse(value.ToString()!, System.Globalization.CultureInfo.InvariantCulture),
        };
    }
}

/// <summary>Enum ⇄ VARCHAR name. Unknown names from the database fall back to the enum's default rather than crash.</summary>
public static class EnumText
{
    public static string Of<T>(T value) where T : struct, Enum => value.ToString();

    public static T Parse<T>(string? value) where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var v) && Enum.IsDefined(v) ? v : default;
}
