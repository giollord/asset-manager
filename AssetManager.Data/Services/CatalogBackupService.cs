using System.Globalization;
using System.Text.RegularExpressions;
using AssetManager.Core;
using AssetManager.Core.Jobs;
using AssetManager.Core.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AssetManager.Data.Services;

/// <summary>A backup file of the open catalog; <see cref="CreatedAt"/> is local time, from the file name.</summary>
public sealed record CatalogBackup(string Path, DateTime CreatedAt, long Size, bool Manual)
{
    public string FileName => System.IO.Path.GetFileName(Path);
}

/// <summary>
/// Consistent backups of the open catalog (design D12, spec "Catalog backups"): SQLite's online backup copies the
/// catalog as of one point in time while jobs keep writing, into <c>&lt;name&gt;-yyyyMMdd-HHmmss-auto|manual.amdb.tmp</c>,
/// which is renamed once complete, so a failure never leaves a partial backup. Only automatic backups are pruned.
/// </summary>
public sealed partial class CatalogBackupService(
    CatalogStore catalog, IAppSettingsStore settings, IJobQueue? jobs = null, IProgressHub? hub = null, ILogger<CatalogBackupService>? logger = null)
{
    private readonly ILogger _log = (ILogger?)logger ?? NullLogger.Instance;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The current time (local); replaceable in tests.</summary>
    public Func<DateTime> Clock { get; init; } = () => DateTime.Now;

    /// <summary>Free bytes on the drive of a folder, or null when unknown; replaceable in tests.</summary>
    public Func<string, long?> FreeSpace { get; init; } = folder =>
    {
        try { return new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(folder))!).AvailableFreeSpace; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    };

    public string Folder => string.IsNullOrWhiteSpace(settings.Current.BackupFolder) ? AppPaths.Backups : settings.Current.BackupFolder;

    private string CatalogPath => catalog.Path ?? throw new InvalidOperationException("No catalog is open.");

    private string CatalogName => System.IO.Path.GetFileNameWithoutExtension(CatalogPath);

    [GeneratedRegex(@"^(?<name>.+)-(?<stamp>\d{8}-\d{6})(-\d+)?-(?<kind>auto|manual)\.amdb$", RegexOptions.IgnoreCase)]
    private static partial Regex BackupName();

    /// <summary>The open catalog's backups, newest first.</summary>
    public IReadOnlyList<CatalogBackup> List()
    {
        if (catalog.Path is null || !Directory.Exists(Folder)) return [];
        var result = new List<CatalogBackup>();
        foreach (var file in Directory.EnumerateFiles(Folder, "*" + CatalogLocationService.Extension))
        {
            var m = BackupName().Match(System.IO.Path.GetFileName(file));
            if (!m.Success || !string.Equals(m.Groups["name"].Value, CatalogName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!DateTime.TryParseExact(m.Groups["stamp"].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) continue;
            result.Add(new CatalogBackup(file, at, new FileInfo(file).Length, m.Groups["kind"].Value.Equals("manual", StringComparison.OrdinalIgnoreCase)));
        }
        return result.OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Whether the schedule calls for an automatic backup now (the last backup of any kind is too old).</summary>
    public bool IsDue()
    {
        var age = settings.Current.BackupSchedule switch
        {
            BackupSchedule.Daily => TimeSpan.FromDays(1),
            BackupSchedule.Weekly => TimeSpan.FromDays(7),
            _ => (TimeSpan?)null,
        };
        if (age is null || catalog.Path is null) return false;
        return List().FirstOrDefault() is not { } last || Clock() - last.CreatedAt >= age;
    }

    /// <summary>How the last backup was copied: "snapshot" (file copy under a pinned read snapshot) or "stepped" (SQLite online backup).</summary>
    public string? LastCopyMethod { get; private set; }

    /// <summary>Tries to pin an empty-WAL snapshot this often before falling back to the stepped online backup (design D4).</summary>
    public int SnapshotAttempts { get; init; } = 10;

    /// <summary>Bytes per read/write of the snapshot copy (also the cancellation and progress granularity).</summary>
    public int CopyChunkBytes { get; init; } = 4 << 20;

    /// <summary>Makes a backup of the open catalog and, for automatic ones, prunes the oldest beyond the limit.</summary>
    /// <param name="progress">Bytes copied so far and the total, as the copy goes.</param>
    /// <exception cref="IOException">Not enough free space, or the copy failed; no backup file is left behind.</exception>
    /// <exception cref="OperationCanceledException">Cancelled; no backup or temporary file is left behind (spec "Cancelling a backup").</exception>
    public async Task<CatalogBackup> BackupAsync(bool manual, CancellationToken ct = default, Action<long, long>? progress = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var source = CatalogPath;
            var folder = Folder;
            Directory.CreateDirectory(folder);
            CleanUpLeftovers();
            var needed = Size(source) + Size(source + "-wal");
            if (FreeSpace(folder) is { } free && free < needed)
                throw new IOException($"Not enough space for a catalog backup in {folder}: it needs {Bytes(needed)}, and {Bytes(free)} is free.");
            var target = NewPath(folder, manual);
            var tmp = target + ".tmp";
            try
            {
                // On the thread pool: SQLite and the file copy block. The ambient background I/O mode (design D11) flows along.
                await Task.Run(async () =>
                {
                    if (await TrySnapshotCopyAsync(source, tmp, progress, ct)) LastCopyMethod = "snapshot";
                    else
                    {
                        TryDelete(tmp);
                        await SteppedBackupAsync(source, tmp, progress, ct);
                        LastCopyMethod = "stepped";
                    }
                    Finish(tmp);
                }, ct);
                File.Move(tmp, target);
            }
            catch
            {
                TryDelete(tmp);
                TryDelete(tmp + "-journal");
                TryDelete(tmp + "-wal");
                TryDelete(tmp + "-shm");
                throw;
            }
            _log.LogInformation("Catalog backed up to {Path} ({Method}, {Size})", target, LastCopyMethod, Bytes(Size(target)));
            if (!manual) Prune();
            return List().First(b => string.Equals(b.Path, target, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _gate.Release();
        }
    }

    private static SqliteConnection Connect(string file, SqliteOpenMode mode)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = mode, Pooling = false, DefaultTimeout = 5 }.ToString());
        conn.Open();
        Exec(conn, "PRAGMA busy_timeout=2000;");
        return conn;
    }

    private static object? Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    /// <summary>
    /// Design D4: empty the WAL, hold the write lock just long enough to start a read transaction on the empty-WAL snapshot,
    /// then copy the main file as it is. While that read transaction is open, writers only append to the WAL and no
    /// checkpoint may write past the snapshot (which is frame 0), so the main file stays exactly that snapshot.
    /// </summary>
    /// <returns>False when no empty-WAL snapshot could be pinned (a long reader holds an older one): use the stepped backup.</returns>
    private async Task<bool> TrySnapshotCopyAsync(string source, string tmp, Action<long, long>? progress, CancellationToken ct)
    {
        for (var attempt = 0; attempt < SnapshotAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 0) await Task.Delay(200, ct);
            using var reader = Connect(source, SqliteOpenMode.ReadOnly);
            using (var writer = Connect(source, SqliteOpenMode.ReadWrite))
            {
                try
                {
                    using (var cmd = writer.CreateCommand())
                    {
                        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        using var r = cmd.ExecuteReader();
                        if (r.Read() && r.GetInt64(0) != 0) continue; // busy: a reader or writer is in the way
                    }
                    Exec(writer, "BEGIN IMMEDIATE;");
                }
                catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6) { continue; } // SQLITE_BUSY / SQLITE_LOCKED
                try
                {
                    // Nobody can write now. A frame written between the checkpoint and the lock means the snapshot is not
                    // the main file alone; try again.
                    if (Size(source + "-wal") != 0) continue;
                    Exec(reader, "BEGIN;");
                    Exec(reader, "SELECT COUNT(*) FROM sqlite_master;"); // starts the read transaction on this snapshot
                }
                finally
                {
                    Exec(writer, "ROLLBACK;");
                }
            }
            try
            {
                await CopyFileAsync(source, tmp, progress, ct);
            }
            finally
            {
                Exec(reader, "COMMIT;");
            }
            return true;
        }
        _log.LogWarning("Could not pin an empty-WAL snapshot of the catalog; using the stepped backup");
        return false;
    }

    private async Task CopyFileAsync(string source, string tmp, Action<long, long>? progress, CancellationToken ct)
    {
        await using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, CopyChunkBytes, FileOptions.SequentialScan);
        var total = from.Length; // the snapshot's size: the main file does not change while the snapshot is held
        await using var to = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyChunkBytes, FileOptions.None);
        to.SetLength(total);
        var buffer = new byte[CopyChunkBytes];
        long done = 0;
        progress?.Invoke(0, total);
        while (done < total)
        {
            ct.ThrowIfCancellationRequested();
            var read = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, total - done)), ct);
            if (read == 0) throw new IOException("The catalog file ended early during the backup.");
            await to.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            progress?.Invoke(done, total);
        }
        await to.FlushAsync(ct);
    }

    /// <summary>
    /// The fallback (design D4): SQLite's online backup in steps of <see cref="StepPages"/> pages from a connection that
    /// holds a read transaction, so other connections' writes do not restart it; cancellable between steps.
    /// </summary>
    private static async Task SteppedBackupAsync(string source, string tmp, Action<long, long>? progress, CancellationToken ct)
    {
        using var from = Connect(source, SqliteOpenMode.ReadOnly);
        using var to = Connect(tmp, SqliteOpenMode.ReadWriteCreate);
        var pageSize = Convert.ToInt64(Exec(from, "PRAGMA page_size;"));
        Exec(from, "BEGIN;");
        Exec(from, "SELECT COUNT(*) FROM sqlite_master;");
        var backup = SQLitePCL.raw.sqlite3_backup_init(to.Handle, "main", from.Handle, "main");
        if (backup is null) throw new IOException($"The catalog backup could not start: {SQLitePCL.raw.sqlite3_errmsg(to.Handle).utf8_to_string()}");
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var rc = SQLitePCL.raw.sqlite3_backup_step(backup, StepPages);
                var count = SQLitePCL.raw.sqlite3_backup_pagecount(backup);
                progress?.Invoke((count - SQLitePCL.raw.sqlite3_backup_remaining(backup)) * pageSize, count * pageSize);
                if (rc == SQLitePCL.raw.SQLITE_DONE) break;
                if (rc is SQLitePCL.raw.SQLITE_BUSY or SQLitePCL.raw.SQLITE_LOCKED) await Task.Delay(50, ct);
                else if (rc != SQLitePCL.raw.SQLITE_OK) throw new IOException($"The catalog backup failed: {SQLitePCL.raw.sqlite3_errstr(rc).utf8_to_string()}");
            }
        }
        finally
        {
            SQLitePCL.raw.sqlite3_backup_finish(backup);
            Exec(from, "COMMIT;");
        }
    }

    private const int StepPages = 1024;

    /// <summary>Makes the copy one self-contained file (no WAL) and checks it before it gets its final name.</summary>
    private static void Finish(string tmp)
    {
        using var conn = Connect(tmp, SqliteOpenMode.ReadWrite);
        Exec(conn, "PRAGMA journal_mode=DELETE;"); // opening it as a catalog turns WAL on again
        if (Exec(conn, "PRAGMA quick_check;") is not "ok" and var result)
            throw new IOException($"The catalog backup failed its check: {result}");
    }

    /// <summary>Spec "Leftover temporary files removed", at startup: waits for a backup that is running now.</summary>
    public async Task CleanUpLeftoversAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { CleanUpLeftovers(); }
        finally { _gate.Release(); }
    }

    /// <summary>Deletes the temporary files of this catalog's interrupted backups; the caller holds the gate.</summary>
    private void CleanUpLeftovers()
    {
        if (catalog.Path is null || !Directory.Exists(Folder)) return;
        foreach (var file in Directory.EnumerateFiles(Folder, CatalogName + "-*" + CatalogLocationService.Extension + ".tmp*"))
        {
            var name = System.IO.Path.GetFileName(file);
            var stem = name[..(name.IndexOf(CatalogLocationService.Extension + ".tmp", StringComparison.OrdinalIgnoreCase) + CatalogLocationService.Extension.Length)];
            if (!BackupName().IsMatch(stem)) continue;
            TryDelete(file);
            _log.LogInformation("Deleted leftover backup file {Path}", file);
        }
    }

    /// <summary>Deletes the oldest automatic backups beyond <see cref="AppSettings.BackupKeep"/>; manual ones stay.</summary>
    public void Prune()
    {
        foreach (var old in List().Where(b => !b.Manual).Skip(Math.Max(1, settings.Current.BackupKeep)))
        {
            TryDelete(old.Path);
            _log.LogInformation("Deleted old catalog backup {Path}", old.Path);
        }
    }

    /// <summary>
    /// Restores a backup (spec "Restore"): cancels running jobs, saves the current catalog as a manual backup, then
    /// replaces the catalog file with the backup, removes the old WAL and shared-memory files and reopens it (migrating
    /// a backup from an older version).
    /// </summary>
    /// <returns>The manual backup of the catalog as it was before the restore.</returns>
    public async Task<CatalogBackup> RestoreAsync(string backupPath, CancellationToken ct = default)
    {
        if (!File.Exists(backupPath)) throw new FileNotFoundException("The backup file no longer exists.", backupPath);
        await CancelJobsAsync(ct);
        var before = await BackupAsync(manual: true, ct);
        var path = CatalogPath;
        await _gate.WaitAsync(ct);
        try
        {
            SqliteConnection.ClearAllPools();
            var incoming = path + ".restore.tmp";
            File.Copy(backupPath, incoming, overwrite: true);
            await RetryAsync(() => File.Move(incoming, path, overwrite: true), ct);
            foreach (var extra in new[] { path + "-wal", path + "-shm" })
                await RetryAsync(() => TryDelete(extra, rethrow: true), ct);
        }
        finally
        {
            _gate.Release();
        }
        await catalog.OpenAsync(path, ct);
        catalog.NotifyContentChanged();
        _log.LogInformation("Catalog {Path} restored from {Backup}", path, backupPath);
        return before;
    }

    private async Task CancelJobsAsync(CancellationToken ct)
    {
        if (jobs is null || hub is null) return;
        var active = hub.Active.Select(j => j.Id).ToList();
        foreach (var id in active) await jobs.CancelAsync(id, ct);
        foreach (var id in active)
        {
            try { await jobs.WaitAsync(id, ct).WaitAsync(TimeSpan.FromSeconds(30), ct); }
            catch (TimeoutException) { _log.LogWarning("Job {Job} did not stop before the restore", id); }
        }
    }

    /// <summary>A file still held by a closing connection is retried for a few seconds.</summary>
    private static async Task RetryAsync(Action action, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                SqliteConnection.ClearAllPools();
                await Task.Delay(250, ct);
            }
        }
    }

    private string NewPath(string folder, bool manual)
    {
        var stem = $"{CatalogName}-{Clock():yyyyMMdd-HHmmss}";
        var kind = manual ? "manual" : "auto";
        var path = System.IO.Path.Combine(folder, $"{stem}-{kind}{CatalogLocationService.Extension}");
        for (var i = 2; File.Exists(path) || File.Exists(path + ".tmp"); i++)
            path = System.IO.Path.Combine(folder, $"{stem}-{i}-{kind}{CatalogLocationService.Extension}");
        return path;
    }

    private static long Size(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private static void TryDelete(string path, bool rethrow = false)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) when (!rethrow) { }
    }

    public static string Bytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes} bytes",
    };
}

/// <summary>Payload of "catalog.backup".</summary>
public sealed record BackupPayload(bool Manual);

/// <summary>Backs up the catalog in the background (spec "Backups SHALL run as background jobs").</summary>
public sealed class CatalogBackupJob(CatalogBackupService backups) : IJobHandler
{
    public const string JobType = "catalog.backup";

    public string Type => JobType;

    public JobPool Pool => JobPool.Io;

    /// <summary>Spec "One backup at a time".</summary>
    public bool SingleInstance => true;

    /// <summary>An interrupted backup does not resume; the startup schedule decides again (spec "One backup at a time").</summary>
    public bool ResumeOnStart => false;

    /// <summary>A manual request turns a pending automatic backup into a manual one.</summary>
    public string MergePendingPayload(string existingPayloadJson, string requestedPayloadJson) =>
        System.Text.Json.JsonSerializer.Deserialize<BackupPayload>(requestedPayloadJson, JobJson.Options)?.Manual == true ? requestedPayloadJson : existingPayloadJson;

    /// <summary>Progress is counted in MB (the job's done/total drive the bar and the time left); the item says "1.1 GB / 2.3 GB".</summary>
    public async Task RunAsync(JobContext context, CancellationToken ct)
    {
        const long Mb = 1 << 20;
        var started = false;
        long reported = 0;
        var backup = await backups.BackupAsync(context.Payload<BackupPayload>().Manual, ct, (done, total) =>
        {
            if (!started)
            {
                started = true;
                context.Progress.SetStage("Backing up the catalog", 0, 1, Math.Max(1, (total + Mb - 1) / Mb));
            }
            var mb = done / Mb;
            if (mb > reported || done == total)
            {
                context.Progress.Advance(Math.Max(0, (done == total ? (total + Mb - 1) / Mb : mb) - reported),
                    $"{CatalogBackupService.Bytes(done)} / {CatalogBackupService.Bytes(total)}");
                reported = done == total ? (total + Mb - 1) / Mb : mb;
            }
        });
        context.Progress.SetCurrentItem(backup.FileName);
        context.Progress.SetSummary(new { size = backup.Size });
    }
}

/// <summary>The scheduled backup: after the catalog opened and the job queue started, when the last one is too old.</summary>
public sealed class BackupStartupTask(CatalogBackupService backups, IJobQueue jobs) : IStartupTask
{
    public int Order => 50;

    public async Task RunAsync(CancellationToken ct)
    {
        await backups.CleanUpLeftoversAsync(ct);
        if (backups.IsDue()) await jobs.EnqueueAsync(CatalogBackupJob.JobType, "Back up the catalog", new BackupPayload(false), ct: ct);
    }
}
