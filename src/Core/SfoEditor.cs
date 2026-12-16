using System.Globalization;
using System.Text;
using LibOrbisPkg.SFO;
using PkgForge.Core.Model;

namespace PkgForge.Core;

/// <summary>Loads, edits and saves param.sfo files with validation.</summary>
public static class SfoEditor
{
    private static readonly Dictionary<string, int> KnownMax = new(StringComparer.Ordinal)
    {
        ["TITLE"] = 128, ["TITLE_ID"] = 12, ["CONTENT_ID"] = 48, ["APP_VER"] = 8, ["VERSION"] = 8,
        ["CATEGORY"] = 4, ["FORMAT"] = 4, ["PUBTOOLINFO"] = 512, ["INSTALL_DIR_SAVEDATA"] = 12,
        ["PROVIDER"] = 128, ["CONTENT_VER"] = 8,
    };

    private static readonly HashSet<string> KnownInts = new(StringComparer.Ordinal)
    {
        "APP_TYPE", "ATTRIBUTE", "ATTRIBUTE2", "ATTRIBUTE_INTERNAL", "DOWNLOAD_DATA_SIZE", "PARENTAL_LEVEL",
        "SYSTEM_VER", "PUBTOOLVER", "PUBTOOLMINVER", "REMOTE_PLAY_KEY_ASSIGN", "DISP_LOCATION_1", "DISP_LOCATION_2",
        "DEV_FLAG", "IRO_TAG", "PT_PARAM", "USER_DEFINED_PARAM_1", "USER_DEFINED_PARAM_2", "USER_DEFINED_PARAM_3",
        "USER_DEFINED_PARAM_4", "SAVE_DATA_TRANSFER_TITLE_ID_LIST_1", "VR_REQUIRED", "PS_MOVE_REQUIRED",
    };

    public static ParamSfo Load(string path)
    {
        using var s = File.OpenRead(path);
        return ParamSfo.FromStream(s);
    }

    public static void Save(ParamSfo sfo, string path) => File.WriteAllBytes(path, sfo.Serialize());

    public static IReadOnlyList<SfoField> Describe(ParamSfo sfo) => PackageInspector.DescribeSfo(sfo);

    /// <summary>
    /// Sets a value, keeping the existing type and size limit when the key exists. New keys are typed
    /// by name: well-known numeric keys and values written as "0x…" become integers, everything else text.
    /// Throws <see cref="ArgumentException"/> when the value does not fit or is not a number.
    /// </summary>
    public static void Set(ParamSfo sfo, string name, string value)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(c => c > 0x7E || c <= 0x20))
            throw new ArgumentException("SFO key names must be plain ASCII without spaces.");
        var existing = sfo[name];
        bool asInt = existing is IntegerValue
            || (existing == null && (KnownInts.Contains(name) || value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)));
        if (asInt)
        {
            sfo[name] = new IntegerValue(name, ParseInt(name, value));
            return;
        }
        int max = existing?.MaxLength ?? DefaultMax(name, value);
        int bytes = Encoding.UTF8.GetByteCount(value);
        if (existing is Utf8SpecialValue)
        {
            if (bytes > max) throw new ArgumentException($"{name}: the value needs {bytes} bytes but the field holds {max}.");
            sfo[name] = new Utf8SpecialValue(name, value, max);
            return;
        }
        if (bytes + 1 > max)
            throw new ArgumentException($"{name}: the value needs {bytes + 1} bytes but the field holds {max}.");
        sfo[name] = new Utf8Value(name, value, max);
    }

    public static bool Remove(ParamSfo sfo, string name)
    {
        if (sfo[name] == null) return false;
        sfo[name] = null;
        return true;
    }

    private static int DefaultMax(string name, string value)
    {
        if (KnownMax.TryGetValue(name, out int known)) return known;
        if (name.StartsWith("TITLE_", StringComparison.Ordinal)) return 128;
        if (name.StartsWith("SERVICE_ID_ADDCONT_ADD_", StringComparison.Ordinal)) return 20;
        int need = Encoding.UTF8.GetByteCount(value) + 1;
        return Math.Max(4, (need + 3) & ~3);
    }

    private static int ParseInt(string name, string value)
    {
        value = value.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (uint.TryParse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hex))
                return unchecked((int)hex);
        }
        else if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long dec) && dec is >= int.MinValue and <= uint.MaxValue)
        {
            return unchecked((int)dec);
        }
        throw new ArgumentException($"{name}: \"{value}\" is not a number (use decimal or 0x hexadecimal).");
    }

    /// <summary>Checks that a content ID has the standard shape, e.g. UP0000-CUSA00000_00-ABCDEFGHIJKLMNOP.</summary>
    public static bool IsValidContentId(string contentId) =>
        contentId.Length == 36
        && System.Text.RegularExpressions.Regex.IsMatch(contentId, "^[A-Z]{2}[0-9]{4}-[A-Z]{4}[0-9]{5}_00-[A-Z0-9]{16}$");
}
