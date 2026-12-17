namespace DistributedVault.Core;

public static class VaultPath
{
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var startsWithSeparator = path[0] is '/' or '\\';
        var isUnc = path.StartsWith(@"\\", StringComparison.Ordinal) ||
                    path.StartsWith("//", StringComparison.Ordinal);
        if (path.Contains(':') || Path.IsPathRooted(path) || startsWithSeparator || isUnc)
            throw new ArgumentException(
                "Vault paths must be relative logical paths (for example 'docs/note.txt'), not OS file paths.",
                nameof(path));

        var value = path.Replace('\\', '/').Trim('/');
        if (value.Length == 0)
            throw new ArgumentException("The vault path cannot be empty.", nameof(path));

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s is "." or ".."))
            throw new ArgumentException("Relative path segments are not allowed.", nameof(path));

        return string.Join('/', segments);
    }

    public static bool IsUnder(string path, string prefix)
    {
        if (prefix.Length == 0)
            return true;
        return string.Equals(path, prefix, StringComparison.Ordinal) ||
               path.StartsWith(prefix + "/", StringComparison.Ordinal);
    }

    public static string Parent(string path)
    {
        var index = path.LastIndexOf('/');
        return index < 0 ? string.Empty : path[..index];
    }
}
