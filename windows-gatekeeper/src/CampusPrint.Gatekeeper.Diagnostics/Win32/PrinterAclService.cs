using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Diagnostics;

namespace CampusPrint.Gatekeeper.Diagnostics.Win32;

internal static class PrinterAclService
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    public static string ReadPrinterDaclSddl(string printerName, bool includeOwnerAndGroup = false)
    {
        var defaults = new WinSpoolNative.PRINTER_DEFAULTS
        {
            pDatatype = IntPtr.Zero,
            pDevMode = IntPtr.Zero,
            DesiredAccess = WinSpoolNative.READ_CONTROL
        };

        if (!WinSpoolNative.OpenPrinter(printerName, out var hPrinter, ref defaults))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to open printer '{printerName}' with READ_CONTROL.");
        }

        try
        {
            WinSpoolNative.GetPrinter(hPrinter, 3, IntPtr.Zero, 0, out var needed);
            if (needed == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetPrinter level 3 returned 0 needed bytes.");
            }

            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!WinSpoolNative.GetPrinter(hPrinter, 3, buffer, needed, out _))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetPrinter level 3 failed.");
                }

                var info3 = Marshal.PtrToStructure<WinSpoolNative.PRINTER_INFO_3>(buffer);
                if (info3.pSecurityDescriptor == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Printer returned NULL pSecurityDescriptor.");
                }

                uint secInfo = WinSpoolNative.DACL_SECURITY_INFORMATION;
                if (includeOwnerAndGroup)
                {
                    secInfo |= WinSpoolNative.OWNER_SECURITY_INFORMATION | WinSpoolNative.GROUP_SECURITY_INFORMATION;
                }

                if (!WinSpoolNative.ConvertSecurityDescriptorToStringSecurityDescriptor(
                        info3.pSecurityDescriptor,
                        WinSpoolNative.SDDL_REVISION_1,
                        secInfo,
                        out var pStringSd,
                        out _))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "ConvertSecurityDescriptorToStringSecurityDescriptor failed.");
                }

                try
                {
                    return Marshal.PtrToStringUni(pStringSd) ?? string.Empty;
                }
                finally
                {
                    WinSpoolNative.LocalFree(pStringSd);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            WinSpoolNative.ClosePrinter(hPrinter);
        }
    }

    public static void WritePrinterDaclSddl(string printerName, string daclOnlyOrFullSddl)
    {
        // Strip O:/G:/S: if caller passed a full SDDL, so SetPrinter only modifies the DACL (WRITE_DAC)
        // and never requires SeRestorePrivilege for arbitrary owner reassignment.
        var parsed = PrinterAclSddlHelper.ParseSddl(daclOnlyOrFullSddl);
        var daclOnlySddl = PrinterAclSddlHelper.SerializeSddl(
            new ParsedSddl(null, null, parsed.DaclFlags, parsed.DaclAces, null));

        if (!WinSpoolNative.ConvertStringSecurityDescriptorToSecurityDescriptor(
                daclOnlySddl,
                WinSpoolNative.SDDL_REVISION_1,
                out var pSd,
                out _))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Invalid SDDL string: {daclOnlySddl}");
        }

        try
        {
            var defaults = new WinSpoolNative.PRINTER_DEFAULTS
            {
                pDatatype = IntPtr.Zero,
                pDevMode = IntPtr.Zero,
                DesiredAccess = WinSpoolNative.WRITE_DAC | WinSpoolNative.READ_CONTROL
            };

            if (!WinSpoolNative.OpenPrinter(printerName, out var hPrinter, ref defaults))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    $"Failed to open printer '{printerName}' with WRITE_DAC | READ_CONTROL (run from elevated admin prompt when using --apply).");
            }

            try
            {
                var info3 = new WinSpoolNative.PRINTER_INFO_3 { pSecurityDescriptor = pSd };
                var pInfo3 = Marshal.AllocHGlobal(Marshal.SizeOf<WinSpoolNative.PRINTER_INFO_3>());
                try
                {
                    Marshal.StructureToPtr(info3, pInfo3, false);
                    if (!WinSpoolNative.SetPrinter(hPrinter, 3, pInfo3, 0))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), $"SetPrinter level 3 failed for '{printerName}'.");
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pInfo3);
                }
            }
            finally
            {
                WinSpoolNative.ClosePrinter(hPrinter);
            }
        }
        finally
        {
            WinSpoolNative.LocalFree(pSd);
        }
    }

    public static void Inspect(string printerName)
    {
        var fullSddl = ReadPrinterDaclSddl(printerName, includeOwnerAndGroup: true);
        var daclSddl = ReadPrinterDaclSddl(printerName, includeOwnerAndGroup: false);
        var parsed = PrinterAclSddlHelper.ParseSddl(fullSddl);

        Console.WriteLine($"Printer     : {printerName}");
        Console.WriteLine($"Full SDDL   : {fullSddl}");
        Console.WriteLine($"DACL SDDL   : {daclSddl}");
        Console.WriteLine($"DACL Flags  : {parsed.DaclFlags}");
        Console.WriteLine($"DACL ACEs ({parsed.DaclAces.Count}):");
        foreach (var ace in parsed.DaclAces)
        {
            if (PrinterAclSddlHelper.TryParseAccessMask(ace.RightsRaw, out var mask))
            {
                var hasPrintUse = (mask & PrinterAclSddlHelper.PrinterAccessUse) != 0 ||
                                  (mask & PrinterAclSddlHelper.GenericAll) != 0 ||
                                  (mask & PrinterAclSddlHelper.GenericExecute) != 0 ||
                                  (mask & PrinterAclSddlHelper.GenericWrite) != 0;
                Console.WriteLine($"  {ace}  mask=0x{mask:X8}  print_use={hasPrintUse}");
            }
            else
            {
                Console.WriteLine($"  {ace}  mask=UNRECOGNIZED({ace.RightsRaw})  print_use=unknown");
            }
        }
    }

    public static void Backup(string printerName, string backupFilePath, bool force)
    {
        if (File.Exists(backupFilePath) && !force)
        {
            throw new InvalidOperationException(
                $"Backup file '{backupFilePath}' already exists. Refusing to overwrite without --force.");
        }

        var daclSddl = ReadPrinterDaclSddl(printerName, includeOwnerAndGroup: false);
        var backup = PrinterAclSddlHelper.CreateBackup(
            printerName,
            Environment.MachineName,
            daclSddl,
            DateTimeOffset.UtcNow);

        var dir = Path.GetDirectoryName(Path.GetFullPath(backupFilePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        File.WriteAllText(backupFilePath, JsonSerializer.Serialize(backup, PrettyJson));
        Console.WriteLine($"Saved verified ACL backup -> {backupFilePath}");
        Console.WriteLine($"SDDL SHA-256: {backup.SddlSha256}");
    }

    public static PrinterAclBackup LoadAndVerifyBackup(string printerName, string backupFilePath)
    {
        if (!File.Exists(backupFilePath))
        {
            throw new FileNotFoundException($"Backup file not found: {backupFilePath}");
        }

        var json = File.ReadAllText(backupFilePath);
        var backup = JsonSerializer.Deserialize<PrinterAclBackup>(json)
            ?? throw new InvalidOperationException("Failed to deserialize backup JSON.");
        PrinterAclSddlHelper.VerifyBackup(backup, printerName);
        return backup;
    }

    public static void TestLock(
        string printerName,
        string backupFilePath,
        AclTestLockMode mode,
        IReadOnlyList<string> targetSids,
        bool apply)
    {
        var backup = LoadAndVerifyBackup(printerName, backupFilePath);
        var currentDaclSddl = ReadPrinterDaclSddl(printerName, includeOwnerAndGroup: false);
        var result = PrinterAclSddlHelper.BuildTestLockSddl(currentDaclSddl, mode, targetSids);

        Console.WriteLine($"Backup verified (SHA-256: {backup.SddlSha256}).");
        Console.WriteLine($"Mode        : {mode}");
        Console.WriteLine($"Target SIDs : {string.Join(", ", result.TargetSids)}");
        Console.WriteLine($"Before SDDL : {result.BeforeSddl}");
        Console.WriteLine($"After SDDL  : {result.AfterSddl}");
        foreach (var note in result.Notes)
        {
            Console.WriteLine($"  * {note}");
        }

        if (!apply)
        {
            Console.WriteLine("DRY-RUN ONLY: live printer ACL was NOT modified. Pass --apply to write.");
            return;
        }

        WritePrinterDaclSddl(printerName, result.AfterSddl);
        Console.WriteLine("APPLIED test-lock DACL to live printer. Run 'acl restore --apply' when testing finishes.");
    }

    public static void Restore(string printerName, string backupFilePath, bool apply)
    {
        var backup = LoadAndVerifyBackup(printerName, backupFilePath);
        var currentDaclSddl = ReadPrinterDaclSddl(printerName, includeOwnerAndGroup: false);

        Console.WriteLine($"Backup verified (SHA-256: {backup.SddlSha256}).");
        Console.WriteLine($"Current DACL : {currentDaclSddl}");
        Console.WriteLine($"Restore DACL : {backup.OriginalSddl}");

        if (!apply)
        {
            Console.WriteLine("DRY-RUN ONLY: live printer ACL was NOT modified. Pass --apply to restore.");
            return;
        }

        WritePrinterDaclSddl(printerName, backup.OriginalSddl);
        Console.WriteLine("RESTORED original printer DACL from verified backup.");
    }
}
