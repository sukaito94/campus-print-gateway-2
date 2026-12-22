using System.Runtime.InteropServices;

namespace CampusPrint.Gatekeeper.Diagnostics.Win32;

internal static class WinSpoolNative
{
    public const uint READ_CONTROL = 0x00020000u;
    public const uint WRITE_DAC = 0x00040000u;
    public const uint PRINTER_ACCESS_ADMINISTER = 0x00000004u;
    public const uint PRINTER_ACCESS_USE = 0x00000008u;
    public const uint STANDARD_RIGHTS_REQUIRED = 0x000F0000u;
    public const uint PRINTER_ALL_ACCESS = STANDARD_RIGHTS_REQUIRED | PRINTER_ACCESS_ADMINISTER | PRINTER_ACCESS_USE;

    public const uint OWNER_SECURITY_INFORMATION = 0x00000001u;
    public const uint GROUP_SECURITY_INFORMATION = 0x00000002u;
    public const uint DACL_SECURITY_INFORMATION = 0x00000004u;
    public const uint SDDL_REVISION_1 = 1u;

    public const uint PRINTER_CHANGE_ADD_JOB = 0x00000100u;
    public const uint PRINTER_CHANGE_SET_JOB = 0x00000200u;
    public const uint PRINTER_CHANGE_DELETE_JOB = 0x00000400u;
    public const uint PRINTER_CHANGE_WRITE_JOB = 0x00000800u;
    public const uint PRINTER_CHANGE_JOB =
        PRINTER_CHANGE_ADD_JOB | PRINTER_CHANGE_SET_JOB | PRINTER_CHANGE_DELETE_JOB | PRINTER_CHANGE_WRITE_JOB;

    public const uint WAIT_OBJECT_0 = 0x00000000u;
    public const uint WAIT_TIMEOUT = 0x00000102u;

    // DEVMODEW field bitmasks (wingdi.h)
    public const uint DM_PAPERSIZE = 0x00000002u;
    public const uint DM_COPIES = 0x00000100u;
    public const uint DM_COLOR = 0x00000800u;
    public const uint DM_DUPLEX = 0x00001000u;
    public const uint DM_COLLATE = 0x00008000u;

    // DEVMODEW fixed byte offsets (Unicode, wingdi.h)
    public const int DEVMODEW_OFFSET_DMSIZE = 68;
    public const int DEVMODEW_OFFSET_DMFIELDS = 72;
    public const int DEVMODEW_OFFSET_DMPAPERSIZE = 78;
    public const int DEVMODEW_OFFSET_DMCOPIES = 86;
    public const int DEVMODEW_OFFSET_DMCOLOR = 92;
    public const int DEVMODEW_OFFSET_DMDUPLEX = 94;
    public const int DEVMODEW_OFFSET_DMCOLLATE = 100;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct PRINTER_DEFAULTS
    {
        public IntPtr pDatatype;
        public IntPtr pDevMode;
        public uint DesiredAccess;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEMTIME
    {
        public ushort wYear;
        public ushort wMonth;
        public ushort wDayOfWeek;
        public ushort wDay;
        public ushort wHour;
        public ushort wMinute;
        public ushort wSecond;
        public ushort wMilliseconds;
    }

    /// <summary>
    /// Win32 JOB_INFO_2W layout. pDocument pointer is kept strictly for struct offset alignment
    /// and is NEVER dereferenced or marshaled.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct JOB_INFO_2W
    {
        public uint JobId;
        public IntPtr pPrinterName;
        public IntPtr pMachineName;
        public IntPtr pUserName;
        public IntPtr pDocument; // NEVER marshal or log
        public IntPtr pNotifyName;
        public IntPtr pDatatype;
        public IntPtr pPrintProcessor;
        public IntPtr pParameters;
        public IntPtr pDriverName;
        public IntPtr pDevMode;
        public IntPtr pStatus;
        public IntPtr pSecurityDescriptor;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint StartTime;
        public uint UntilTime;
        public uint TotalPages;
        public uint Size;
        public SYSTEMTIME Submitted;
        public uint Time;
        public uint PagesPrinted;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PRINTER_INFO_3
    {
        public IntPtr pSecurityDescriptor;
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool OpenPrinter(
        string pPrinterName,
        out IntPtr phPrinter,
        ref PRINTER_DEFAULTS pDefault);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool OpenPrinter(
        string pPrinterName,
        out IntPtr phPrinter,
        IntPtr pDefault);

    [DllImport("winspool.drv", SetLastError = true)]
    public static extern bool ClosePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool EnumJobs(
        IntPtr hPrinter,
        uint FirstJob,
        uint NoJobs,
        uint Level,
        IntPtr pJob,
        uint cbBuf,
        out uint pcbNeeded,
        out uint pcReturned);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetPrinter(
        IntPtr hPrinter,
        uint Level,
        IntPtr pPrinter,
        uint cbBuf,
        out uint pcbNeeded);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetPrinter(
        IntPtr hPrinter,
        uint Level,
        IntPtr pPrinter,
        uint Command);

    [DllImport("winspool.drv", SetLastError = true)]
    public static extern IntPtr FindFirstPrinterChangeNotification(
        IntPtr hPrinter,
        uint fdwFilter,
        uint fdwOptions,
        IntPtr pPrinterNotifyOptions);

    [DllImport("winspool.drv", SetLastError = true)]
    public static extern bool FindNextPrinterChangeNotification(
        IntPtr hChange,
        out uint pdwChange,
        IntPtr pvReserved,
        out IntPtr ppPrinterNotifyInfo);

    [DllImport("winspool.drv", SetLastError = true)]
    public static extern bool FindClosePrinterChangeNotification(IntPtr hChange);

    [DllImport("winspool.drv", SetLastError = true)]
    public static extern bool FreePrinterNotifyInfo(IntPtr pPrinterNotifyInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool ConvertSecurityDescriptorToStringSecurityDescriptor(
        IntPtr SecurityDescriptor,
        uint RequestedStringSDRevision,
        uint SecurityInformation,
        out IntPtr StringSecurityDescriptor,
        out uint StringSecurityDescriptorLen);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string StringSecurityDescriptor,
        uint StringSDRevision,
        out IntPtr SecurityDescriptor,
        out uint SecurityDescriptorSize);

    public readonly record struct DevModeFields(
        uint? DmFields,
        short? DmPaperSize,
        short? DmCopies,
        short? DmColor,
        short? DmDuplex,
        short? DmCollate);

    public static DevModeFields ReadDevModeSafe(IntPtr pDevMode)
    {
        if (pDevMode == IntPtr.Zero)
        {
            return default;
        }

        short dmSize = Marshal.ReadInt16(pDevMode, DEVMODEW_OFFSET_DMSIZE);
        if (dmSize < DEVMODEW_OFFSET_DMFIELDS + 4)
        {
            return default;
        }

        uint dmFields = unchecked((uint)Marshal.ReadInt32(pDevMode, DEVMODEW_OFFSET_DMFIELDS));

        short? ReadIf(uint bit, int offset) =>
            (dmFields & bit) != 0 && dmSize >= offset + 2
                ? Marshal.ReadInt16(pDevMode, offset)
                : null;

        return new DevModeFields(
            DmFields: dmFields,
            DmPaperSize: ReadIf(DM_PAPERSIZE, DEVMODEW_OFFSET_DMPAPERSIZE),
            DmCopies: ReadIf(DM_COPIES, DEVMODEW_OFFSET_DMCOPIES),
            DmColor: ReadIf(DM_COLOR, DEVMODEW_OFFSET_DMCOLOR),
            DmDuplex: ReadIf(DM_DUPLEX, DEVMODEW_OFFSET_DMDUPLEX),
            DmCollate: ReadIf(DM_COLLATE, DEVMODEW_OFFSET_DMCOLLATE));
    }

    public static string FormatJobStatusFlags(uint status)
    {
        if (status == 0) return "NONE";
        var flags = new List<string>();
        if ((status & 0x0001) != 0) flags.Add("PAUSED");
        if ((status & 0x0002) != 0) flags.Add("ERROR");
        if ((status & 0x0004) != 0) flags.Add("DELETING");
        if ((status & 0x0008) != 0) flags.Add("SPOOLING");
        if ((status & 0x0010) != 0) flags.Add("PRINTING");
        if ((status & 0x0020) != 0) flags.Add("OFFLINE");
        if ((status & 0x0040) != 0) flags.Add("PAPEROUT");
        if ((status & 0x0080) != 0) flags.Add("PRINTED");
        if ((status & 0x0100) != 0) flags.Add("DELETED");
        if ((status & 0x0200) != 0) flags.Add("BLOCKED_DEVQ");
        if ((status & 0x0400) != 0) flags.Add("USER_INTERVENTION");
        if ((status & 0x0800) != 0) flags.Add("RESTART");
        if ((status & 0x1000) != 0) flags.Add("COMPLETE");
        if ((status & 0x2000) != 0) flags.Add("RETAINED");
        return flags.Count == 0 ? $"0x{status:X}" : string.Join("|", flags);
    }
}
