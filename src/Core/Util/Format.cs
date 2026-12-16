using System.Globalization;

namespace PkgForge.Core.Util;

public static class Format
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB" };

    /// <summary>Formats a byte count with binary units (1 KB = 1024 B), e.g. "4.37 GB".</summary>
    public static string Size(long bytes)
    {
        if (bytes < 0) return "?";
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < Units.Length - 1) { v /= 1024; u++; }
        return u == 0
            ? $"{bytes} B"
            : string.Create(CultureInfo.InvariantCulture, $"{v:0.##} {Units[u]}");
    }

    public static string Duration(TimeSpan t)
    {
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes:00}m";
        if (t.TotalMinutes >= 1) return $"{t.Minutes}m {t.Seconds:00}s";
        return string.Create(CultureInfo.InvariantCulture, $"{t.TotalSeconds:0.0}s");
    }

    public static string Hex(byte[]? data) => data == null ? "" : Convert.ToHexString(data);

    public static byte[]? ParseHex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim().Replace(" ", "").Replace("-", "");
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (text.Length % 2 != 0) return null;
        try { return Convert.FromHexString(text); } catch (FormatException) { return null; }
    }

    /// <summary>Decodes the BCD firmware value of SYSTEM_VER (0x05050000 → "5.05").</summary>
    public static string SystemVersion(uint value)
    {
        if (value == 0) return "";
        uint major = (value >> 24) & 0xFF;
        uint minor = (value >> 16) & 0xFF;
        return $"{major:X}.{minor:X2}";
    }

    /// <summary>Region implied by the two-letter publisher prefix of a content ID.</summary>
    public static string RegionFromContentId(string contentId)
    {
        if (contentId.Length < 2) return "";
        return contentId[..2].ToUpperInvariant() switch
        {
            "UP" => "US",
            "EP" => "EU",
            "JP" => "JP",
            "HP" => "ASIA",
            "KP" => "KR",
            "IP" => "INT",
            "UT" or "ET" or "JT" or "HT" or "KT" => "TEST",
            var other => other,
        };
    }
}
