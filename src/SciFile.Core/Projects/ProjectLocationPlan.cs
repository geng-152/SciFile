using System.Security.Cryptography;
using SciFile.Core.Data;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;

namespace SciFile.Core.Projects;

internal sealed record ProjectPosition(long Id, string Relative, bool Occupied, string? Identity,
    long? Size, long? Ticks, bool Pending, bool Missing, bool Accepted = false, long? RestoredTicks = null);

/// <summary>先读取和核对，不改项目。路径占用与历史显示位置分别处理。</summary>
internal sealed record ProjectLocationPlan(string OldRoot, string NewRoot, List<ProjectPosition> Rows,
    bool NeedsConfirmation, int Accepted, int Review, int Missing)
{
    public static async Task<ProjectLocationPlan> ReadAsync(ProjectLayout layout, string? previousRoot,
        string? original, bool inspectFiles, CancellationToken ct,
        IReadOnlyDictionary<string, ProjectBackupFile>? backup = null, bool trial = false, bool immutable = false, string? database = null)
    {
        string root = layout.Root;
        await using var db = await new SqliteConnectionFactory(database ?? layout.DatabasePath, false, readOnly: true, immutable: immutable)
            .CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT root_path FROM scan_roots WHERE is_enabled=1 ORDER BY id LIMIT 1;";
        string? saved = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        string old = saved ?? previousRoot ?? layout.Root;
        bool changed = !string.Equals(old, root, StringComparison.OrdinalIgnoreCase);
        var rows = new List<ProjectPosition>();
        string? inconsistent = null;
        var claims = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        // Older supported schemas predate relative paths and file identity. Never add columns during inspection.
        var columns = new HashSet<string>(StringComparer.Ordinal);
        cmd.CommandText = "SELECT name FROM pragma_table_info('files');";
        await using (var info = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await info.ReadAsync(ct).ConfigureAwait(false)) columns.Add(info.GetString(0));
        string Column(string name, string fallback = "NULL") => columns.Contains(name) ? name : fallback;
        cmd.CommandText = $"""
            SELECT object_id,{Column("project_rel_path")},display_path,path_key,{Column("file_identity")},size_bytes,
                   {Column("mtime_utc_ticks")},{Column("identity_changed", "0")},file_status FROM files ORDER BY object_id;
            """;
        await using (var data = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await data.ReadAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                long id = data.GetInt64(0);
                string status = data.GetString(8);
                bool occupied = !data.IsDBNull(3) && status != "detached";
                if (!occupied && status is not ("missing" or "detached"))
                    throw new InvalidDataException($"无法确认第 {id} 条记录对应的文件位置。");
                string? relative = data.IsDBNull(1) ? ProjectLayout.TryGetProjectRelativePath(old, data.GetString(2))
                    : data.GetString(1).Replace('/', '\\');
                if (string.IsNullOrWhiteSpace(relative) || !ValidRelative(relative))
                    throw new InvalidDataException($"记录 {id} 的项目内位置无效。{relative}");
                if (occupied)
                {
                    if (!claims.TryGetValue(relative, out var ids)) claims[relative] = ids = [];
                    ids.Add(id);
                }
                if (!string.Equals(data.GetString(2), Path.Combine(old, relative), StringComparison.OrdinalIgnoreCase) &&
                    (saved is not null || backup is not null || !inspectFiles))
                    inconsistent ??= $"记录 {id} 的位置与当前项目不一致，请检查项目来源。\n{relative}";
                rows.Add(new(id, relative, occupied, data.IsDBNull(4) ? null : data.GetString(4),
                    data.IsDBNull(5) ? null : data.GetInt64(5), data.IsDBNull(6) ? null : data.GetInt64(6),
                    data.GetBoolean(7), status == "missing"));
            }
        }
        var conflicts = claims.Where(pair => pair.Value.Count > 1)
            .Select(pair => $"{pair.Key}（记录 {string.Join("、", pair.Value)}）").ToArray();
        if (conflicts.Length > 0)
            throw new InvalidDataException("多条记录指向同一个文件，无法继续。请检查以下位置。\n" + string.Join("\n", conflicts));

        if (inconsistent is not null) throw new InvalidDataException(inconsistent);
        int accepted = 0, review = 0, missing = 0;
        bool confirm = false;
        if (inspectFiles || changed || backup is not null)
        {
            for (int index = 0; index < rows.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                ProjectPosition row = rows[index];
                string relative = row.Relative;
                string path = Path.Combine(root, relative);
                if (!row.Occupied) { missing++; continue; }
                if (backup is not null)
                {
                    if (!backup.TryGetValue(relative, out var packed))
                    {
                        rows[index] = row with { Missing = true };
                        missing++;
                        continue;
                    }
                    bool sameVersion = packed.SizeBytes == row.Size && packed.LastWriteUtcTicks == row.Ticks;
                    bool matches = !row.Pending && (row.Identity != null && packed.SourceIdentity != null
                        ? row.Identity == packed.SourceIdentity && (FileIdentity.Reliable(row.Identity) || sameVersion) : sameVersion);
                    rows[index] = row with
                    {
                        Identity = trial ? null : FileIdentity.TryRead(path), Accepted = matches,
                        Pending = !matches, Missing = false,
                        RestoredTicks = matches && !trial ? File.GetLastWriteTimeUtc(path).Ticks : null
                    };
                    if (matches) accepted++; else review++;
                    continue;
                }

                var info = new FileInfo(path);
                if (!info.Exists) { missing++; rows[index] = row with { Missing = true }; continue; }
                layout.RequireResearchFile(path);
                string? identity = FileIdentity.TryRead(path);
                bool matched = FileIdentity.Reliable(identity) && identity == row.Identity;
                if (!matched && !row.Pending)
                {
                    string? source = original is null ? null : Path.Combine(original, relative);
                    bool? verified = null;
                    if (source != null && File.Exists(source))
                    {
                        try
                        {
                            ProjectLayout.ForRoot(original!).RequireResearchFile(source);
                            verified = row.Identity != null && await SameContentAsync(source, path, row.Identity, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // 单个原件不可读时只能由用户确认，不影响其余文件核对。
                        }
                    }
                    if (verified.HasValue) matched = verified.Value;
                    else
                    {
                        confirm = true;
                        matched = row.Size == info.Length && row.Ticks == info.LastWriteTimeUtc.Ticks;
                    }
                }
                matched &= !row.Pending;
                rows[index] = row with { Accepted = matched, Identity = identity, Pending = !matched, Missing = false };
                if (matched) accepted++; else review++;
            }
        }
        return new(old, root, rows, confirm, accepted, review, missing);
    }

    internal static bool ValidRelative(string relative) =>
        !Path.IsPathRooted(relative) && relative.Split('\\', '/').All(part =>
            part.Length > 0 && !part.EndsWith('.') && !part.EndsWith(' ') &&
            part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !ProjectNestingRules.IsManagementDirectoryName(part));

    private static async Task<bool> SameContentAsync(string source, string target, string expected, CancellationToken ct)
    {
        await using var left = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var right = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (FileIdentity.ReadHandle(left.SafeFileHandle) != expected || left.Length != right.Length) return false;
        byte[] first = await SHA256.HashDataAsync(left, ct).ConfigureAwait(false);
        byte[] second = await SHA256.HashDataAsync(right, ct).ConfigureAwait(false);
        return first.SequenceEqual(second);
    }

    public async Task ApplyAsync(string database, CancellationToken token)
    {
        await using var queue = new SqliteWriteQueue(new SqliteConnectionFactory(database, false, false));
        await queue.EnqueueHighAsync(async (db, tx, ct) =>
        {
            await using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            // 先释放键，避免不同旧路径恰好互换时触发中间状态的唯一约束。
            cmd.CommandText = "UPDATE files SET path_key=NULL WHERE path_key IS NOT NULL;";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            cmd.CommandText = """
                UPDATE files SET display_path=$path, path_key=$key, parent_dir_key=$parent, project_rel_path=$rel,
                    file_identity=CASE WHEN $accept THEN $identity ELSE file_identity END,
                    identity_changed=$pending,
                    file_status=CASE WHEN file_status='detached' THEN file_status WHEN $missing THEN 'missing'
                                     WHEN $pending THEN 'changed' WHEN $accept AND file_status='missing' THEN 'accessible'
                                     ELSE file_status END,
                    mtime_utc_ticks=COALESCE($ticks,mtime_utc_ticks), mtime_utc=COALESCE($seconds,mtime_utc)
                WHERE object_id=$id;
                """;
            foreach (var row in Rows)
            {
                ct.ThrowIfCancellationRequested();
                string path = Path.Combine(NewRoot, row.Relative);
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$path", path);
                cmd.Parameters.AddWithValue("$key", row.Occupied ? PathNormalizer.ToPathKey(path) : DBNull.Value);
                cmd.Parameters.AddWithValue("$parent", PathNormalizer.ToParentDirKey(path));
                cmd.Parameters.AddWithValue("$rel", row.Relative);
                cmd.Parameters.AddWithValue("$accept", row.Accepted);
                cmd.Parameters.AddWithValue("$identity", (object?)row.Identity ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$missing", row.Missing);
                cmd.Parameters.AddWithValue("$pending", row.Pending);
                cmd.Parameters.AddWithValue("$id", row.Id);
                cmd.Parameters.AddWithValue("$ticks", (object?)row.RestoredTicks ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$seconds", row.RestoredTicks is long ticks
                    ? new DateTimeOffset(ticks, TimeSpan.Zero).ToUnixTimeSeconds() : DBNull.Value);
                if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                    throw new InvalidDataException($"记录 {row.Id} 已变化，请重试。");
            }
            await ProjectDatabasePaths.RewriteIgnoreRulesAsync(db, tx, OldRoot, NewRoot, ct).ConfigureAwait(false);
            await ProjectDatabasePaths.EnsureScanRootAsync(db, tx, NewRoot, ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }
}
