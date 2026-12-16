using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using PkgForge.Core.Model;
using PkgForge.Core.Ps4;
using PkgForge.Core.Ps5;
using PkgForge.Core.Util;

namespace PkgForge.Core;

/// <summary>Reads everything that can be learned about a package without extracting it.</summary>
public static class PackageInspector
{
    /// <summary>Identifies the container format from the first bytes of a file.</summary>
    public static PackageFormat Identify(string path)
    {
        try
        {
            if (Directory.Exists(path)) return PackageFormat.Folder;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Identify(fs, out _);
        }
        catch { return PackageFormat.Unknown; }
    }

    private static PackageFormat Identify(Stream s, out string magic)
    {
        var b = new byte[0x78];
        s.Position = 0;
        int n = s.ReadAtLeast(b, b.Length, false);
        magic = n >= 4 ? Encoding.ASCII.GetString(b, 1, 3) : "";
        if (n < 4 || b[0] != 0x7F)
        {
            // Not a CNT/FIH/LIH envelope: try the PS5 container backends (PFSC, exFAT, UFS2).
            return IdentifyPs5Container(s);
        }
        switch (magic)
        {
            case "FIH":
            case "LIH":
                return PackageFormat.Ps5;
            case "CNT":
                // A bare CNT is a PS4 package unless its content type marks it as PS5 metadata (_sc.pkg)
                if (n >= 0x78)
                {
                    uint type = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0x74));
                    if (type is >= 0x20 and <= 0x2F) return PackageFormat.Ps5;
                }
                return PackageFormat.Ps4;
            default:
                return PackageFormat.Unknown;
        }
    }

    /// <summary>
    /// Detects a PS5 container that is not a CNT/FIH/LIH envelope: an FFPFSC compressed image
    /// ('PFSC' magic), a raw exFAT image ("EXFAT   " at 0x03) or an FFPKG/UFS2 image (superblock
    /// magic 0x0004F553 at 1024 or 8192).
    /// </summary>
    private static PackageFormat IdentifyPs5Container(Stream s)
    {
        try
        {
            s.Position = 0;
            var head = new byte[16];
            int n = s.ReadAtLeast(head, head.Length, false);
            if (n >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(head) == 0x43534650)
                return PackageFormat.Ffpfsc;                       // 'PFSC'
            if (n >= 8 && head[3] == (byte)'E' && head[4] == (byte)'X' && head[5] == (byte)'F'
                && head[6] == (byte)'A' && head[7] == (byte)'T')
                return PackageFormat.ExFat;                        // "EXFAT   " at 0x03
            foreach (long sb in new long[] { 1024, 8192 })
            {
                if (s.Length <= sb) continue;
                s.Position = sb;
                var magic = new byte[4];
                if (s.ReadAtLeast(magic, 4, false) == 4
                    && BinaryPrimitives.ReadUInt32LittleEndian(magic) == 0x0004F553)
                    return PackageFormat.Ffpkg;                    // UFS2 superblock
            }
        }
        catch { /* fall through to Unknown */ }
        return PackageFormat.Unknown;
    }

    /// <summary>
    /// Inspects a package. Never throws for bad input: problems are reported through
    /// <see cref="PackageInfo.Error"/> and <see cref="PackageInfo.Warnings"/>.
    /// </summary>
    /// <param name="passcode">Optional 32-character passcode to test in addition to the defaults.</param>
    /// <param name="ekpfs">Optional 32-byte EKPFS to test.</param>
    public static PackageInfo Inspect(string path, string? passcode = null, byte[]? ekpfs = null)
    {
        FileInfo fi;
        try
        {
            fi = new FileInfo(path);
            if (!fi.Exists) return Failed(path, 0, default, PackageFormat.Unknown, "File not found.");
        }
        catch (Exception e)
        {
            return Failed(path, 0, default, PackageFormat.Unknown, e.Message);
        }

        PackageFormat format;
        string magic;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            format = Identify(fs, out magic);
        }
        catch (Exception e)
        {
            return Failed(path, fi.Length, fi.LastWriteTimeUtc, PackageFormat.Unknown, "Cannot open the file: " + e.Message);
        }

        try
        {
            return format switch
            {
                PackageFormat.Ps4 => InspectPs4(fi, passcode, ekpfs),
                PackageFormat.Ps5 => InspectPs5(fi, magic, passcode),
                PackageFormat.Ffpkg or PackageFormat.Ffpfsc or PackageFormat.ExFat or PackageFormat.Folder
                    => InspectPs5Container(fi, format),
                _ => InspectSplitPart(fi, passcode, ekpfs) ?? Failed(path, fi.Length, fi.LastWriteTimeUtc, PackageFormat.Unknown,
                    "Not a PlayStation package (no CNT/FIH signature). If this is part of a split download, open the first part."),
            };
        }
        catch (Exception e)
        {
            return Failed(path, fi.Length, fi.LastWriteTimeUtc, format, e.Message);
        }
    }

    /// <summary>
    /// A later part of a split download ("name_3.pkg") has no header of its own. When the first
    /// part ("name_0.pkg") sits beside it, describe the part using the first part's details.
    /// </summary>
    private static PackageInfo? InspectSplitPart(FileInfo fi, string? passcode, byte[]? ekpfs)
    {
        string stem = Path.GetFileNameWithoutExtension(fi.Name);
        int us = stem.LastIndexOf('_');
        if (us <= 0 || us == stem.Length - 1 || !stem[(us + 1)..].All(char.IsAsciiDigit)) return null;
        int index = int.Parse(stem[(us + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        if (index < 1) return null;
        string dir = fi.DirectoryName ?? "";
        string prefix = stem[..us];
        string first = Path.Combine(dir, prefix + "_0.pkg");
        if (!File.Exists(first) || Identify(first) == PackageFormat.Unknown) return null;
        int count = 0;
        while (File.Exists(Path.Combine(dir, $"{prefix}_{count}.pkg"))) count++;

        var head = Inspect(first, passcode, ekpfs);
        if (head.Error != null) return null;
        string how = head.Format == PackageFormat.Ps4
            ? "Join the parts (Tools → Join split parts) to get one package."
            : "Join the parts (Tools → Join split parts) to get one package file.";
        var part = new PackageInfo
        {
            Path = fi.FullName,
            FileSize = fi.Length,
            LastWriteUtc = fi.LastWriteTimeUtc,
            Format = head.Format,
            ContentId = head.ContentId,
            TitleId = head.TitleId,
            Title = head.Title,
            Category = head.Category,
            CategoryName = head.CategoryName,
            Kind = head.Kind,
            AppVersion = head.AppVersion,
            Version = head.Version,
            SystemVersion = head.SystemVersion,
            SdkVersion = head.SdkVersion,
            Region = head.Region,
            CreationDate = head.CreationDate,
            ContentType = head.ContentType,
            DrmType = head.DrmType,
            ContentFlags = head.ContentFlags,
            DeclaredSize = head.DeclaredSize,
            IsTruncated = true,
            IsFake = head.IsFake,
            Signing = $"Split part {index + 1} of {count}",
            KeyState = KeyState.Locked,
            LockReason = $"This is part {index + 1} of {count} of a split package and holds no header of its own; the details shown come from {Path.GetFileName(first)}. {how}",
            Icon = head.Icon,
            MetadataSource = first,
            Sfo = head.Sfo,
        };
        part.Warnings.Add($"Part {index + 1} of {count} of a split package (first part: {Path.GetFileName(first)}).");
        return part;
    }

    private static PackageInfo Failed(string path, long size, DateTime time, PackageFormat format, string error) => new()
    {
        Path = path, FileSize = size, LastWriteUtc = time, Format = format, Error = error,
        KeyState = KeyState.Unknown, LockReason = error,
    };

    /// <summary>
    /// Inspects a PS5 container that is not a CNT/FIH envelope — an FFPKG/UFS2 image, an FFPFSC
    /// compressed image, a raw exFAT image or an unpacked application folder — through the
    /// <see cref="Ps5.Ps5Container"/> front end. These carry no CNT metadata, so the title, IDs and
    /// versions are empty; the format, size and the file list are what can be reported.
    /// </summary>
    private static PackageInfo InspectPs5Container(FileInfo fi, PackageFormat format)
    {
        using var container = Ps5.Ps5Container.TryOpen(fi.FullName, out string? error);
        if (container == null)
            return Failed(fi.FullName, fi.Length, fi.LastWriteTimeUtc, format,
                "The PS5 container could not be opened: " + error);

        var entries = new List<PackageEntryInfo>();
        foreach (Ps5.Ps5Entry entry in container.ListEntries())
        {
            if (entry.IsDirectory) continue;
            entries.Add(new PackageEntryInfo
            {
                Name = entry.Path,
                IdName = entry.Path,
                Size = entry.Size,
                Offset = 0,
            });
        }
        var info = new PackageInfo
        {
            Path = fi.FullName,
            FileSize = fi.Length,
            LastWriteUtc = fi.LastWriteTimeUtc,
            Format = format,
            Kind = PackageKind.Game,
            Signing = "Container",
            KeyState = KeyState.FakeKey,
            Entries = entries,
        };
        info.Warnings.Add($"{container.DisplayName} — listed and extracted through the PS5 container backend; it carries no CNT metadata, so the title, IDs and versions are empty.");
        return info;
    }

    // ------------------------------------------------------------------ PS4

    private static PackageInfo InspectPs4(FileInfo fi, string? passcode, byte[]? ekpfs)
    {
        using var pkg = Ps4Package.Open(fi.FullName);
        var h = pkg.Header;
        var sfo = pkg.Pkg.ParamSfo?.ParamSfo;
        var warnings = new List<string>();

        string category = Str(sfo, "CATEGORY");
        string contentId = h.content_id ?? "";
        string titleId = Str(sfo, "TITLE_ID");
        if (titleId.Length == 0 && contentId.Length >= 16) titleId = contentId.Substring(7, 9);

        var key = pkg.ResolveKey(passcode, ekpfs);
        bool truncated = pkg.IsTruncated;
        if (truncated)
        {
            long need = Math.Max((long)h.package_size, (long)(h.pfs_image_offset + h.pfs_image_size));
            warnings.Add($"The file is {Format.Size(need - fi.Length)} smaller than its header says ({Format.Size(need)}). It is an incomplete download or one part of a split set.");
        }
        if (sfo == null) warnings.Add("The package has no readable param.sfo.");
        string sfoContentId = Str(sfo, "CONTENT_ID");
        if (sfoContentId.Length > 0 && sfoContentId != contentId)
            warnings.Add($"Header content ID ({contentId}) differs from param.sfo CONTENT_ID ({sfoContentId}).");

        bool isFake = key.State is KeyState.FakeKey || IsFakeSigned(pkg);

        string? lockReason = key.State switch
        {
            KeyState.Locked => "This is a retail-encrypted package. Its file system can only be opened with the package's own passcode or EKPFS key; metadata and unencrypted entries are still available.",
            KeyState.NoImage => "This package carries no file system (it is a licence/unlock package).",
            _ => truncated ? "The file is incomplete, so its contents cannot be read." : null,
        };

        var entries = new List<PackageEntryInfo>();
        int index = 0;
        foreach (var m in pkg.Pkg.Metas.Metas)
        {
            entries.Add(new PackageEntryInfo
            {
                Index = index++,
                Id = (uint)m.id,
                IdName = Enum.IsDefined(typeof(EntryId), m.id) ? m.id.ToString() : $"0x{(uint)m.id:X4}",
                Name = pkg.EntryName(m),
                Offset = m.DataOffset,
                Size = m.DataSize,
                Encrypted = m.Encrypted,
                KeyIndex = m.KeyIndex,
                Flags1 = m.Flags1,
                Flags2 = m.Flags2,
            });
        }

        byte[]? icon = null;
        try
        {
            var iconMeta = pkg.FindEntry(EntryId.ICON0_PNG);
            if (iconMeta != null && iconMeta.DataSize is > 0 and < (16 << 20) && pkg.TryReadEntry(iconMeta, key.Passcode, out var bytes))
                icon = bytes;
        }
        catch { /* icon is optional */ }

        string pubtool = Str(sfo, "PUBTOOLINFO");
        var info = new PackageInfo
        {
            Path = fi.FullName,
            FileSize = fi.Length,
            LastWriteUtc = fi.LastWriteTimeUtc,
            Format = PackageFormat.Ps4,
            ContentId = contentId,
            TitleId = titleId,
            Title = Str(sfo, "TITLE"),
            Category = category,
            CategoryName = SfoData.SfoTypes.FirstOrDefault(t => t.Category == category)?.Description ?? "",
            Kind = KindOf(h, category),
            AppVersion = Str(sfo, "APP_VER"),
            Version = Str(sfo, "VERSION"),
            SystemVersion = Format.SystemVersion((uint)Int(sfo, "SYSTEM_VER")),
            SdkVersion = SdkFromPubTool(pubtool),
            Region = Format.RegionFromContentId(contentId),
            CreationDate = DateFromPubTool(pubtool),
            ContentType = $"{h.content_type} (0x{(int)h.content_type:X})",
            DrmType = $"{h.drm_type} (0x{(int)h.drm_type:X})",
            ContentFlags = $"{DescribeContentFlags((uint)h.content_flags)} (0x{(uint)h.content_flags:X8})",
            PkgFlags = $"{h.flags} (0x{(uint)h.flags:X8})",
            DeclaredSize = (long)h.package_size,
            BodyOffset = (long)h.body_offset,
            BodySize = (long)h.body_size,
            ImageOffset = (long)h.pfs_image_offset,
            ImageSize = (long)h.pfs_image_size,
            HeaderDigest = Format.Hex(pkg.Pkg.HeaderDigest),
            ImageDigest = Format.Hex(h.pfs_image_digest),
            IsTruncated = truncated,
            IsFake = isFake,
            Signing = isFake ? "Fake (fPKG)" : "Retail",
            KeyState = key.State,
            Passcode = key.Passcode,
            KeySource = key.Source,
            LockReason = lockReason,
            Entries = entries,
            Sfo = sfo == null ? Array.Empty<SfoField>() : DescribeSfo(sfo),
            Icon = icon,
        };
        info.Warnings.AddRange(warnings);
        return info;
    }

    /// <summary>True when the header signature was made with the public fake-signing key.</summary>
    private static bool IsFakeSigned(Ps4Package pkg)
    {
        try
        {
            using var s = pkg.OpenStream();
            var validator = new PkgValidator(pkg.Pkg);
            var sig = validator.Validations(s).FirstOrDefault(v => v.Type == PkgValidator.ValidationType.Signature && v.Location == 0x1000);
            return sig != null && sig.Validate() == PkgValidator.ValidationResult.Ok;
        }
        catch { return false; }
    }

    private static PackageKind KindOf(Header h, string category)
    {
        if (h.iro_tag != IROTag.None) return PackageKind.Theme;
        if (category.StartsWith("gp", StringComparison.Ordinal)) return PackageKind.Patch;
        switch (h.content_type)
        {
            case ContentType.AC: return PackageKind.Dlc;
            case ContentType.AL: return PackageKind.DlcKey;
            case ContentType.DP: return PackageKind.Patch;
            case ContentType.GD:
                if (((uint)h.content_flags & 0x40000000) != 0 || ((uint)h.content_flags & (uint)ContentFlags.FIRST_PATCH) != 0)
                    return PackageKind.Patch;
                return category is "gd" or "" or "gdO" ? PackageKind.Game
                    : category.StartsWith("gd", StringComparison.Ordinal) ? PackageKind.App : PackageKind.Game;
            default:
                return category == "ac" ? PackageKind.Dlc : PackageKind.Unknown;
        }
    }

    private static string DescribeContentFlags(uint f)
    {
        var parts = new List<string>();
        // Composite patch kinds first, then the remaining single bits
        if ((f & 0x60000000) == 0x60000000) { parts.Add("CUMULATIVE_PATCH"); f &= ~0x60000000u; }
        else if ((f & 0x41000000) == 0x41000000) { parts.Add("DELTA_PATCH"); f &= ~0x41000000u; }
        else if ((f & 0x40000000) != 0) { parts.Add("SUBSEQUENT_PATCH"); f &= ~0x40000000u; }
        foreach (var (mask, name) in new (uint, string)[]
        {
            (0x00100000, "FIRST_PATCH"), (0x00200000, "PATCHGO"), (0x00400000, "REMASTER"), (0x00800000, "PS_CLOUD"),
            (0x02000000, "GD_AC"), (0x04000000, "NON_GAME"), (0x08000000, "HAS_DATA"),
        })
        {
            if ((f & mask) != 0) { parts.Add(name); f &= ~mask; }
        }
        if (f != 0) parts.Add($"0x{f:X}");
        return parts.Count == 0 ? "none" : string.Join(" | ", parts);
    }

    internal static string Str(ParamSfo? sfo, string name) => sfo?[name] switch
    {
        Utf8Value v => v.Value ?? "",
        Utf8SpecialValue v => v.Value ?? "",
        IntegerValue v => v.Value.ToString(),
        _ => "",
    };

    private static int Int(ParamSfo? sfo, string name) => sfo?[name] is IntegerValue v ? v.Value : 0;

    internal static string PubToolValue(string pubtool, string key)
    {
        foreach (var part in pubtool.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && part.AsSpan(0, eq).SequenceEqual(key)) return part[(eq + 1)..];
        }
        return "";
    }

    private static string DateFromPubTool(string pubtool)
    {
        string d = PubToolValue(pubtool, "c_date");
        if (d.Length != 8) return "";
        string t = PubToolValue(pubtool, "c_time");
        string date = $"{d[..4]}-{d[4..6]}-{d[6..]}";
        return t.Length == 6 ? $"{date} {t[..2]}:{t[2..4]}:{t[4..]}" : date;
    }

    private static string SdkFromPubTool(string pubtool)
    {
        string v = PubToolValue(pubtool, "sdk_ver");
        return v.Length >= 4 && v.All(char.IsAsciiHexDigit) ? $"{v[..2].TrimStart('0').PadLeft(1, '0')}.{v[2..4]}" : "";
    }

    internal static IReadOnlyList<SfoField> DescribeSfo(ParamSfo sfo)
    {
        var list = new List<SfoField>();
        foreach (var v in sfo.Values)
        {
            string value = v.ToString() ?? "";
            string? meaning = null;
            if (v is IntegerValue iv)
            {
                value = iv.Value.ToString();
                uint u = (uint)iv.Value;
                meaning = v.Name switch
                {
                    "SYSTEM_VER" => u == 0 ? null : "Firmware " + Format.SystemVersion(u),
                    "APP_TYPE" => SfoData.AppTypes.FirstOrDefault(a => a.Type == iv.Value)?.Description,
                    "ATTRIBUTE" => FlagNames(u, SfoData.AttributeNames),
                    "ATTRIBUTE2" => FlagNames(u, SfoData.Attribute2Names),
                    "DOWNLOAD_DATA_SIZE" => u == 0 ? "Disabled" : $"{u} MiB",
                    "PUBTOOLVER" or "PUBTOOLMINVER" => $"0x{u:X8}",
                    _ => u > 9 ? $"0x{u:X}" : null,
                };
            }
            else if (v is Utf8Value uv)
            {
                value = uv.Value ?? "";
                if (v.Name == "CATEGORY")
                    meaning = SfoData.SfoTypes.FirstOrDefault(t => t.Category == value)?.Description;
            }
            else if (v is Utf8SpecialValue sv)
            {
                value = sv.Value ?? "";
            }
            list.Add(new SfoField
            {
                Name = v.Name,
                Type = v.Type switch { SfoEntryType.Integer => "int", SfoEntryType.Utf8 => "utf8", _ => "special" },
                Value = value,
                Length = v.Length,
                MaxLength = v.MaxLength,
                Meaning = string.IsNullOrEmpty(meaning) ? null : meaning,
            });
        }
        return list;
    }

    private static string? FlagNames(uint value, string[] names)
    {
        if (value == 0) return null;
        var set = new List<string>();
        for (int bit = 0; bit < 32; bit++)
        {
            if ((value & (1u << bit)) == 0) continue;
            set.Add(bit < names.Length ? names[bit] : $"bit {bit}");
        }
        return string.Join("; ", set);
    }

    // ------------------------------------------------------------------ PS5

    private static PackageInfo InspectPs5(FileInfo fi, string magic, string? passcode)
    {
        var warnings = new List<string>();
        using var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var head = new byte[0x100];
        fs.ReadAtLeast(head, head.Length, false);

        long cntOffset;
        long imageOffset = 0, imageSize = 0;
        string signing;
        bool isPatchLayer = false;
        bool retail = false;
        long declared = 0;

        if (magic == "CNT")
        {
            cntOffset = 0;
            signing = "Metadata part";
        }
        else
        {
            if (magic == "LIH")
            {
                isPatchLayer = true;
                long fih = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0x10));
                declared = (long)BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(0x18));
                cntOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(0x30));
                var fihHead = new byte[0x60];
                if (fih > 0 && fih + fihHead.Length <= fs.Length)
                {
                    fs.Position = fih;
                    fs.ReadExactly(fihHead);
                    if (fihHead[0] == 0x7F && fihHead[1] == (byte)'F')
                    {
                        retail = fihHead[5] == 0x80;
                        imageOffset = fih + (long)BinaryPrimitives.ReadUInt64LittleEndian(fihHead.AsSpan(0x10));
                        imageSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(fihHead.AsSpan(0x18));
                    }
                }
            }
            else
            {
                retail = head[5] == 0x80;
                if (head[5] is not (0x00 or 0x80)) warnings.Add($"Unexpected signing byte 0x{head[5]:X2} in the image header.");
                imageOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(0x10));
                imageSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(0x18));
                cntOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(0x58));
            }
            signing = retail ? "Retail" : "Debug (fPKG)";
        }

        CntReader? cnt = CntReader.TryRead(fs, cntOffset);
        FileStream? scStream = null;
        string? metadataSource = null;
        bool split = false;
        try
        {
            if (cnt == null && magic != "CNT")
            {
                // Split retail download: metadata lives in the sibling "<name>_sc.pkg"
                split = cntOffset >= fs.Length;
                string? sc = FindScPart(fi.FullName);
                if (sc != null)
                {
                    scStream = new FileStream(sc, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    cnt = FindCnt(scStream);
                    if (cnt != null) metadataSource = sc;
                }
            }

            if (split)
                warnings.Add("This is one part of a split package; the metadata container is in the matching _sc.pkg part" + (metadataSource == null ? ", which was not found next to it." : "."));
            else if (cnt == null)
                warnings.Add("The embedded metadata container could not be read.");

            JsonElement? json = null;
            byte[]? icon = null;
            var entries = new List<PackageEntryInfo>();
            if (cnt != null)
            {
                int i = 0;
                foreach (var e in cnt.Entries)
                    entries.Add(new PackageEntryInfo
                    {
                        Index = i++, Id = e.Id, IdName = $"0x{e.Id:X4}", Name = CntReader.NameOf(e.Id),
                        Offset = cnt.BaseOffset + e.DataOffset, Size = e.DataSize, Encrypted = e.Encrypted,
                        KeyIndex = e.KeyIndex, Flags1 = e.Flags1, Flags2 = e.Flags2,
                    });
                icon = cnt.ReadPlain(0x1200);
                var raw = cnt.ReadPlain(0x2000, 4 << 20);
                if (raw != null)
                {
                    try
                    {
                        // Disc-style param.json is wrapped: text starts at 0x800 after an SCECDF header
                        int start = raw.Length > 0x800 && raw[0] == (byte)'S' && raw[1] == (byte)'C' && raw[2] == (byte)'E' ? 0x800 : 0;
                        int end = raw.Length;
                        while (end > start && raw[end - 1] == 0) end--;
                        using var doc = JsonDocument.Parse(raw.AsMemory(start, end - start));
                        json = doc.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        warnings.Add("param.json is present but could not be parsed.");
                    }
                }
                else if (cnt.Find(0x2000) is { Encrypted: true })
                {
                    warnings.Add("param.json is encrypted in this package, so the title details are not available.");
                }
            }

            string contentId = JsonStr(json, "contentId");
            if (contentId.Length == 0) contentId = cnt?.ContentId ?? "";
            string titleId = JsonStr(json, "titleId");
            if (titleId.Length == 0 && contentId.Length >= 16) titleId = contentId.Substring(7, 9);
            uint contentType = cnt?.ContentType ?? 0;
            uint contentFlags = cnt?.ContentFlags ?? 0;
            // 0x20 application, 0x21 additional content, 0x23 patch; bit 0x40000000 marks any patch
            bool isDelta = (contentFlags & 0x41000000) == 0x41000000 && magic == "CNT";
            PackageKind kind = isPatchLayer || contentType == 0x23 || (contentFlags & 0x40000000) != 0 ? PackageKind.Patch
                : contentType == 0x21 ? PackageKind.Dlc
                : contentType == 0x20 ? PackageKind.Game
                : PackageKind.Unknown;
            if (kind == PackageKind.Game && JsonStr(json, "originContentVersion").Length > 0) kind = PackageKind.Patch;
            if (isDelta) signing = "Delta update";

            long need = Math.Max(declared, magic == "CNT" ? 0 : imageOffset + imageSize);
            bool truncated = !split && need > fi.Length;
            if (truncated)
                warnings.Add($"The file is {Format.Size(need - fi.Length)} smaller than its header says. It is an incomplete download or one part of a split set.");

            // Fake (debug) packages are opened with the key derived from the content ID and passcode
            KeyState keyState = retail || magic == "CNT" ? KeyState.Locked : KeyState.Unsupported;
            string? openedWith = null, debugOpenError = null;
            bool debugPatch = false;
            if (!retail && magic == "FIH" && !split && !truncated)
            {
                if (Ps5FakePackage.IsCandidate(fi.FullName))
                {
                    using var fake = Ps5FakePackage.TryOpen(fi.FullName, passcode, out debugOpenError);
                    if (fake != null)
                    {
                        keyState = KeyState.Passcode;
                        openedWith = fake.Passcode;
                    }
                }
                else if (Ps5FakePackage.IsDebugPatch(fi.FullName))
                {
                    debugPatch = true;
                }
            }

            string drmName = JsonStr(json, "applicationDrmType");
            string creation = "";
            if (json is { ValueKind: JsonValueKind.Object } jroot && jroot.TryGetProperty("pubtools", out var pt) && pt.ValueKind == JsonValueKind.Object)
                creation = JsonStr(pt, "creationDate");
            string category = "";
            if (json is { ValueKind: JsonValueKind.Object } jroot2 && jroot2.TryGetProperty("applicationCategoryType", out var act))
                category = act.ToString();

            var info = new PackageInfo
            {
                Path = fi.FullName,
                FileSize = fi.Length,
                LastWriteUtc = fi.LastWriteTimeUtc,
                Format = PackageFormat.Ps5,
                ContentId = contentId,
                TitleId = titleId,
                Title = Ps5Title(json),
                Category = category,
                CategoryName = isDelta ? "PS5 delta update" : isPatchLayer ? "PS5 update (layer image)" : kind == PackageKind.Patch ? "PS5 update"
                    : kind == PackageKind.Dlc ? "PS5 additional content" : "PS5 application",
                Kind = kind,
                AppVersion = JsonStr(json, "contentVersion"),
                Version = JsonStr(json, "masterVersion"),
                SystemVersion = Ps5Firmware(JsonStr(json, "requiredSystemSoftwareVersion")),
                SdkVersion = Ps5Firmware(JsonStr(json, "sdkVersion")),
                Region = Format.RegionFromContentId(contentId),
                CreationDate = creation,
                ContentType = cnt == null ? "" : $"0x{contentType:X}",
                DrmType = cnt == null ? drmName : $"0x{cnt.DrmType:X}" + (drmName.Length > 0 ? $" ({drmName})" : ""),
                ContentFlags = cnt == null ? "" : $"0x{cnt.ContentFlags:X8}",
                PkgFlags = magic == "CNT" ? "CNT" : $"{magic}, signing byte 0x{(retail ? 0x80 : 0):X2}",
                DeclaredSize = need,
                ImageOffset = imageOffset,
                ImageSize = imageSize,
                IsTruncated = truncated || split,
                IsFake = !retail && magic != "CNT",
                Signing = signing,
                KeyState = keyState,
                Passcode = openedWith,
                LockReason = keyState == KeyState.Passcode ? null
                    : debugPatch
                    ? "This is a PS5 update built as a fake package. Its files are stored as changes against the base game, so they can only be read together with the base package; PkgForge does not do that yet."
                    : debugOpenError != null
                    ? "This PS5 fake package could not be opened with the default or saved passcodes: " + debugOpenError
                    : isDelta
                    ? "This is a delta update: it holds only the changes from the previous version and is applied by the console to an installed game. It has no file system of its own to extract."
                    : magic == "CNT"
                    ? "This is the metadata part of a split PS5 package; it holds no game files."
                    : retail
                        ? "PS5 retail packages are encrypted with a key that only the console can obtain, so no PC tool can extract them. Metadata and artwork are shown."
                        : "This is a PS5 debug (fake) package. PkgForge shows its metadata and artwork; extracting and building PS5 file-system images is not supported in this version.",
                Entries = entries,
                Sfo = json is { } root ? DescribeJson(root) : Array.Empty<SfoField>(),
                Icon = icon,
                MetadataSource = metadataSource,
            };
            info.Warnings.AddRange(warnings);
            return info;
        }
        finally
        {
            scStream?.Dispose();
        }
    }

    /// <summary>For "name_3.pkg" returns "name_sc.pkg" when it exists.</summary>
    private static string? FindScPart(string path)
    {
        string dir = Path.GetDirectoryName(path) ?? "";
        string stem = Path.GetFileNameWithoutExtension(path);
        int us = stem.LastIndexOf('_');
        var candidates = new List<string> { stem + "_sc" };
        if (us > 0 && stem[(us + 1)..].All(char.IsAsciiDigit)) candidates.Insert(0, stem[..us] + "_sc");
        foreach (var c in candidates)
        {
            string p = Path.Combine(dir, c + ".pkg");
            if (File.Exists(p) && !string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) return p;
        }
        return null;
    }

    /// <summary>Finds the CNT inside a metadata part: at offset 0, or at the first 64 KiB boundary that carries the signature.</summary>
    private static CntReader? FindCnt(Stream s)
    {
        var c = CntReader.TryRead(s, 0);
        if (c != null) return c;
        var sig = new byte[4];
        long limit = Math.Min(s.Length, 1L << 30);
        for (long pos = 0x10000; pos + 0x1000 <= limit; pos += 0x10000)
        {
            s.Position = pos;
            if (s.ReadAtLeast(sig, 4, false) < 4) break;
            if (sig[0] == 0x7F && sig[1] == (byte)'C' && sig[2] == (byte)'N' && sig[3] == (byte)'T')
            {
                c = CntReader.TryRead(s, pos);
                if (c != null) return c;
            }
        }
        return null;
    }

    private static string JsonStr(JsonElement? e, string name)
    {
        if (e is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty(name, out var v)) return "";
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : v.ToString();
    }

    private static string Ps5Title(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty("localizedParameters", out var lp) || lp.ValueKind != JsonValueKind.Object)
            return "";
        string def = JsonStr(lp, "defaultLanguage");
        foreach (string lang in new[] { def, "en-US", "en-GB" })
        {
            if (lang.Length > 0 && lp.TryGetProperty(lang, out var l) && l.ValueKind == JsonValueKind.Object)
            {
                string t = JsonStr(l, "titleName");
                if (t.Length > 0) return t;
            }
        }
        foreach (var p in lp.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.Object) continue;
            string t = JsonStr(p.Value, "titleName");
            if (t.Length > 0) return t;
        }
        return "";
    }

    /// <summary>"0x0700000000000000" → "7.00".</summary>
    private static string Ps5Firmware(string hex)
    {
        if (!hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || hex.Length < 6) return "";
        string h = hex[2..];
        if (!h.All(char.IsAsciiHexDigit)) return "";
        string major = h[..2].TrimStart('0');
        return $"{(major.Length == 0 ? "0" : major)}.{h[2..4]}";
    }

    private static IReadOnlyList<SfoField> DescribeJson(JsonElement root)
    {
        var list = new List<SfoField>();
        void Walk(string prefix, JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject())
                        Walk(prefix.Length == 0 ? p.Name : prefix + "." + p.Name, p.Value);
                    break;
                case JsonValueKind.Array:
                    list.Add(new SfoField { Name = prefix, Type = "json", Value = e.GetRawText() });
                    break;
                default:
                    string value = e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.ToString();
                    string fw = prefix is "requiredSystemSoftwareVersion" or "sdkVersion" ? Ps5Firmware(value) : "";
                    list.Add(new SfoField
                    {
                        Name = prefix,
                        Type = e.ValueKind == JsonValueKind.Number ? "int" : "utf8",
                        Value = value,
                        Meaning = fw.Length > 0 ? "Firmware " + fw : null,
                    });
                    break;
            }
        }
        Walk("", root);
        return list;
    }
}
