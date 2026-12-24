using System.Text.Json;
using PicViewer.Core.Sqlite;

namespace PicViewer.Core.Storage;

public sealed partial class SqliteCatalogStore
{
    private const string SourceSchemaSql = """
        CREATE TABLE IF NOT EXISTS image_source_records (
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            image_version TEXT NOT NULL,
            record_json TEXT NOT NULL,
            PRIMARY KEY(image_id, image_version)
        );
        CREATE TABLE IF NOT EXISTS source_worker_checks (
            run_id TEXT NOT NULL REFERENCES ai_tag_runs(run_id) ON DELETE CASCADE,
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            image_version TEXT NOT NULL,
            settings_version INTEGER NOT NULL,
            checks_json TEXT NOT NULL,
            PRIMARY KEY(run_id, image_id)
        );
        """;

    // A worker receipt is not an assignment. Only the polling transaction promotes it.
    internal void StageChecks(Guid run, Guid image, string version, long settingsVersion,
        IReadOnlyList<SourceCheck> checks)
    {
        using var db = OpenConfiguredConnection(create: false);
        db.ExecuteNonQuery("""
            INSERT OR REPLACE INTO source_worker_checks
                (run_id,image_id,image_version,settings_version,checks_json)
            SELECT run_id,?,?,?,? FROM ai_tag_runs WHERE run_id=? AND status='queued'
            """, image.ToString("N"), version, settingsVersion, JsonSerializer.Serialize(checks), run.ToString("N"));
    }

    internal List<SourceCheck> ReadChecks(Guid run, Guid image, string version, long settingsVersion)
    {
        using var db = OpenConfiguredConnection(create: false);
        using var cmd = db.Prepare("""
            SELECT checks_json FROM source_worker_checks
            WHERE run_id=? AND image_id=? AND image_version=? AND settings_version=?
            """);
        cmd.BindAll(run.ToString("N"), image.ToString("N"), version, settingsVersion);
        return cmd.Step() ? JsonSerializer.Deserialize<List<SourceCheck>>(cmd.GetString(0)!) ?? [] : [];
    }

    internal SourceHistory ReadHistory(Guid image, string version)
    {
        using var db = OpenConfiguredConnection(create: false);
        using var cmd = db.Prepare("SELECT record_json FROM image_source_records WHERE image_id=? AND image_version=?");
        cmd.BindAll(image.ToString("N"), version);
        return cmd.Step() ? JsonSerializer.Deserialize<SourceHistory>(cmd.GetString(0)!)! : new(image, version);
    }

    private static void WriteHistory(SqliteConnection db, IEnumerable<SourceHistory>? histories, Guid run)
    {
        if (histories is null) return;
        foreach (var history in histories)
        {
            db.ExecuteNonQuery("""
                INSERT OR REPLACE INTO image_source_records(image_id,image_version,record_json) VALUES(?,?,?)
                """, history.ImageId.ToString("N"), history.Version, JsonSerializer.Serialize(history));
        }
        db.ExecuteNonQuery("DELETE FROM source_worker_checks WHERE run_id=?", run.ToString("N"));
    }

    internal void SaveReview(SourceHistory history)
    {
        if (Revision > 0) BackupCurrentTo(PreviousDatabasePath);
        using var db = OpenConfiguredConnection(create: false);
        db.BeginImmediate();
        try
        {
            WriteHistory(db, [history], Guid.Empty);
            SetMeta(db, "revision", (Revision + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            db.Commit();
            Revision++;
        }
        catch
        {
            db.Rollback();
            throw;
        }
    }
}
