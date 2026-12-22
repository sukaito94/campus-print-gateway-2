using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace CampusPrint.Gatekeeper.Core.Diagnostics;

public enum AclTestLockMode
{
    RemoveAllow = 0,
    DenySid = 1
}

public sealed record SddlAce(
    string Type,
    string Flags,
    string RightsRaw,
    string ObjectGuid,
    string InheritObjectGuid,
    string Sid)
{
    public override string ToString() =>
        $"({Type};{Flags};{RightsRaw};{ObjectGuid};{InheritObjectGuid};{Sid})";
}

public sealed record ParsedSddl(
    string? Owner,
    string? Group,
    string? DaclFlags,
    IReadOnlyList<SddlAce> DaclAces,
    string? SaclSegment);

public sealed record PrinterAclBackup(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("printer_name")] string PrinterName,
    [property: JsonPropertyName("machine_name")] string MachineName,
    [property: JsonPropertyName("captured_at_utc")] DateTimeOffset CapturedAtUtc,
    [property: JsonPropertyName("original_sddl")] string OriginalSddl,
    [property: JsonPropertyName("sddl_sha256")] string SddlSha256);

public sealed record AclTransformResult(
    string BeforeSddl,
    string AfterSddl,
    AclTestLockMode Mode,
    IReadOnlyList<string> TargetSids,
    IReadOnlyList<string> Notes);

/// <summary>
/// Pure managed SDDL printer DACL inspector, backup verifier, and reversible test-lock builder.
/// Runs cross-platform so all logic can be unit-tested on Linux before field testing on Windows.
/// </summary>
public static class PrinterAclSddlHelper
{
    public const uint PrinterAccessAdminister = 0x00000004u;
    public const uint PrinterAccessUse = 0x00000008u;
    public const uint PrinterAllAccess = 0x000F000Cu;
    public const uint ReadControl = 0x00020000u;
    public const uint GenericAll = 0x10000000u;
    public const uint GenericExecute = 0x20000000u;
    public const uint GenericWrite = 0x40000000u;
    public const uint GenericRead = 0x80000000u;

    private static readonly Dictionary<string, uint> SddlRightTokens = new(StringComparer.Ordinal)
    {
        ["CC"] = 0x00000001u,
        ["DC"] = 0x00000002u,
        ["LC"] = 0x00000004u,
        ["SW"] = 0x00000008u, // Matches PRINTER_ACCESS_USE bit (0x8)
        ["RP"] = 0x00000010u,
        ["WP"] = 0x00000020u,
        ["DT"] = 0x00000040u,
        ["LO"] = 0x00000080u,
        ["CR"] = 0x00000100u,
        ["SD"] = 0x00010000u,
        ["RC"] = 0x00020000u,
        ["WD"] = 0x00040000u,
        ["WO"] = 0x00080000u,
        ["GA"] = 0x10000000u,
        ["GX"] = 0x20000000u,
        ["GW"] = 0x40000000u,
        ["GR"] = 0x80000000u,
        ["FA"] = 0x001F01FFu,
        ["FR"] = 0x00120089u,
        ["FW"] = 0x00120116u,
        ["FX"] = 0x001200A0u,
        ["KA"] = 0x000F003Fu,
        ["KR"] = 0x00020019u,
        ["KW"] = 0x00020006u,
        ["KX"] = 0x00020019u
    };

    private static readonly HashSet<string> ProtectedAdminSids = new(StringComparer.OrdinalIgnoreCase)
    {
        "SY",
        "S-1-5-18",
        "BA",
        "S-1-5-32-544"
    };

    /// <summary>
    /// Groups whose members include SYSTEM and Administrators. A DENY ACE on them therefore denies
    /// SY/BA as well (deny beats allow), which the protected-SID rule forbids.
    /// </summary>
    private static readonly HashSet<string> SidsContainingSystemAndAdmins = new(StringComparer.OrdinalIgnoreCase)
    {
        "WD",
        "S-1-1-0",
        "AU",
        "S-1-5-11"
    };

        public static string ComputeSddlSha256(string sddl)
    {
        var bytes = Encoding.UTF8.GetBytes(sddl);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public static PrinterAclBackup CreateBackup(string printerName, string machineName, string sddl, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(printerName))
        {
            throw new ArgumentException("Printer name must not be empty.", nameof(printerName));
        }

        _ = ParseSddl(sddl); // Validate syntax before saving backup.
        return new PrinterAclBackup(
            SchemaVersion: 1,
            PrinterName: printerName,
            MachineName: machineName,
            CapturedAtUtc: nowUtc.ToUniversalTime(),
            OriginalSddl: sddl,
            SddlSha256: ComputeSddlSha256(sddl));
    }

    public static void VerifyBackup(PrinterAclBackup backup, string expectedPrinterName)
    {
        if (backup.SchemaVersion != 1)
        {
            throw new InvalidOperationException($"Unsupported backup schema_version: {backup.SchemaVersion}");
        }

        if (!string.Equals(backup.PrinterName, expectedPrinterName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Backup printer_name '{backup.PrinterName}' does not match target printer '{expectedPrinterName}'.");
        }

        if (string.IsNullOrWhiteSpace(backup.OriginalSddl))
        {
            throw new InvalidOperationException("Backup original_sddl is empty.");
        }

        var actualHash = ComputeSddlSha256(backup.OriginalSddl);
        if (!string.Equals(actualHash, backup.SddlSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Backup SHA-256 mismatch! Expected {backup.SddlSha256}, computed {actualHash}. Refusing restore.");
        }

        _ = ParseSddl(backup.OriginalSddl);
    }

    public static void EnsureTargetSidSafe(string sid)
    {
        if (string.IsNullOrWhiteSpace(sid))
        {
            throw new ArgumentException("Target SID must not be empty.", nameof(sid));
        }

        if (ProtectedAdminSids.Contains(sid.Trim()))
        {
            throw new InvalidOperationException(
                $"Refusing to lock or deny protected administrative SID '{sid}'. " +
                "SYSTEM (SY / S-1-5-18) and Administrators (BA / S-1-5-32-544) must retain access.");
        }
    }

    public static ParsedSddl ParseSddl(string sddl)
    {
        if (string.IsNullOrWhiteSpace(sddl))
        {
            throw new FormatException("SDDL string is empty.");
        }

        var sectionIndices = FindSectionIndices(sddl);
        if (sectionIndices.Count == 0)
        {
            throw new FormatException($"Invalid SDDL format (no O:/G:/D:/S: sections): {sddl}");
        }

        string? owner = null;
        string? group = null;
        string? daclFlags = null;
        var daclAces = new List<SddlAce>();
        string? saclSegment = null;

        for (int i = 0; i < sectionIndices.Count; i++)
        {
            var (prefix, startIdx) = sectionIndices[i];
            var endIdx = i + 1 < sectionIndices.Count ? sectionIndices[i + 1].Index : sddl.Length;
            var body = sddl.Substring(startIdx + 2, endIdx - (startIdx + 2));

            switch (prefix)
            {
                case 'O':
                    owner = body;
                    break;
                case 'G':
                    group = body;
                    break;
                case 'D':
                    var firstParen = body.IndexOf('(');
                    if (firstParen < 0)
                    {
                        daclFlags = body;
                    }
                    else
                    {
                        daclFlags = body[..firstParen];
                        daclAces.AddRange(ParseAceList(body[firstParen..]));
                    }
                    break;
                case 'S':
                    saclSegment = "S:" + body;
                    break;
            }
        }

        return new ParsedSddl(owner, group, daclFlags, daclAces, saclSegment);
    }

    public static string SerializeSddl(ParsedSddl parsed)
    {
        var sb = new StringBuilder();
        if (parsed.Owner is not null)
        {
            sb.Append("O:").Append(parsed.Owner);
        }
        if (parsed.Group is not null)
        {
            sb.Append("G:").Append(parsed.Group);
        }
        if (parsed.DaclFlags is not null || parsed.DaclAces.Count > 0)
        {
            sb.Append("D:").Append(parsed.DaclFlags ?? string.Empty);
            foreach (var ace in parsed.DaclAces)
            {
                sb.Append(ace.ToString());
            }
        }
        if (parsed.SaclSegment is not null)
        {
            sb.Append(parsed.SaclSegment);
        }

        return sb.ToString();
    }

    public static bool TryParseAccessMask(string rightsRaw, out uint mask)
    {
        mask = 0u;
        if (string.IsNullOrWhiteSpace(rightsRaw))
        {
            return true;
        }

        var trimmed = rightsRaw.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out mask);
        }

        if (trimmed.Length % 2 != 0)
        {
            return false;
        }

        uint acc = 0;
        for (int i = 0; i < trimmed.Length; i += 2)
        {
            var token = trimmed.Substring(i, 2);
            if (!SddlRightTokens.TryGetValue(token, out var bit))
            {
                return false;
            }
            acc |= bit;
        }

        mask = acc;
        return true;
    }

    public static uint ParseAccessMask(string rightsRaw)
    {
        if (!TryParseAccessMask(rightsRaw, out var mask))
        {
            throw new FormatException($"Unrecognized SDDL access rights token: '{rightsRaw}'");
        }

        return mask;
    }

    public static AclTransformResult BuildTestLockSddl(
        string originalSddl,
        AclTestLockMode mode,
        IReadOnlyList<string>? targetSids = null)
    {
        var sids = (targetSids is { Count: > 0 } ? targetSids : new[] { "WD", "BU" })
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var sid in sids)
        {
            EnsureTargetSidSafe(sid);
        }

        var parsed = ParseSddl(originalSddl);
        if (parsed.DaclFlags is null && parsed.DaclAces.Count == 0)
        {
            throw new InvalidOperationException("Printer security descriptor has no DACL segment (D:).");
        }

        var notes = new List<string>();
        var targetSet = new HashSet<string>(sids, StringComparer.OrdinalIgnoreCase);

        if (mode == AclTestLockMode.RemoveAllow)
        {
            var newAces = new List<SddlAce>();
            foreach (var ace in parsed.DaclAces)
            {
                bool isAllow = string.Equals(ace.Type, "A", StringComparison.OrdinalIgnoreCase);
                bool matchesTarget = targetSet.Contains(ace.Sid) || ExpandSidAliasesMatch(ace.Sid, targetSet);

                if (!isAllow || !matchesTarget)
                {
                    newAces.Add(ace);
                    continue;
                }

                var mask = ParseAccessMask(ace.RightsRaw);
                // Expand generic bits if present on standard print allow ACEs
                if ((mask & GenericAll) != 0)
                {
                    mask = (mask & ~GenericAll) | PrinterAllAccess;
                }
                if ((mask & GenericExecute) != 0)
                {
                    mask = (mask & ~GenericExecute) | ReadControl | PrinterAccessUse;
                }
                if ((mask & GenericWrite) != 0)
                {
                    mask = (mask & ~GenericWrite) | ReadControl | PrinterAccessUse;
                }

                var updatedMask = mask & ~PrinterAccessUse;
                if (updatedMask == 0)
                {
                    notes.Add($"Removed print-only ALLOW ACE {ace} for '{ace.Sid}'.");
                    continue;
                }

                var updatedAce = ace with { RightsRaw = $"0x{updatedMask:x}" };
                if (updatedMask != mask)
                {
                    notes.Add($"Stripped PRINTER_ACCESS_USE (0x8) from {ace} -> {updatedAce}.");
                }
                newAces.Add(updatedAce);
            }

            if (notes.Count == 0)
            {
                notes.Add("No matching ALLOW ACE with print permission found for target SIDs; DACL unchanged.");
            }

            var updatedSddl = SerializeSddl(parsed with { DaclAces = newAces });
            return new AclTransformResult(originalSddl, updatedSddl, mode, sids, notes);
        }

        // Mode: DenySid -> prepend explicit canonical DENY ACEs ahead of existing ALLOW ACEs.
        foreach (var sid in sids)
        {
            if (SidsContainingSystemAndAdmins.Contains(sid))
            {
                throw new InvalidOperationException(
                    $"Refusing deny-sid on '{sid}': SYSTEM and Administrators are members of it, so the DENY " +
                    "would apply to them too. Use remove-allow for this SID, or deny a specific kiosk account/group SID.");
            }
        }

        var denyAces = new List<SddlAce>();
        foreach (var sid in sids)
        {
            if (string.Equals(sid, "BU", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(sid, "S-1-5-32-545", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(sid, "WD", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(sid, "S-1-1-0", StringComparison.OrdinalIgnoreCase))
            {
                notes.Add(
                    $"Warning: DENY ACE on '{sid}' takes precedence over ALLOW even for administrators " +
                    "who are members of Everyone/Users; keep local backup ready and verify under a standard user.");
            }

            var denyAce = new SddlAce(
                Type: "D",
                Flags: "",
                RightsRaw: $"0x{PrinterAccessUse:x8}",
                ObjectGuid: "",
                InheritObjectGuid: "",
                Sid: sid);

            bool alreadyPresent = parsed.DaclAces.Any(a =>
                string.Equals(a.Type, "D", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.Sid, sid, StringComparison.OrdinalIgnoreCase) &&
                (ParseAccessMask(a.RightsRaw) & PrinterAccessUse) != 0);

            if (!alreadyPresent)
            {
                denyAces.Add(denyAce);
                notes.Add($"Prepended explicit DENY PRINTER_ACCESS_USE ACE {denyAce}.");
            }
        }

        var combinedAces = new List<SddlAce>(denyAces.Count + parsed.DaclAces.Count);
        combinedAces.AddRange(denyAces);
        combinedAces.AddRange(parsed.DaclAces);

        var denySddl = SerializeSddl(parsed with { DaclAces = combinedAces });
        return new AclTransformResult(originalSddl, denySddl, mode, sids, notes);
    }

    private static bool ExpandSidAliasesMatch(string aceSid, HashSet<string> targetSet)
    {
        if (string.Equals(aceSid, "S-1-1-0", StringComparison.OrdinalIgnoreCase) && targetSet.Contains("WD"))
            return true;
        if (string.Equals(aceSid, "WD", StringComparison.OrdinalIgnoreCase) && targetSet.Contains("S-1-1-0"))
            return true;
        if (string.Equals(aceSid, "S-1-5-32-545", StringComparison.OrdinalIgnoreCase) && targetSet.Contains("BU"))
            return true;
        if (string.Equals(aceSid, "BU", StringComparison.OrdinalIgnoreCase) && targetSet.Contains("S-1-5-32-545"))
            return true;
        return false;
    }

    private static List<(char Prefix, int Index)> FindSectionIndices(string sddl)
    {
        var result = new List<(char Prefix, int Index)>();
        int depth = 0;
        for (int i = 0; i < sddl.Length - 1; i++)
        {
            char c = sddl[i];
            if (c == '(') depth++;
            else if (c == ')') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && (c is 'O' or 'G' or 'D' or 'S') && sddl[i + 1] == ':')
            {
                result.Add((c, i));
            }
        }
        return result;
    }

    private static IReadOnlyList<SddlAce> ParseAceList(string acesSegment)
    {
        var aces = new List<SddlAce>();
        int i = 0;
        while (i < acesSegment.Length)
        {
            if (acesSegment[i] != '(')
            {
                throw new FormatException($"Expected '(' in SDDL ACE list at index {i}: {acesSegment}");
            }
            int close = acesSegment.IndexOf(')', i + 1);
            if (close < 0)
            {
                throw new FormatException($"Unclosed '(' in SDDL ACE list: {acesSegment}");
            }
            var inner = acesSegment.Substring(i + 1, close - i - 1);
            var parts = inner.Split(';');
            if (parts.Length != 6)
            {
                throw new FormatException($"SDDL ACE must have 6 semicolon-separated fields: ({inner})");
            }
            aces.Add(new SddlAce(parts[0], parts[1], parts[2], parts[3], parts[4], parts[5]));
            i = close + 1;
        }

        return aces;
    }
}
