using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SciFile.Core.Data;

namespace SciFile.Core.Projects;

/// <summary>回读 ZIP 与接收解压目录共用同一套清单、记录与路径核对规则。</summary>
internal static class ProjectBackupVerification
{
    private const string Identity = @".scifile\project.json";
    private const string Database = @".scifile\scifile.db";
    private const string Retry = "请将备份重新解压到另一个空文件夹。";
    private static string Key(string path) => path.Replace('/', '\\');

    internal static async Task RejectOrphanAsync(ProjectLayout layout, ProjectManifest project, CancellationToken ct)
    {
        if (File.Exists(Path.Combine(layout.ScifileDirectory, ProjectInstall.ListName)))
            throw new InvalidDataException($"无法确认解压出的项目是否完整。{Retry}");
        // 旧包可能在科研目录中碰到同名清单，从而改用管理目录下的随机清单名。
        var candidates = Directory.EnumerateFiles(layout.ScifileDirectory, "backup-manifest-*.json")
            .Prepend(Path.Combine(layout.Root, "manifest.json"));
        foreach (string path in candidates)
        {
            if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) continue;
            try
            {
                await using var stream = File.OpenRead(path);
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                var data = json.RootElement;
                if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("formatVersion", out var version)
                    && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int number) && number == 1
                    && data.TryGetProperty("projectId", out var id) && id.ValueKind == JsonValueKind.String
                    && id.GetString() == project.ProjectId && data.TryGetProperty("sourceRoot", out _)
                    && data.TryGetProperty("knownMissing", out _) && data.TryGetProperty("files", out var list)
                    && list.ValueKind == JsonValueKind.Array)
                    throw new InvalidDataException("这份备份来自旧开发版，当前版本无法打开。请保留原压缩包和科研文件。");
            }
            catch (JsonException) { /* 普通科研文件可能重名。 */ }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 普通科研清单读取失败交给扫描器，不能因此阻止打开整个项目。
            }
        }
    }

    private static Dictionary<string, ProjectBackupFile> Index(ProjectBackupManifest manifest)
    {
        if (manifest.FormatVersion != ProjectBackupManifest.CurrentFormat ||
            !Guid.TryParseExact(manifest.BackupId, "N", out _) ||
            !Guid.TryParseExact(manifest.ProjectId, "N", out _) || !DateTimeOffset.TryParse(manifest.CreatedAtUtc, out _) ||
            string.IsNullOrWhiteSpace(manifest.SourceRoot) || !Path.IsPathFullyQualified(manifest.SourceRoot) ||
            manifest.Files is null || manifest.KnownMissing is null || manifest.SkippedLinks is null)
            throw new InvalidDataException($"无法识别备份版本或文件清单。{Retry}");
        var files = new Dictionary<string, ProjectBackupFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.RelativePath) || file.SizeBytes < 0 ||
                file.Sha256 is not { Length: 64 } || !file.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException($"备份中的文件信息无效。{Retry}");
            string name = Key(file.RelativePath);
            bool valid = name is Identity or Database ||
                (name.StartsWith(@".scifile\covers\", StringComparison.Ordinal)
                    ? ProjectLocationPlan.ValidRelative(name[@".scifile\covers\".Length..])
                    : ProjectLocationPlan.ValidRelative(name));
            if (!valid || !files.TryAdd(name, file))
                throw new InvalidDataException($"备份路径无效或重复 {name}。{Retry}");
        }
        if (!files.ContainsKey(Identity) || !files.ContainsKey(Database))
            throw new InvalidDataException($"备份缺少项目信息或整理记录。{Retry}");
        return files;
    }

    internal static async Task VerifyPackageAsync(string path, string prefix, ProjectBackupManifest expected,
        IProgress<ProjectBackupProgress>? progress, CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("SciFile-verify-");
        try
        {
            var layout = ProjectLayout.ForRoot(temp.FullName);
            using var archive = ZipFile.OpenRead(path);
            string list = prefix + ProjectBackupService.ManifestEntryName;
            var manifestEntry = archive.GetEntry(list) ?? throw new InvalidDataException("备份缺少清单。");
            await using (var input = manifestEntry.Open())
            {
                using var reader = new StreamReader(input);
                if (await reader.ReadToEndAsync(ct).ConfigureAwait(false) != JsonSerializer.Serialize(expected, ProjectBackupService.JsonOptions))
                    throw new InvalidDataException("写入的备份清单不一致。");
            }
            var index = Index(expected);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long bytes = 0, total = expected.Files.Sum(f => f.SizeBytes);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry == manifestEntry) continue;
                if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("备份中的项目文件夹有误，请重新备份。");
                string key = Key(entry.FullName[prefix.Length..]);
                if (!seen.Add(key) || !index.TryGetValue(key, out var file) || entry.Length != file.SizeBytes ||
                    entry.FullName != prefix + file.RelativePath.Replace('\\', '/'))
                    throw new InvalidDataException($"备份中文件重复或与清单不符，请重新备份。 {key}");
                progress?.Report(new(ProjectBackupPhase.Verifying, $"正在检查 {key}", seen.Count - 1, index.Count, bytes, total));
                await using var input = entry.Open();
                await using Stream output = key.StartsWith(@".scifile\", StringComparison.Ordinal)
                    ? CreateManagementFile(layout.Root, key) : Stream.Null;
                string hash = await ProjectBackupService.CopyWithHashAsync(input, output, ct).ConfigureAwait(false);
                if (!hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"备份中的文件与原文件不一致，请重新备份。\n{key}");
                bytes += entry.Length;
            }
            if (seen.Count != index.Count) throw new InvalidDataException("有文件未能写入备份，请重新备份。");
            progress?.Report(new(ProjectBackupPhase.Verifying, "正在检查整理信息能否恢复…", index.Count, index.Count, bytes, total));
            var project = await layout.ReadManifestAsync(ct).ConfigureAwait(false);
            var plan = await CheckRecordsAsync(layout, project, expected, index, true, ct).ConfigureAwait(false);
            await layout.WriteManifestAsync(project.WithNewIdentity() with { PendingBackupId = null }, ct).ConfigureAwait(false);
            await plan.ApplyAsync(layout.DatabasePath, ct).ConfigureAwait(false);
            await DatabaseMigrator.InspectAsync(layout.DatabasePath, ct, full: true).ConfigureAwait(false);
            await ProjectIntegrity.VerifyAsync(layout.DatabasePath, layout.CoversDirectory, ct).ConfigureAwait(false);
        }
        finally { temp.Delete(true); }
    }

    private static FileStream CreateManagementFile(string root, string relative)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    internal static async Task<ProjectLocationPlan> CheckExtractedAsync(ProjectLayout layout, ProjectManifest project,
        IProgress<ProjectBackupProgress>? progress, CancellationToken ct)
    {
        string list = Path.Combine(layout.ScifileDirectory, ProjectInstall.ListName);
        if (!File.Exists(list) || File.GetAttributes(list).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"备份清单缺失或无法读取。{Retry}");
        ProjectBackupManifest manifest;
        try
        {
            await using var stream = File.OpenRead(list);
            manifest = await JsonSerializer.DeserializeAsync<ProjectBackupManifest>(stream, ProjectBackupService.JsonOptions, ct)
                .ConfigureAwait(false) ?? throw new InvalidDataException($"清单为空。{Retry}");
        }
        catch (JsonException ex) { throw new InvalidDataException($"备份清单损坏。{Retry}", ex); }
        var index = Index(manifest);
        long bytes = 0, total = index.Values.Sum(f => f.SizeBytes);
        var differences = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(layout.Root));
        while (stack.TryPop(out var parent))
        {
            foreach (var item in parent.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                string name = Key(Path.GetRelativePath(layout.Root, item.FullName));
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) { differences.Add($"链接 {name}"); continue; }
                if (item is DirectoryInfo child) { stack.Push(child); continue; }
                if (item.FullName.Equals(list, StringComparison.OrdinalIgnoreCase)) continue;
                if (!index.TryGetValue(name, out var expected) || !seen.Add(name))
                {
                    differences.Add($"多出 {name}");
                    continue;
                }
                progress?.Report(new(ProjectBackupPhase.Verifying, $"核对 {name}", seen.Count - 1, index.Count, bytes, total));
                await using var input = File.OpenRead(item.FullName);
                if (input.Length != expected.SizeBytes || !Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false))
                        .Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
                    differences.Add($"改动 {name}");
                bytes += input.Length;
            }
        }
        differences.AddRange(index.Keys.Where(key => !seen.Contains(key)).Select(key => $"缺少 {key}"));
        if (differences.Count != 0)
            throw new InvalidDataException($"备份内容与清单不一致。{Retry}\n" + string.Join("\n", differences));
        progress?.Report(new(ProjectBackupPhase.Verifying, "正在检查项目的整理信息…", index.Count, index.Count, bytes, total));
        return await CheckRecordsAsync(layout, project, manifest, index, false, ct).ConfigureAwait(false);
    }

    private static async Task<ProjectLocationPlan> CheckRecordsAsync(ProjectLayout layout, ProjectManifest project,
        ProjectBackupManifest manifest, Dictionary<string, ProjectBackupFile> files, bool trial, CancellationToken ct)
    {
        if (project.PendingBackupId != manifest.BackupId || project.ProjectId != manifest.ProjectId || project.Name != manifest.ProjectName)
            throw new InvalidDataException($"备份与项目信息不符。{Retry}");
        if (await DatabaseMigrator.InspectAsync(layout.DatabasePath, ct, full: true, immutable: !trial).ConfigureAwait(false) && trial)
            throw new InvalidDataException("当前版本无法读取这份备份中的整理信息。");
        var plan = await ProjectLocationPlan.ReadAsync(layout, manifest.SourceRoot, null, true, ct, backup: files, trial: trial, immutable: !trial)
            .ConfigureAwait(false);
        var rows = plan.Rows.ToDictionary(row => row.Id);
        var missing = new HashSet<long>();
        foreach (var item in manifest.KnownMissing)
        {
            if (item?.ObjectId is not long id || !missing.Add(id) || !rows.TryGetValue(id, out var row) ||
                string.IsNullOrWhiteSpace(item.RelativePath) || !row.Relative.Equals(Key(item.RelativePath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"备份中列出的缺失文件和项目记录不符。{Retry}");
        }
        foreach (var row in plan.Rows)
            if (row.Missing && !missing.Contains(row.Id))
                throw new InvalidDataException($"清单没有包含缺失记录 {row.Id} {row.Relative}。{Retry}");
        return plan;
    }
}
