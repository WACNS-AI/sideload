using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.Logging;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// Applies database/migrations/*.sql (embedded) in name order, each once, under a MySQL named lock so two processes
/// never migrate at the same time (spec §16). Applied files are recorded with their SHA-256; editing an applied file
/// is refused rather than silently ignored. Forward-fix only: there is no automatic down migration; take a backup
/// before a destructive change (runbook docs/runbooks.md).
/// Statements inside a file are separated by a line holding only ";;".
/// </summary>
public sealed class MigrationRunner(Db db, ILogger<MigrationRunner> log)
{
    private const string LockName = "ipahub_migrations";

    public static IReadOnlyList<(string Name, string Sql)> LoadEmbedded()
    {
        var asm = typeof(MigrationRunner).Assembly;
        return asm.GetManifestResourceNames()
            .Where(n => n.StartsWith("IPAHub.Migrations.", StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .Select(n =>
            {
                using var s = asm.GetManifestResourceStream(n)!;
                using var r = new StreamReader(s, Encoding.UTF8);
                return (n["IPAHub.Migrations.".Length..], r.ReadToEnd());
            })
            .ToList();
    }

    public async Task<int> MigrateAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var got = await c.ExecuteScalarAsync<int?>("SELECT GET_LOCK(@n, 300)", new { n = LockName });
        if (got != 1) throw new InvalidOperationException("Could not take the migration lock within 300 s.");
        try
        {
            await c.ExecuteAsync("""
                CREATE TABLE IF NOT EXISTS SchemaMigrations (
                  Name VARCHAR(200) NOT NULL PRIMARY KEY,
                  Sha256 CHAR(64) NOT NULL,
                  AppliedAt DATETIME(6) NOT NULL
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4
                """);
            var applied = (await c.QueryAsync<(string Name, string Sha256)>("SELECT Name, Sha256 FROM SchemaMigrations"))
                .ToDictionary(x => x.Name, x => x.Sha256);

            var count = 0;
            foreach (var (name, sql) in LoadEmbedded())
            {
                var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql.ReplaceLineEndings("\n"))));
                if (applied.TryGetValue(name, out var prev))
                {
                    if (!string.Equals(prev, sha, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Migration {name} was changed after it was applied. Add a new migration instead.");
                    continue;
                }

                log.LogInformation("Applying migration {Name}", name);
                // MySQL DDL commits implicitly, so a file is not atomic; each statement is idempotent-safe to re-run
                // only where written so. A failed file stops start-up for an operator to fix forward.
                foreach (var stmt in Split(sql))
                    await c.ExecuteAsync(stmt, commandTimeout: 600);
                await c.ExecuteAsync("INSERT INTO SchemaMigrations (Name, Sha256, AppliedAt) VALUES (@name, @sha, UTC_TIMESTAMP(6))",
                    new { name, sha });
                count++;
            }

            return count;
        }
        finally
        {
            await c.ExecuteAsync("SELECT RELEASE_LOCK(@n)", new { n = LockName });
        }
    }

    internal static IEnumerable<string> Split(string sql)
    {
        var sb = new StringBuilder();
        foreach (var line in sql.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Trim() == ";;")
            {
                var s = Clean(sb.ToString());
                if (s.Length > 0) yield return s;
                sb.Clear();
                continue;
            }

            sb.Append(line).Append('\n');
        }

        var last = Clean(sb.ToString());
        if (last.Length > 0) yield return last;
    }

    private static string Clean(string stmt)
    {
        var lines = stmt.Split('\n').Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal));
        return string.Join('\n', lines).Trim().TrimEnd(';').Trim();
    }

    internal static Assembly Assembly => typeof(MigrationRunner).Assembly;
}
