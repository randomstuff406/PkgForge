using System.Buffers.Binary;
using System.Text;

namespace PkgForge.Core.Ps5;

/// <summary>One record of a CNT entry table.</summary>
public sealed record CntEntry(uint Id, uint NameOffset, uint Flags1, uint Flags2, uint DataOffset, uint DataSize)
{
    public bool Encrypted => (Flags1 & 0x80000000) != 0;
    public uint KeyIndex => (Flags2 >> 12) & 0xF;
}

/// <summary>
/// Minimal, tolerant reader for a "\x7FCNT" metadata container at any offset inside a file.
/// Used for PS5 packages, where the CNT is embedded after the file system image; layout per the
/// public format notes of LibProsperoPKG and ProsperoPkgTool. All CNT fields are big-endian and
/// entry offsets are relative to the start of the CNT.
/// </summary>
public sealed class CntReader
{
    public long BaseOffset { get; }
    public string ContentId { get; }
    public uint DrmType { get; }
    public uint ContentType { get; }
    public uint ContentFlags { get; }
    public IReadOnlyList<CntEntry> Entries { get; }
    private readonly Stream _s;

    private CntReader(Stream s, long baseOffset, string contentId, uint drm, uint type, uint flags, List<CntEntry> entries)
    {
        _s = s; BaseOffset = baseOffset; ContentId = contentId; DrmType = drm; ContentType = type; ContentFlags = flags; Entries = entries;
    }

    public static CntReader? TryRead(Stream s, long baseOffset)
    {
        if (baseOffset < 0 || baseOffset + 0x1000 > s.Length) return null;
        var hdr = new byte[0x80];
        s.Position = baseOffset;
        if (s.ReadAtLeast(hdr, hdr.Length, false) < hdr.Length) return null;
        if (hdr[0] != 0x7F || hdr[1] != (byte)'C' || hdr[2] != (byte)'N' || hdr[3] != (byte)'T') return null;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0x10));
        uint table = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0x18));
        if (count == 0 || count > 4096) return null;
        if (baseOffset + table + count * 0x20L > s.Length) return null;
        string contentId = Encoding.ASCII.GetString(hdr, 0x40, 0x24).TrimEnd('\0', ' ');
        var entries = new List<CntEntry>((int)count);
        var buf = new byte[count * 0x20];
        s.Position = baseOffset + table;
        s.ReadExactly(buf);
        for (int i = 0; i < count; i++)
        {
            var e = buf.AsSpan(i * 0x20, 0x20);
            entries.Add(new CntEntry(
                BinaryPrimitives.ReadUInt32BigEndian(e),
                BinaryPrimitives.ReadUInt32BigEndian(e[4..]),
                BinaryPrimitives.ReadUInt32BigEndian(e[8..]),
                BinaryPrimitives.ReadUInt32BigEndian(e[12..]),
                BinaryPrimitives.ReadUInt32BigEndian(e[16..]),
                BinaryPrimitives.ReadUInt32BigEndian(e[20..])));
        }
        return new CntReader(s, baseOffset, contentId,
            BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0x70)),
            BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0x74)),
            BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0x78)), entries);
    }

    public CntEntry? Find(uint id) => Entries.FirstOrDefault(e => e.Id == id);

    /// <summary>Reads an unencrypted entry; returns null if it is encrypted, missing or out of range.</summary>
    public byte[]? ReadPlain(uint id, int maxSize = 64 << 20)
    {
        var e = Find(id);
        if (e == null || e.Encrypted || e.DataSize == 0 || e.DataSize > maxSize) return null;
        long pos = BaseOffset + e.DataOffset;
        if (pos + e.DataSize > _s.Length) return null;
        var data = new byte[e.DataSize];
        _s.Position = pos;
        _s.ReadExactly(data);
        return data;
    }

    /// <summary>File names of the entry IDs PkgForge knows for PS5 containers.</summary>
    public static string NameOf(uint id) => id switch
    {
        0x0001 => ".digests",
        0x0010 => ".entry_keys",
        0x0020 => ".image_key",
        0x0080 => ".general_digests",
        0x0100 => ".metas",
        0x0200 => ".entry_names",
        0x0400 => "license.dat",
        0x0401 => "license.info",
        0x0402 => "nptitle.dat",
        0x0403 => "npbind.dat",
        0x0409 => "psreserved.dat",
        0x040A => "imagedigs.dat",
        0x1001 => "playgo-chunk.dat",
        0x1004 => "pronunciation.xml",
        0x1005 => "pronunciation.sig",
        0x1007 => "pubtoolinfo.dat",
        0x1200 => "icon0.png",
        0x1220 => "pic0.png",
        0x1240 => "snd0.at9",
        0x1260 => "changeinfo/changeinfo.xml",
        0x1280 => "icon0.dds",
        0x12A0 => "pic0.dds",
        0x12C0 => "pic1.dds",
        0x2000 => "param.json",
        0x2010 => "playgo-hash-table.dat",
        0x2011 => "playgo-ficm.dat",
        0x2060 => "pic2.dds",
        _ => $"entry_{id:X4}",
    };
}
