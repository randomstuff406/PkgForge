using System.Text;
using LibOrbisPkg.PKG;
using LibOrbisPkg.Util;

namespace PkgForge.Core.Keys;

/// <summary>A known passcode or EKPFS for one content ID, from the community key database.</summary>
public sealed record KeyEntry(string ContentId, string? Passcode, string? EkpfsHex, string? Note)
{
    /// <summary>The EKPFS as bytes, when the stored hex is well formed.</summary>
    public byte[]? Ekpfs
    {
        get
        {
            string? h = EkpfsHex?.Replace(" ", "").Replace("-", "").Replace(":", "");
            if (h == null || h.Length == 0 || h.Length % 2 != 0) return null;
            try { return Convert.FromHexString(h); } catch { return null; }
        }
    }
}

/// <summary>One leaked Sony private key bundled with the tool.</summary>
public sealed record BundledKey(string Name, string Purpose, RSAKeyset Keyset);

/// <summary>How a built package is signed.</summary>
public enum SigningMode
{
    /// <summary>Fake-signed: the image key is wrapped with the fake keyset, as most homebrew tools do.</summary>
    Fake,
    /// <summary>Retail-signed: the image key and header signature are wrapped with the retail keyset, so the
    /// package installs on an unmodified console.</summary>
    Retail,
}

/// <summary>
/// The bundled key ring: leaked Sony private keysets plus a community database of content-ID →
/// passcode / EKPFS mappings. It is what lets PkgForge open retail packages that have no key of
/// their own, and it supplies the keys for building retail-signed packages.
/// </summary>
public static class KeyRing
{
    private static List<KeyEntry> s_entries = new();

    /// <summary>The community key database. Set from Settings at startup.</summary>
    public static IReadOnlyList<KeyEntry> Entries => s_entries;

    public static void SetEntries(IEnumerable<KeyEntry>? entries) => s_entries = entries?.ToList() ?? new List<KeyEntry>();

    public static KeyEntry? Find(string contentId) =>
        s_entries.FirstOrDefault(e => e.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));

    /// <summary>The leaked Sony private keysets bundled with the tool.</summary>
    public static IReadOnlyList<BundledKey> BundledKeys { get; } = BuildBundledKeys();

    /// <summary>
    /// The retail keyset used to sign retail-signed packages. Sony never published it, so it is not
    /// bundled; PkgForge supplies one from Settings (a hex RSA-2048 key) or falls back to the fake
    /// keyset. Set from Settings at startup.
    /// </summary>
    public static RSAKeyset? RetailKeyset { get; set; }

    /// <summary>
    /// Tries to unwrap the passcode stored in a package's ENTRY_KEYS (index 0) with a private key.
    /// Returns the 32-character passcode, or null.
    /// </summary>
    public static string? TryDecryptPasscode(Pkg pkg, RSAKeyset keyset)
    {
        try
        {
            if (pkg.EntryKeys == null) return null;
            byte[] passcodeBytes = Crypto.RSA2048Decrypt(pkg.EntryKeys.Keys[0].key, keyset);
            string passcode = Encoding.ASCII.GetString(passcodeBytes);
            return passcode.Length == 32 && passcode.All(c => c >= ' ' && c != 0x7F) ? passcode : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Tries to unwrap the image key (EKPFS) stored in a package with a private key, the same way the
    /// engine unwraps a fake package's. Returns the 32-byte EKPFS, or null.
    /// </summary>
    public static byte[]? TryDecryptEkpfs(Pkg pkg, RSAKeyset keyset)
    {
        try
        {
            if (pkg.EntryKeys == null || pkg.ImageKey?.meta == null) return null;
            byte[] dk3 = Crypto.RSA2048Decrypt(pkg.EntryKeys.Keys[3].key, RSAKeyset.PkgDerivedKey3Keyset);
            byte[] ivKey = Crypto.Sha256(pkg.ImageKey.meta.GetBytes().Concat(dk3).ToArray());
            byte[] data = (byte[])pkg.ImageKey.FileData.Clone();
            Crypto.AesCbcCfb128Decrypt(data, data, data.Length, ivKey.Skip(16).Take(16).ToArray(), ivKey.Take(16).ToArray());
            byte[] ekpfs = Crypto.RSA2048Decrypt(data, keyset);
            return ekpfs.Length == 0x20 ? ekpfs : null;
        }
        catch { return null; }
    }

    private static List<BundledKey> BuildBundledKeys() => new()
    {
        new("Fake image key", "Unwraps the image key (EKPFS) of fake-signed packages.", RSAKeyset.FakeKeyset),
        new("Debug RIF key", "Verifies the debug licence (rif) signature.", RSAKeyset.DebugRifKeyset),
        new("Package derived key 3", "Unwraps ENTRY_KEYS index 3, the fake header-sign key.", RSAKeyset.PkgDerivedKey3Keyset),
    };
}