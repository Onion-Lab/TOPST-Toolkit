using System.Runtime.InteropServices;

namespace TopstToolkit.Core.Components;

/// <summary>NTFS hard links: a second name for a file's bytes, stored once, made without administrator rights.</summary>
public static class HardLink
{
    /// <summary>Makes <paramref name="link"/> another name of <paramref name="existing"/>; false when it cannot be made (another drive, FAT, a name that exists).</summary>
    public static bool Create(string link, string existing) =>
        OperatingSystem.IsWindows() && CreateHardLinkW(link, existing, IntPtr.Zero);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);
}
