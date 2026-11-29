using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using VrcCompanion.Models;

namespace VrcCompanion.Services;

public sealed record BackupResult(
    bool Success,
    string? Path,
    long Bytes,
    IReadOnlyList<string> Skipped,
    string? Error);

public sealed record RestoreStageResult(bool Success, int Files, string? Error);

/// <summary>
/// Copies this app's own data - settings, the activity feed, the instance
/// history database and the small JSON memories - into one zip, and puts a
/// chosen zip back. The live SQLite database is copied with SQLite's own
/// online backup API, so a backup taken while the app runs is consistent.
/// A restore is staged and applied on the next start, before any store opens
/// the files it replaces.
/// </summary>
public static class DataBackupService
{
    public const string StagingFolderName = "restore-staging";
    public const string MarkerName = "restore.pending";

    private static readonly string[] Extensions = { ".json", ".db" };

    private static readonly string[] SkippedExtensions =
    {
        ".log", ".tmp", ".cache", ".pdb", ".zip"
    };

    /// <summary>Every data file this service may write back, by name.</summary>
    public static bool IsDataFile(string name)
    {
        var extension = Path.GetExtension(name);
        return Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase) &&
               !name.Contains(Path.DirectorySeparatorChar);
    }

    public static BackupResult CreateBackup(string dataDirectory, string destinationFile, int keep = 7)
    {
        if (!Directory.Exists(dataDirectory))
        {
            return new BackupResult(false, null, 0, Array.Empty<string>(), "The data folder does not exist.");
        }

        // A zip inside the data folder would be backed up by the next run, then
        // backed up again inside itself. Keep the folder and the archive apart.
        var destinationFolder = Path.GetDirectoryName(Path.GetFullPath(destinationFile)) ?? dataDirectory;
        Directory.CreateDirectory(destinationFolder);

        var staging = Path.Combine(Path.GetTempPath(), "KawaiiVrc-backup-" + Guid.NewGuid().ToString("N"));
        var skipped = new List<string>();
        try
        {
            Directory.CreateDirectory(staging);
            foreach (var source in Directory.EnumerateFiles(dataDirectory))
            {
                var name = Path.GetFileName(source);
                var extension = Path.GetExtension(name);
                if (SkippedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase) ||
                    !IsDataFile(name) ||
                    string.Equals(name, MarkerName, StringComparison.OrdinalIgnoreCase))
                {
                    skipped.Add(name);
                    continue;
                }

                var target = Path.Combine(staging, name);
                if (string.Equals(extension, ".db", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TrySnapshotDatabase(source, target))
                    {
                        skipped.Add(name);
                    }
                    continue;
                }

                if (!TryCopyFile(source, target))
                {
                    skipped.Add(name);
                }
            }

            // The WAL and shared-memory files belong to the live database and are
            // captured by the snapshot above, so they are never copied themselves.

            var tempZip = destinationFile + ".partial";
            if (File.Exists(tempZip))
            {
                File.Delete(tempZip);
            }
            ZipFile.CreateFromDirectory(staging, tempZip, CompressionLevel.Optimal, includeBaseDirectory: false);
            File.Move(tempZip, destinationFile, overwrite: true);

            var bytes = new FileInfo(destinationFile).Length;
            PruneOldBackups(destinationFolder, keep);
            return new BackupResult(true, destinationFile, bytes, skipped, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Debug.WriteLine($"backup failed: {ex.Message}");
            return new BackupResult(false, null, 0, skipped, ex.Message);
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
            catch (IOException)
            {
                // A leftover temp folder is harmless.
            }
        }
    }

    /// <summary>
    /// Unpacks a backup next to the data folder and writes the marker that makes
    /// the next start copy it into place. Nothing live is touched here.
    /// </summary>
    public static RestoreStageResult StageRestore(string zipFile, string dataDirectory)
    {
        if (!File.Exists(zipFile))
        {
            return new RestoreStageResult(false, 0, "That backup file does not exist.");
        }

        var staging = Path.Combine(dataDirectory, StagingFolderName);
        try
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
            Directory.CreateDirectory(staging);

            using var archive = ZipFile.OpenRead(zipFile);
            var count = 0;
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                // Only a flat data file may be restored. A path or a startup
                // shortcut inside the archive is never written.
                if (!IsDataFile(entry.Name))
                {
                    continue;
                }

                entry.ExtractToFile(Path.Combine(staging, entry.Name), overwrite: true);
                count++;
            }

            File.WriteAllText(
                Path.Combine(dataDirectory, MarkerName),
                DateTimeOffset.UtcNow.ToString("O"),
                Encoding.UTF8);

            return new RestoreStageResult(count > 0, count, count > 0 ? null : "The backup held no KawaiiVrc data files.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new RestoreStageResult(false, 0, ex.Message);
        }
    }

    /// <summary>Applies a staged restore. Called at startup, before any store opens a file.</summary>
    public static int ApplyPendingRestore(string dataDirectory)
    {
        var marker = Path.Combine(dataDirectory, MarkerName);
        var staging = Path.Combine(dataDirectory, StagingFolderName);
        if (!File.Exists(marker) || !Directory.Exists(staging))
        {
            return 0;
        }

        var applied = 0;
        foreach (var staged in Directory.EnumerateFiles(staging))
        {
            var name = Path.GetFileName(staged);
            if (!IsDataFile(name))
            {
                continue;
            }

            try
            {
                // The WAL of the database being replaced must not survive the swap.
                var wall = Path.Combine(dataDirectory, name + "-wal");
                var shared = Path.Combine(dataDirectory, name + "-shm");
                if (File.Exists(wall))
                {
                    File.Delete(wall);
                }
                if (File.Exists(shared))
                {
                    File.Delete(shared);
                }

                File.Copy(staged, Path.Combine(dataDirectory, name), overwrite: true);
                applied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"restore {name}: {ex.Message}");
            }
        }

        try
        {
            Directory.Delete(staging, recursive: true);
            File.Delete(marker);
        }
        catch (IOException)
        {
            // The next start retries the cleanup; the files are already in place.
        }

        return applied;
    }

    /// <summary>Packs an arbitrary set of files (the starred pictures) into one zip.</summary>
    public static BackupResult CreateFileZip(IReadOnlyList<string> files, string destinationFile)
    {
        var skipped = new List<string>();
        try
        {
            var temp = destinationFile + ".partial";
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                foreach (var file in files)
                {
                    if (!File.Exists(file))
                    {
                        skipped.Add(Path.GetFileName(file));
                        continue;
                    }

                    var name = Path.GetFileName(file);
                    if (!used.Add(name))
                    {
                        name = $"{Path.GetFileNameWithoutExtension(file)}-{used.Count}{Path.GetExtension(file)}";
                        used.Add(name);
                    }

                    zip.CreateEntryFromFile(file, name, CompressionLevel.Optimal);
                }
            }

            File.Move(temp, destinationFile, overwrite: true);
            return new BackupResult(
                true,
                destinationFile,
                new FileInfo(destinationFile).Length,
                skipped,
                null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new BackupResult(false, null, 0, skipped, ex.Message);
        }
    }

    public static string DefaultBackupName(DateTimeOffset now)
        => $"KawaiiVrc-backup-{now.LocalDateTime:yyyy-MM-dd-HHmm}.zip";

    /// <summary>A readable export of the sessions the history store holds.</summary>
    public static string BuildSessionsCsv(IEnumerable<InstanceHistoryEntry> entries)
    {
        var builder = new StringBuilder();
        builder.AppendLine("started_utc,ended_utc,minutes,world,world_id,location,people");
        foreach (var entry in entries.OrderByDescending(entry => entry.JoinedAt))
        {
            var end = entry.LeftAt ?? entry.LastSeenAt;
            var minutes = Math.Max(0, (int)Math.Round((end - entry.JoinedAt).TotalMinutes));
            builder.Append(entry.JoinedAt.UtcDateTime.ToString("O")).Append(',')
                .Append((entry.LeftAt?.UtcDateTime ?? entry.LastSeenAt.UtcDateTime).ToString("O")).Append(',')
                .Append(minutes).Append(',')
                .Append(Escape(entry.WorldName)).Append(',')
                .Append(Escape(entry.WorldId)).Append(',')
                .Append(Escape(entry.Location)).Append(',')
                .Append(entry.Players?.Count ?? 0)
                .AppendLine();
        }
        return builder.ToString();
    }

    public static IReadOnlyList<string> ListBackups(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return Array.Empty<string>();
        }

        return Directory.EnumerateFiles(folder, "KawaiiVrc-backup-*.zip")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();
    }

    private static string Escape(string? value)
        => value is null ? string.Empty : "\"" + value.Replace("\"", "\"\"") + "\"";

    private static bool TrySnapshotDatabase(string source, string destination)
    {
        try
        {
            using var from = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = source,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString());
            from.Open();
            using var to = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = destination,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false
                }.ToString());
            to.Open();
            from.BackupDatabase(to);
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException or IOException)
        {
            Debug.WriteLine($"database snapshot {source}: {ex.Message}");
            return false;
        }
    }

    private static bool TryCopyFile(string source, string destination)
    {
        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"backup copy {source}: {ex.Message}");
            return false;
        }
    }

    private static void PruneOldBackups(string folder, int keep)
    {
        if (keep <= 0)
        {
            return;
        }

        try
        {
            var backups = Directory.EnumerateFiles(folder, "KawaiiVrc-backup-*.zip")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(keep)
                .ToList();
            foreach (var backup in backups)
            {
                File.Delete(backup);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"prune backups: {ex.Message}");
        }
    }
}
