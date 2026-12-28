namespace RustText.Demo;

// A lexical key for file identity, not a path to pass to the file system.
internal static class FilePathIdentity
{
    private const string ExtendedPrefix = @"\\?\";
    private const string UncPrefix = @"UNC\";

    public static IEqualityComparer<string> Comparer { get; } = OperatingSystem.IsWindows()
        ? new WindowsPathComparer() : StringComparer.Ordinal;

    private sealed class WindowsPathComparer : IEqualityComparer<string>
    {
        public bool Equals(string? left, string? right) => StringComparer.OrdinalIgnoreCase.Equals(Key(left), Key(right));
        public int GetHashCode(string path) => StringComparer.OrdinalIgnoreCase.GetHashCode(Key(path)!);
    }

    private static string? Key(string? path)
    {
        if (path is null) return null;
        var extended = path.StartsWith(ExtendedPrefix, StringComparison.Ordinal);
        if (!extended && !path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
        var qualified = path.AsSpan(ExtendedPrefix.Length);
        var unc = extended && qualified.StartsWith(UncPrefix, StringComparison.OrdinalIgnoreCase);
        if (!unc && (qualified.Length < 3 || !char.IsAsciiLetter(qualified[0]) || qualified[1] != ':' || qualified[2] != '\\'))
            return path; // Do not fold arbitrary device or volume paths into ordinary file paths.

        // The extended namespace bypasses Win32 normalization. Fold only ordinary drive or UNC paths
        // that don't rely on that behavior. This comparison never probes the drive or share.
        var relative = qualified[(unc ? UncPrefix.Length : 3)..];
        if (relative.IndexOfAny("/\0:*?\"<>|") >= 0) return path;
        var components = 0;
        foreach (var range in relative.Split('\\'))
        {
            var name = relative[range];
            if (name.IsEmpty || name[^1] is '.' or ' ') return path;
            components++;
        }
        if (unc && components < 2) return path;

        var fileName = relative[(relative.LastIndexOf('\\') + 1)..];
        if (!unc && IsDosDeviceName(fileName)) return path;
        return unc ? @"\\" + path[(ExtendedPrefix.Length + UncPrefix.Length)..] : path[ExtendedPrefix.Length..];
    }

    private static bool IsDosDeviceName(ReadOnlySpan<char> name)
    {
        var dot = name.IndexOf('.');
        if (dot >= 0) name = name[..dot].TrimEnd(' ');
        return name.Equals("CON", StringComparison.OrdinalIgnoreCase) || name.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || name.Equals("AUX", StringComparison.OrdinalIgnoreCase) || name.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase)
            || name.Length == 4 && (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                (char.IsAsciiDigit(name[3]) || name[3] is '¹' or '²' or '³');
    }
}
