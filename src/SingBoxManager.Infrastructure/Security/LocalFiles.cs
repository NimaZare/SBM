using System.Runtime.InteropServices;

namespace SingBoxManager.Infrastructure;

internal static class LocalFiles
{
    private const int CurrentDirectory = -100;
    private const int NoFollow = 0x100;
    private const uint Required = 0x0f;
    private const int TypeMask = 0xf000;
    private const int Regular = 0x8000;
    private const int DirectoryType = 0x4000;

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Owner;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Stat(int dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxStat result);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint CurrentUser();

    public static void Check(string path, bool managed = true, bool? directory = null)
    {
        if (OperatingSystem.IsLinux())
        {
            if (Stat(CurrentDirectory, path, NoFollow, Required, out var info) != 0)
            {
                if (Marshal.GetLastPInvokeError() == 2) return;
                throw new SbmException("Cannot read file metadata.");
            }
            var type = info.Mode & TypeMask;
            if ((info.Mask & Required) != Required || type is not (Regular or DirectoryType) ||
                (type == Regular && info.Links != 1) || (directory.HasValue && (type == DirectoryType) != directory.Value) ||
                (managed && info.Owner != CurrentUser()))
                throw new SbmException("Unsafe file type, link count or owner.");
            return;
        }
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0 ||
                (directory.HasValue && attrs.HasFlag(FileAttributes.Directory) != directory.Value))
                throw new SbmException("Unexpected file type or link.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    public static void CheckParents(string path)
    {
        for (var dir = Directory.GetParent(Path.GetFullPath(path)); dir != null; dir = dir.Parent)
            Check(dir.FullName, managed: false, directory: true);
    }

    public static void PrivateFile(string file)
    {
        Check(file, directory: false);
        if (!OperatingSystem.IsWindows() && File.Exists(file) && File.GetUnixFileMode(file) != SafeFiles.Private)
            File.SetUnixFileMode(file, SafeFiles.Private);
    }
}
