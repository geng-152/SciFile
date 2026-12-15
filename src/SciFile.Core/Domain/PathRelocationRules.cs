namespace SciFile.Core.Domain;

public static class PathRelocationRules
{
    /// <summary>键是否落在根键内（相等或按段边界位于其下）；大小写不敏感的比较由小写键承担。</summary>
    public static bool IsUnderRoot(string pathKey, string rootKey)
    {
        if (pathKey.Length == 0 || rootKey.Length == 0)
        {
            return false;
        }

        if (string.Equals(pathKey, rootKey, StringComparison.Ordinal))
        {
            return true;
        }

        return pathKey.StartsWith(rootKey.TrimEnd('\\') + "\\", StringComparison.Ordinal);
    }
}
