using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SciFile.Core.Domain;
using SciFile.Core.Projects;

namespace SciFile.Core.Scanning;

/// <summary>
/// 统一判定路径是否属于自排除目录、忽略规则或符号链接/联接点。
/// </summary>
public sealed class ScanIgnoreMatcher
{
    private readonly List<string> _excludedDirKeys;
    private readonly HashSet<string> _exactPathKeys;
    private readonly List<Regex> _patternRegexes;

    private ScanIgnoreMatcher(
        List<string> excludedDirKeys,
        HashSet<string> exactPathKeys,
        List<Regex> patternRegexes)
    {
        _excludedDirKeys = excludedDirKeys;
        _exactPathKeys = exactPathKeys;
        _patternRegexes = patternRegexes;
    }

    public static async Task<ScanIgnoreMatcher> LoadAsync(
        SqliteConnection connection,
        IEnumerable<string> selfExcludedDirectories,
        CancellationToken cancellationToken = default)
    {
        var excludedDirs = new List<string>();
        foreach (string dir in selfExcludedDirectories)
        {
            if (!string.IsNullOrWhiteSpace(dir))
            {
                excludedDirs.Add(PathNormalizer.ToPathKey(dir));
            }
        }

        var exactPaths = new HashSet<string>(StringComparer.Ordinal);
        var patterns = new List<Regex>();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT rule_type, rule_key
            FROM ignore_rules
            WHERE is_enabled = 1;
            """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string ruleType = reader.GetString(0);
            string ruleKey = reader.GetString(1);
            if (ruleType == "exact_path")
            {
                exactPaths.Add(PathNormalizer.ToPathKey(ruleKey));
            }
            else if (ruleType is "pattern" or "default")
            {
                patterns.Add(GlobToRegex(ruleKey));
            }
        }

        return new ScanIgnoreMatcher(excludedDirs, exactPaths, patterns);
    }

    public bool IsSelfExcludedDirectory(string dirPathKey)
    {
        foreach (string excluded in _excludedDirKeys)
        {
            if (dirPathKey == excluded ||
                dirPathKey.StartsWith(excluded + "\\", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public bool ShouldIgnoreDirectory(string dirPathKey, string dirName)
    {
        if (ProjectNestingRules.IsManagementDirectoryName(dirName))
        {
            return true;
        }

        if (IsSelfExcludedDirectory(dirPathKey))
        {
            return true;
        }

        foreach (Regex regex in _patternRegexes)
        {
            if (regex.IsMatch(dirName) || regex.IsMatch(dirPathKey))
            {
                return true;
            }
        }

        return false;
    }

    public bool ShouldIgnoreFile(string pathKey, string fileName)
    {
        if (ProjectNestingRules.IsManagementDirectoryName(fileName))
        {
            return true;
        }

        if (IsSelfExcludedDirectory(pathKey))
        {
            return true;
        }

        if (_exactPathKeys.Contains(pathKey))
        {
            return true;
        }

        foreach (Regex regex in _patternRegexes)
        {
            if (regex.IsMatch(fileName) || regex.IsMatch(pathKey))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsReparsePoint(FileSystemInfo info)
        => (info.Attributes & FileAttributes.ReparsePoint) != 0;

    private static Regex GlobToRegex(string glob)
    {
        string escaped = Regex.Escape(glob.Trim())
            .Replace(@"\*", ".*", StringComparison.Ordinal)
            .Replace(@"\?", ".", StringComparison.Ordinal);
        return new Regex($"^{escaped}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }
}
