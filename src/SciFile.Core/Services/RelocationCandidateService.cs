using System.IO;
using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;

namespace SciFile.Core.Services;

public sealed record RelocationCandidate(
    string DisplayPath,
    string PathKey,
    int ConfidenceScore,
    string MatchReason,
    long? ExistingObjectId,
    bool IsEmptyShell,
    long SizeBytes,
    long MtimeUtc);

/// <summary>
/// 失联文件候选重定位推荐服务：综合文件名、精确体积、修改时间与已建档空壳记录生成排序推荐清单。
/// </summary>
public sealed class RelocationCandidateService
{
    private readonly SqliteConnectionFactory _connectionFactory;

    public RelocationCandidateService(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<IReadOnlyList<RelocationCandidate>> FindCandidatesAsync(
        long missingObjectId,
        int maxCandidates = 25,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        string? missingNameKey = null;
        string? missingExt = null;
        long? missingSize = null;
        long? missingMtime = null;
        string? oldPathKey = null;

        await using (var targetCmd = conn.CreateCommand())
        {
            targetCmd.CommandText = """
                SELECT f.name_key, COALESCE(f.ext, ''), f.size_bytes, f.mtime_utc, f.path_key
                FROM files f
                INNER JOIN objects o ON o.id = f.object_id
                WHERE o.id = $id AND o.kind = 'file';
                """;
            targetCmd.Parameters.AddWithValue("$id", missingObjectId);
            await using var r = await targetCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return Array.Empty<RelocationCandidate>();
            }
            missingNameKey = r.GetString(0);
            missingExt = r.GetString(1);
            missingSize = r.IsDBNull(2) ? null : r.GetInt64(2);
            missingMtime = r.IsDBNull(3) ? null : r.GetInt64(3);
            oldPathKey = r.IsDBNull(4) ? null : r.GetString(4);
        }

        var scored = new Dictionary<string, RelocationCandidate>(StringComparer.Ordinal);

        // 1. 检索库中已有的可访问文件（包含刚重扫产生的新空壳记录）
        await using (var dbCmd = conn.CreateCommand())
        {
            dbCmd.CommandText = """
                SELECT o.id, f.display_path, f.path_key, f.name_key, COALESCE(f.ext, ''),
                       COALESCE(f.size_bytes, 0), COALESCE(f.mtime_utc, 0),
                       (
                           (SELECT CASE WHEN trim(COALESCE(summary, '')) = '' THEN 0 ELSE 1 END FROM objects WHERE id = o.id) +
                           (SELECT COUNT(1) FROM field_values WHERE object_id = o.id) +
                           (SELECT COUNT(1) FROM object_tags WHERE object_id = o.id) +
                           (SELECT COUNT(1) FROM comments WHERE object_id = o.id) +
                           (SELECT COUNT(1) FROM file_links WHERE object_a_id = o.id OR object_b_id = o.id) +
                           (SELECT COUNT(1) FROM object_derivations WHERE source_object_id = o.id OR target_object_id = o.id) +
                           (SELECT COUNT(1) FROM collection_items WHERE object_id = o.id) +
                           (SELECT COUNT(1) FROM object_covers WHERE object_id = o.id)
                       ) AS non_empty_signals
                FROM files f
                INNER JOIN objects o ON o.id = f.object_id
                WHERE o.id != $id
                  AND o.record_status != 'trashed'
                  AND f.file_status IN ('accessible', 'changed')
                  AND f.path_key IS NOT NULL
                  AND (
                      f.name_key = $nameKey
                      OR ($size IS NOT NULL AND f.size_bytes = $size AND ($mtime IS NOT NULL AND f.mtime_utc = $mtime OR f.ext = $ext))
                  )
                LIMIT 200;
                """;
            dbCmd.Parameters.AddWithValue("$id", missingObjectId);
            dbCmd.Parameters.AddWithValue("$nameKey", missingNameKey);
            dbCmd.Parameters.AddWithValue("$ext", missingExt);
            dbCmd.Parameters.AddWithValue("$size", (object?)missingSize ?? DBNull.Value);
            dbCmd.Parameters.AddWithValue("$mtime", (object?)missingMtime ?? DBNull.Value);

            await using var r = await dbCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long existingId = r.GetInt64(0);
                string displayPath = r.GetString(1);
                string pathKey = r.GetString(2);
                string nameKey = r.GetString(3);
                string ext = r.GetString(4);
                long size = r.GetInt64(5);
                long mtime = r.GetInt64(6);
                bool isEmptyShell = r.GetInt64(7) == 0;

                if (string.Equals(pathKey, oldPathKey, StringComparison.Ordinal) ||
                    !File.Exists(PathNormalizer.ToLongPath(displayPath)))
                {
                    continue;
                }

                (int score, string reason) = ScoreMatch(missingNameKey, missingExt, missingSize, missingMtime, nameKey, ext, size, mtime, isEmptyShell);
                if (score > 0)
                {
                    scored[pathKey] = new RelocationCandidate(displayPath, pathKey, score, reason, existingId, isEmptyShell, size, mtime);
                }
            }
        }

        // 2. 补充直接枚举在线扫描根目录磁盘上尚未入库的文件
        var ignoreMatcher = await ScanIgnoreMatcher.LoadAsync(conn, Array.Empty<string>(), cancellationToken).ConfigureAwait(false);
        var roots = new List<(string RootPath, bool IncludeSubdirs)>();
        await using (var rootCmd = conn.CreateCommand())
        {
            rootCmd.CommandText = "SELECT root_path, include_subdirs FROM scan_roots WHERE entry_type = 'dir' AND is_enabled = 1;";
            await using var r = await rootCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                roots.Add((r.GetString(0), r.GetInt64(1) == 1));
            }
        }

        var scannedLimit = 10_000;
        foreach ((string rootPath, bool includeSubdirs) in roots)
        {
            if (cancellationToken.IsCancellationRequested || scannedLimit <= 0) break;
            string longRoot = PathNormalizer.ToLongPath(rootPath);
            if (!Directory.Exists(longRoot)) continue;

            var dirs = new Queue<string>();
            dirs.Enqueue(rootPath);
            while (dirs.Count > 0 && scannedLimit > 0)
            {
                string dir = dirs.Dequeue();
                string[] files;
                try
                {
                    files = Directory.GetFiles(PathNormalizer.ToLongPath(dir));
                }
                catch
                {
                    continue;
                }

                foreach (string f in files)
                {
                    if (--scannedLimit <= 0 || cancellationToken.IsCancellationRequested) break;
                    string norm = PathNormalizer.NormalizeDisplayPath(f);
                    string pKey = PathNormalizer.ToPathKey(norm);
                    if (string.Equals(pKey, oldPathKey, StringComparison.Ordinal) || scored.ContainsKey(pKey))
                    {
                        continue;
                    }

                    string fileName = Path.GetFileName(norm);
                    if (ignoreMatcher.ShouldIgnoreFile(pKey, fileName)) continue;

                    try
                    {
                        var info = new FileInfo(PathNormalizer.ToLongPath(norm));
                        string fNameKey = info.Name.ToLowerInvariant();
                        string fExt = info.Extension.ToLowerInvariant();
                        long fSize = info.Length;
                        long fMtime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds();
                        (int score, string reason) = ScoreMatch(missingNameKey, missingExt, missingSize, missingMtime, fNameKey, fExt, fSize, fMtime, isEmptyShell: true);
                        if (score >= 50)
                        {
                            scored[pKey] = new RelocationCandidate(norm, pKey, score, reason + "（尚未添加到列表）", null, true, fSize, fMtime);
                        }
                    }
                    catch
                    {
                    }
                }

                if (includeSubdirs)
                {
                    try
                    {
                        foreach (string sub in Directory.GetDirectories(PathNormalizer.ToLongPath(dir)))
                        {
                            var dirInfo = new DirectoryInfo(sub);
                            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            string subDisplay = PathNormalizer.NormalizeDisplayPath(sub);
                            string subKey = PathNormalizer.ToPathKey(subDisplay);
                            if (ignoreMatcher.ShouldIgnoreDirectory(subKey, dirInfo.Name)) continue;
                            dirs.Enqueue(subDisplay);
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }

        return scored.Values
            .OrderByDescending(c => c.ConfidenceScore)
            .ThenByDescending(c => c.IsEmptyShell)
            .ThenBy(c => c.DisplayPath, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(maxCandidates, 1, 100))
            .ToArray();
    }

    private static (int Score, string Reason) ScoreMatch(
        string targetNameKey,
        string targetExt,
        long? targetSize,
        long? targetMtime,
        string candNameKey,
        string candExt,
        long candSize,
        long candMtime,
        bool isEmptyShell)
    {
        bool sameName = string.Equals(targetNameKey, candNameKey, StringComparison.Ordinal);
        bool sameExt = string.Equals(targetExt, candExt, StringComparison.Ordinal);
        bool sameSize = targetSize is long ts && ts == candSize;
        bool sameMtime = targetMtime is long tm && tm == candMtime;

        string suffix = isEmptyShell ? "暂无整理信息" : "已有整理信息";
        if (sameName && sameSize && sameMtime)
        {
            return (100, $"文件名、大小和修改时间均相同（{suffix}）");
        }
        if (sameName && sameSize)
        {
            return (85, $"文件名和大小相同（{suffix}）");
        }
        if (sameSize && sameMtime && sameExt)
        {
            return (78, $"格式、大小和修改时间相同，可能改过名（{suffix}）");
        }
        if (sameName)
        {
            return (55, $"文件名相同（{suffix}）");
        }
        if (sameSize && sameExt)
        {
            return (35, $"格式和大小相同（{suffix}）");
        }
        return (0, string.Empty);
    }
}
