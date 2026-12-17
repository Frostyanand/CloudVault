using System.Security.Cryptography;
using System.Text;

namespace CloudVault.Core.Domain.Naming;

/// <summary>Drive name &lt;-&gt; Windows name mapping (spec section 11). Pure logic, no I/O.</summary>
public static class NameMapper
{
    public const char Escape = '\u201B';          // ‛
    public const char ReservedMarker = '\uFF3F';  // ＿
    public const int MaxWindowsName = 255;

    private static readonly Dictionary<char, char> Fwd = BuildForward();
    private static readonly Dictionary<char, char> Rev = Fwd.ToDictionary(kv => kv.Value, kv => kv.Key);
    private static readonly HashSet<char> Substitutes = new(Rev.Keys) { ReservedMarker };

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9",
        "LPT0","LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9",
    };

    private static Dictionary<char, char> BuildForward()
    {
        var d = new Dictionary<char, char>
        {
            ['<'] = '\uFF1C', ['>'] = '\uFF1E', [':'] = '\uFF1A', ['"'] = '\uFF02', ['/'] = '\uFF0F',
            ['\\'] = '\uFF3C', ['|'] = '\uFF5C', ['?'] = '\uFF1F', ['*'] = '\uFF0A',
        };
        for (var c = 0; c <= 0x1F; c++) d[(char)c] = (char)(0x2400 + c);
        return d;
    }

    private const char SpaceSub = '\u2420';  // ␠
    private const char PeriodSub = '\uFF0E'; // ．

    /// <summary>Character-level encoding only (11.1 table). Exactly inverted by <see cref="Decode"/>.</summary>
    public static string Encode(string driveName)
    {
        var trailingStart = driveName.Length;
        while (trailingStart > 0 && (driveName[trailingStart - 1] == ' ' || driveName[trailingStart - 1] == '.'))
            trailingStart--;

        var sb = new StringBuilder(driveName.Length + 4);
        for (var i = 0; i < driveName.Length; i++)
        {
            var c = driveName[i];
            if (i >= trailingStart && c == ' ') { sb.Append(SpaceSub); continue; }
            if (i >= trailingStart && c == '.') { sb.Append(PeriodSub); continue; }
            if (Fwd.TryGetValue(c, out var sub)) { sb.Append(sub); continue; }
            if (c == Escape || Substitutes.Contains(c) || c == SpaceSub || c == PeriodSub)
            {
                sb.Append(Escape).Append(c);
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Windows -> Drive. Also drops the reserved-name marker.</summary>
    public static string Decode(string winName)
    {
        var sb = new StringBuilder(winName.Length);
        for (var i = 0; i < winName.Length; i++)
        {
            var c = winName[i];
            if (c == Escape && i + 1 < winName.Length &&
                (winName[i + 1] == Escape || Substitutes.Contains(winName[i + 1]) ||
                 winName[i + 1] == SpaceSub || winName[i + 1] == PeriodSub))
            {
                sb.Append(winName[++i]);
                continue;
            }
            if (c == ReservedMarker) continue;
            if (c == SpaceSub) { sb.Append(' '); continue; }
            if (c == PeriodSub) { sb.Append('.'); continue; }
            sb.Append(Rev.TryGetValue(c, out var orig) ? orig : c);
        }
        return sb.ToString();
    }

    /// <summary>Full mapping of one Drive name: encoding, reserved device names, length limit (no duplicate handling).</summary>
    public static string ToWindowsName(string driveName, string driveId)
    {
        var name = Encode(driveName);
        name = FixReserved(name);
        if (name.Length > MaxWindowsName) name = Shorten(name, driveId);
        return name;
    }

    private static string FixReserved(string name)
    {
        var dot = name.IndexOf('.');
        var baseName = dot < 0 ? name : name[..dot];
        if (Reserved.Contains(baseName.ToUpperInvariant()))
            return baseName + ReservedMarker + (dot < 0 ? "" : name[dot..]);
        return name;
    }

    private static string Shorten(string name, string driveId)
    {
        var dot = name.LastIndexOf('.');
        var ext = dot > 0 && name.Length - dot <= 15 ? name[dot..] : "";
        var baseName = ext.Length > 0 ? name[..dot] : name;
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(driveId)))[..6].ToLowerInvariant();
        var keep = Math.Min(240, MaxWindowsName - 7 - ext.Length);
        if (keep < baseName.Length)
        {
            if (char.IsHighSurrogate(baseName[keep - 1])) keep--;
            baseName = baseName[..keep];
        }
        return baseName + "~" + hash + ext;
    }

    public static string Key(string winName) => winName.ToUpperInvariant();

    // ---- Google-native files (11.3) ----

    public const string GoogleAppsPrefix = "application/vnd.google-apps.";
    public const string FolderMime = GoogleAppsPrefix + "folder";
    public const string ShortcutMime = GoogleAppsPrefix + "shortcut";

    public static bool IsGoogleNative(string? mime) =>
        mime is not null && mime.StartsWith(GoogleAppsPrefix, StringComparison.Ordinal) &&
        mime != FolderMime && mime != ShortcutMime;

    /// <summary>Extension appended to the Drive name for native docs and shortcuts, or null for normal files.</summary>
    public static string? NativeSuffix(string? mime) => mime switch
    {
        GoogleAppsPrefix + "document" => ".gdoc.url",
        GoogleAppsPrefix + "spreadsheet" => ".gsheet.url",
        GoogleAppsPrefix + "presentation" => ".gslides.url",
        GoogleAppsPrefix + "drawing" => ".gdraw.url",
        GoogleAppsPrefix + "form" => ".gform.url",
        ShortcutMime => ".url",
        not null when IsGoogleNative(mime) => ".gapp.url",
        _ => null,
    };

    // ---- Duplicates (11.2) ----

    public sealed record Sibling(string DriveId, string DriveName, string? MimeType, bool IsFolder, long CreatedTime, string? CurrentWinName);

    /// <summary>
    /// Assigns a unique, stable Windows name to every sibling of one folder.
    /// Siblings that already have a <c>CurrentWinName</c> keep it when still unique (stability);
    /// the rest are placed oldest-first (created time, then drive id), taking the next unused suffix.
    /// </summary>
    public static Dictionary<string, string> AssignNames(IEnumerable<Sibling> siblings)
    {
        var list = siblings.ToList();
        var result = new Dictionary<string, string>(list.Count);
        var taken = new HashSet<string>(StringComparer.Ordinal);

        foreach (var s in list.Where(s => s.CurrentWinName is not null).OrderBy(s => s.CreatedTime).ThenBy(s => s.DriveId, StringComparer.Ordinal))
        {
            var key = Key(s.CurrentWinName!);
            if (taken.Add(key)) result[s.DriveId] = s.CurrentWinName!;
        }

        foreach (var s in list.Where(s => !result.ContainsKey(s.DriveId)).OrderBy(s => s.CreatedTime).ThenBy(s => s.DriveId, StringComparer.Ordinal))
        {
            var plain = ToWindowsName(s.DriveName + (NativeSuffix(s.MimeType) ?? ""), s.DriveId);
            var candidate = plain;
            for (var n = 2; !taken.Add(Key(candidate)); n++)
                candidate = InsertSuffix(plain, n, s.IsFolder);
            result[s.DriveId] = candidate;
        }
        return result;
    }

    private static readonly string[] DoubleExts = [".gdoc.url", ".gsheet.url", ".gslides.url", ".gdraw.url", ".gform.url", ".gapp.url"];

    public static string InsertSuffix(string winName, int n, bool isFolder)
    {
        var tag = $" ({n})";
        var pos = winName.Length;
        if (!isFolder)
        {
            var dbl = DoubleExts.FirstOrDefault(e => winName.EndsWith(e, StringComparison.OrdinalIgnoreCase));
            if (dbl is not null) pos = winName.Length - dbl.Length;
            else
            {
                var dot = winName.LastIndexOf('.');
                if (dot > 0 && winName.Length - dot <= 15) pos = dot;
            }
        }
        var result = winName.Insert(pos, tag);
        if (result.Length > MaxWindowsName) result = winName[..(pos - (result.Length - MaxWindowsName))] + tag + winName[pos..];
        return result;
    }
}
