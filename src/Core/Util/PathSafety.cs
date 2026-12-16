using System.Text;

namespace PkgForge.Core.Util;

/// <summary>
/// Turns names that are legal inside a PFS image (case-sensitive, almost any character) into names
/// that are safe to create on Windows, without ever escaping the destination folder.
/// </summary>
public static class PathSafety
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly char[] Invalid = { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

    /// <summary>Sanitises one path component. Returns the input unchanged when it is already safe.</summary>
    public static string SafeComponent(string name)
    {
        if (string.IsNullOrEmpty(name)) return "_";
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(c < 0x20 || Array.IndexOf(Invalid, c) >= 0 ? '_' : c);
        string s = sb.ToString();
        // Windows silently strips trailing dots and spaces, which would make two names collide
        string trimmed = s.TrimEnd('.', ' ');
        if (trimmed.Length != s.Length)
            s = trimmed + new string('_', s.Length - trimmed.Length);
        if (s is "." or ".." || s.Length == 0) return "_" + s.Replace('.', '_');
        string stem = s;
        int dot = s.IndexOf('.');
        if (dot > 0) stem = s[..dot];
        if (Reserved.Contains(stem)) s = "_" + s;
        return s;
    }

    /// <summary>Sanitises a display string (title, template result) into a folder or file name.</summary>
    public static string SafeFileName(string name, int maxLength = 120)
    {
        var sb = new StringBuilder(name.Length);
        bool lastSpace = false;
        foreach (char raw in name)
        {
            char c = raw;
            if (c == ':' || c == '/' || c == '\\' || c == '|') c = '-';
            else if (c < 0x20 || Array.IndexOf(Invalid, c) >= 0 || c == '\u2122' || c == '\u00AE') c = ' ';
            if (c == ' ')
            {
                if (lastSpace) continue;
                lastSpace = true;
            }
            else lastSpace = false;
            sb.Append(c);
        }
        string s = sb.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length > maxLength) s = s[..maxLength].TrimEnd('.', ' ');
        if (s.Length == 0) return "_";
        string stem = s;
        int dot = s.IndexOf('.');
        if (dot > 0) stem = s[..dot];
        if (Reserved.Contains(stem)) s = "_" + s;
        return s;
    }

    /// <summary>Adds the \\?\ prefix so paths longer than MAX_PATH work on any Windows configuration.</summary>
    public static string Long(string path)
    {
        if (!OperatingSystem.IsWindows()) return path;
        path = Path.GetFullPath(path);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }

    /// <summary>True when <paramref name="candidate"/> is the same as or inside <paramref name="root"/>.</summary>
    public static bool IsInside(string root, string candidate)
    {
        string r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string c = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return c.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns <paramref name="path"/> or, if it already exists or is taken, "name (2)", "name (3)"…</summary>
    public static string MakeUnique(string path, Func<string, bool> isTaken)
    {
        if (!isTaken(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? "";
        string ext = Path.GetExtension(path);
        string stem = Path.GetFileNameWithoutExtension(path);
        // Folder names may legitimately contain dots ("Game v1.02"); only treat .pkg-like tails as extensions
        if (ext.Length > 5 || ext.Any(char.IsWhiteSpace)) { stem += ext; ext = ""; }
        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!isTaken(candidate)) return candidate;
        }
    }
}
