using System.Runtime.InteropServices;

namespace Jolta.Platform;

/// <summary>
/// Enforces Windows email-attachment safety before opening files extracted from mail:
/// blocks direct opening of executable/script/container attachment types, stamps
/// Mark-of-the-Web (<c>Zone.Identifier</c> = Internet), and invokes Windows Attachment
/// Manager (<c>IAttachmentExecute</c>) so Windows policy and antivirus scanners run.
/// </summary>
public static class AttachmentSecurity
{
    // Stable client GUID identifying Jolta to Windows Attachment Manager.
    private static readonly Guid JoltaClientGuid = new("7c4b3a91-2d8e-4f15-9a62-8e3c1b5d4f72");

    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".ps1xml",
        ".vbs", ".vbe", ".vb", ".js", ".jse", ".wsf", ".wsh", ".msc", ".cpl",
        ".msi", ".msp", ".mst", ".scr", ".pif", ".hta", ".reg", ".inf", ".scf",
        ".lnk", ".url", ".jar", ".dll", ".ocx", ".sys", ".drv", ".appref-ms",
        ".application", ".gadget", ".chm", ".iso", ".img", ".vhd", ".vhdx",
        ".cab", ".msix", ".appx", ".msixbundle", ".appxbundle", ".diagcab",
        ".settingcontent-ms", ".library-ms", ".searchconnector-ms", ".action",
        ".ade", ".adp", ".bas", ".crt", ".csh", ".der", ".fxp", ".hlp",
        ".ins", ".isp", ".its", ".ksh", ".mad", ".maf", ".mag", ".mam",
        ".maq", ".mar", ".mas", ".mat", ".mau", ".mav", ".maw", ".mda",
        ".mdb", ".mde", ".mdt", ".mdw", ".mdz", ".ops", ".pcd", ".plg",
        ".prf", ".prg", ".pst", ".shb", ".shs", ".tmp", ".vsmacros", ".vsw",
        ".ws", ".xnk"
    };

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// Returns true if <paramref name="fileName"/> has a dangerous or executable extension
    /// (or no extension / reserved Windows device name) that must not be launched directly.
    /// </summary>
    public static bool IsBlockedForDirectOpen(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return true;

        var leaf = Path.GetFileName(fileName).TrimEnd(' ', '.');
        if (string.IsNullOrEmpty(leaf)) return true;

        var stem = Path.GetFileNameWithoutExtension(leaf);
        if (ReservedDeviceNames.Contains(stem)) return true;

        var ext = Path.GetExtension(leaf);
        if (string.IsNullOrEmpty(ext)) return true;

        return BlockedExtensions.Contains(ext);
    }

    private const uint FileNamedStreams = 0x00040000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    /// <summary>
    /// Returns true if the actual volume backing <paramref name="directoryPath"/> (including
    /// mounted volumes and junctions) supports NTFS alternate data streams (required to preserve
    /// Mark-of-the-Web <c>Zone.Identifier</c>, e.g. NTFS/ReFS; false for FAT32/exFAT).
    /// </summary>
    public static bool SupportsZoneIdentifier(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return false;
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = CreateFileW(
                directoryPath,
                0,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);
            if (handle == IntPtr.Zero || handle == InvalidHandleValue)
            {
                return false;
            }
            if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, out _, out _, out uint flags, IntPtr.Zero, 0))
            {
                return false;
            }
            return (flags & FileNamedStreams) != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (handle != IntPtr.Zero && handle != InvalidHandleValue)
            {
                CloseHandle(handle);
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationByHandleW(
        IntPtr hFile,
        IntPtr lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        IntPtr lpFileSystemNameBuffer,
        uint nFileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// Stamps the NTFS <c>:Zone.Identifier</c> alternate data stream with <c>ZoneId=3</c>
    /// (Internet zone) so Windows marks the file as coming from email even if COM fails.
    /// </summary>
    public static void StampInternetZone(string localPath)
    {
        // NTFS ADS path; throws if the volume/path rejects it so callers never silently strip MotW.
        File.WriteAllText(localPath + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
    }

    /// <summary>
    /// Applies Windows Attachment Manager policy (<c>IAttachmentExecute.Save</c>) and
    /// Mark-of-the-Web to an exported attachment file without launching it.
    /// </summary>
    public static void SaveWithAttachmentManager(string localPath, string originalFileName)
    {
        StampInternetZone(localPath);

        var ae = (IAttachmentExecute)(object)new AttachmentServicesComObject();
        try
        {
            var clientGuid = JoltaClientGuid;
            Marshal.ThrowExceptionForHR(ae.SetClientGuid(ref clientGuid));
            if (!string.IsNullOrWhiteSpace(originalFileName))
            {
                ae.SetFileName(originalFileName);
            }
            Marshal.ThrowExceptionForHR(ae.SetSource("about:internet"));
            Marshal.ThrowExceptionForHR(ae.SetLocalPath(localPath));

            int saveHr = ae.Save();
            if (saveHr < 0)
            {
                Marshal.ThrowExceptionForHR(saveHr);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(ae);
        }
    }

    /// <summary>
    /// Applies Windows Attachment Manager policy (<c>IAttachmentExecute.Save</c>) and opens
    /// the attachment through <c>IAttachmentExecute.Execute</c>. Never falls back to raw
    /// <c>ShellExecute</c> bypassing Windows attachment policy.
    /// </summary>
    public static void SaveAndExecuteWithAttachmentManager(string localPath, string originalFileName, IntPtr ownerHwnd)
    {
        StampInternetZone(localPath);

        var ae = (IAttachmentExecute)(object)new AttachmentServicesComObject();
        try
        {
            var clientGuid = JoltaClientGuid;
            Marshal.ThrowExceptionForHR(ae.SetClientGuid(ref clientGuid));
            if (!string.IsNullOrWhiteSpace(originalFileName))
            {
                ae.SetFileName(originalFileName);
            }
            Marshal.ThrowExceptionForHR(ae.SetSource("about:internet"));
            Marshal.ThrowExceptionForHR(ae.SetLocalPath(localPath));

            int saveHr = ae.Save();
            if (saveHr < 0)
            {
                Marshal.ThrowExceptionForHR(saveHr);
            }

            int execHr = ae.Execute(ownerHwnd, null, IntPtr.Zero);
            // ERROR_CANCELLED (0x800704C7) means the user cancelled the Windows security prompt.
            if (execHr < 0 && execHr != unchecked((int)0x800704C7))
            {
                Marshal.ThrowExceptionForHR(execHr);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(ae);
        }
    }

    [ComImport]
    [Guid("4125DD96-E03A-4103-8F70-E0597D803B9C")]
    private sealed class AttachmentServicesComObject
    {
    }

    [ComImport]
    [Guid("73DB1241-1E85-4581-8E4F-A81E1D0F8C57")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAttachmentExecute
    {
        [PreserveSig] int SetClientTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        [PreserveSig] int SetClientGuid(ref Guid guid);
        [PreserveSig] int SetLocalPath([MarshalAs(UnmanagedType.LPWStr)] string pszLocalPath);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        [PreserveSig] int SetSource([MarshalAs(UnmanagedType.LPWStr)] string pszSource);
        [PreserveSig] int SetReferrer([MarshalAs(UnmanagedType.LPWStr)] string pszReferrer);
        [PreserveSig] int CheckPolicy();
        [PreserveSig] int Prompt(IntPtr hwnd, uint prompt, out uint paction);
        [PreserveSig] int Save();
        [PreserveSig] int Execute(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] string? pszVerb, IntPtr phProcess);
        [PreserveSig] int SaveWithUI(IntPtr hwnd);
        [PreserveSig] int ClearClientState();
    }
}
