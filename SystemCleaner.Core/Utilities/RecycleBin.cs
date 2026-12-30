using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace SystemCleaner.Core.Utilities;

internal static class RecycleBin
{
    private const uint Delete = 3;
    private const ushort Silent = 0x4, NoConfirmation = 0x10, AllowUndo = 0x40, NoErrorDialog = 0x400;

    // Without this, a file too big for the bin, or on a drive without one, would be deleted for good unasked.
    private const ushort WarnBeforeDeletingForGood = 0x4000;

    public static void Move(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            // Only the tests run elsewhere.
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else
            {
                File.Delete(path);
            }

            return;
        }

        var operation = new FileOperation
        {
            Function = Delete,
            From = path + "\0", // A list that ends with an empty name
            Flags = Silent | NoConfirmation | AllowUndo | NoErrorDialog | WarnBeforeDeletingForGood
        };

        var error = SHFileOperation(ref operation);
        if (error != 0)
        {
            throw new IOException($"Windows refused with code {error}.", new Win32Exception(error));
        }

        if (operation.WasAborted || Path.Exists(path))
        {
            throw new IOException("It was not moved.");
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref FileOperation operation);

    // shortcut: this layout is right for 64-bit Windows, a 32-bit build would need Pack = 1.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOperation
    {
        public nint Window;
        public uint Function;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool WasAborted;
        public nint NameMappings;
        public string? ProgressTitle;
    }
}
