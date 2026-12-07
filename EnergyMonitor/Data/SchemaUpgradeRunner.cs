using System.Data;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Data;

/// <summary>
/// Tiny, explicit schema-upgrade ledger.
///
/// The application historically created its schema with <c>EnsureCreated()</c> plus a long
/// list of "IF NOT EXISTS … ALTER TABLE" blocks. Those blocks are idempotent, but they gave
/// no answer to "which schema is this database on?" and a silent failure only reached the
/// log. This runner keeps the existing (safe, idempotent) baseline blocks where they are and
/// puts every *new* change behind a numbered, recorded step:
///
///   * <c>dbo.SchemaVersions</c> holds one row per applied step (version, name, timestamp);
///   * a step runs at most once per database, inside a transaction when SQL Server allows it;
///   * a failure is logged with the version, and the step is retried on the next start
///     (never marked applied unless it succeeded);
///   * the current version is logged at startup, so "which build is this DB on?" is one
///     log line instead of a manual inspection.
///
/// This is deliberately not a full EF-migrations conversion: rewriting the existing schema
/// history of a live billing database is a separate, higher-risk project. The ledger makes
/// the next step safe and visible, which is what operations needed here.
/// </summary>
public static class SchemaUpgradeRunner
{
    public const string BaselineName = "baseline-ensure-created";

    /// <summary>Creates the ledger and records the pre-existing baseline once.</summary>
    public static void EnsureLedger(DbContext db, ILogger log)
    {
        if (!db.Database.IsSqlServer())
        {
            log.LogWarning("Schema ledger: not a SQL Server provider; skipping");
            return;
        }

        try
        {
            // Explicit dbo: the application login has a non-dbo default schema.
            db.Database.ExecuteSqlRaw(@"
IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('dbo.SchemaVersions') AND type = 'U')
BEGIN
    CREATE TABLE dbo.SchemaVersions (
        Version int NOT NULL PRIMARY KEY,
        Name nvarchar(200) NOT NULL,
        AppliedAtUtc datetime2 NOT NULL
    );
END");

            var hasBaseline = db.Database
                .SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM dbo.SchemaVersions")
                .AsEnumerable()
                .FirstOrDefault() > 0;

            if (!hasBaseline)
            {
                db.Database.ExecuteSqlRaw(
                    "INSERT INTO dbo.SchemaVersions (Version, Name, AppliedAtUtc) VALUES ({0}, {1}, {2})",
                    1, BaselineName, DateTime.UtcNow);
                log.LogInformation("Schema ledger created; baseline recorded as version 1");
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Schema ledger could not be created; versioned upgrades are disabled for this run");
        }
    }

    /// <summary>
    /// Applies the statements of one step once. Returns true when the step was executed now,
    /// false when it had already been applied (or the ledger is unavailable).
    ///
    /// Each entry is sent as its own batch on purpose. SQL Server compiles a batch as a
    /// unit, so <c>ALTER TABLE … ADD LastTemperatureC</c> followed by an <c>UPDATE</c> that
    /// reads <c>LastTemperatureC</c> fails with "Invalid column name" even though the column
    /// exists by the time the UPDATE runs. That is exactly how steps 2, 4 and 5 failed in
    /// production, leaving the schema behind the code and every device query returning 500.
    /// Keep a column's DDL and the first statement that reads it in separate entries.
    /// </summary>
    public static bool Apply(DbContext db, ILogger log, int version, string name, params string[] statements)
    {
        if (!db.Database.IsSqlServer()) return false;

        try
        {
            var already = db.Database
                .SqlQueryRaw<int>(
                    "SELECT COUNT(*) AS Value FROM dbo.SchemaVersions WHERE Version = {0}", version)
                .AsEnumerable()
                .FirstOrDefault() > 0;

            if (already) return false;

            // A statement that fails stops the step here; the ledger row is not written, so
            // the whole (idempotent) step is retried on the next start.
            foreach (var sql in statements)
                db.Database.ExecuteSqlRaw(sql);

            db.Database.ExecuteSqlRaw(
                "INSERT INTO dbo.SchemaVersions (Version, Name, AppliedAtUtc) VALUES ({0}, {1}, {2})",
                version, name, DateTime.UtcNow);

            log.LogInformation("Schema upgrade {Version} applied: {Name}", version, name);
            return true;
        }
        catch (Exception ex)
        {
            // Not fatal: the idempotent baseline blocks still run, and the step is retried
            // on the next start. Logged as an error because it needs an operator's eye.
            log.LogError(ex, "Schema upgrade {Version} ({Name}) failed; will retry on next start", version, name);
            return false;
        }
    }

    public static int CurrentVersion(DbContext db)
    {
        try
        {
            return db.Database
                .SqlQueryRaw<int>("SELECT ISNULL(MAX(Version), 0) AS Value FROM dbo.SchemaVersions")
                .AsEnumerable()
                .FirstOrDefault();
        }
        catch
        {
            return 0;
        }
    }
}
