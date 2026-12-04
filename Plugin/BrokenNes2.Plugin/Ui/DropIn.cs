// SNES instrument management (2026-12-03): files dropped ON the plugin's window (a .bn2preset from Explorer: loaded into this instance, copied into the library when it is new).
// The window says it takes files (DragAcceptFiles); WM_DROPFILES lists them (DragQueryFile) and the editor hands each to the library (PresetLibrary.Dropped, the same call test hook 360 makes).
using System.Runtime.InteropServices;

namespace BrokenNes2.Ui;

internal static unsafe partial class DropIn
{
    public const uint WM_DROPFILES = 0x0233;

    [LibraryImport("shell32.dll")] private static partial void DragAcceptFiles(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool accept);
    [LibraryImport("shell32.dll", EntryPoint = "DragQueryFileW")] private static partial uint DragQueryFile(nint hDrop, uint iFile, char* file, uint cch);
    [LibraryImport("shell32.dll")] private static partial void DragFinish(nint hDrop);

    public static void Accept(nint hwnd) => DragAcceptFiles(hwnd, true);

    /// <summary>The files of a WM_DROPFILES (and lets the drop go).</summary>
    public static List<string> Files(nint hDrop)
    {
        var list = new List<string>();
        try
        {
            uint n = DragQueryFile(hDrop, 0xFFFFFFFF, null, 0);
            char* buf = stackalloc char[1024];
            for (uint i = 0; i < n && i < 64; i++) { uint k = DragQueryFile(hDrop, i, buf, 1024); if (k > 0) list.Add(new string(buf, 0, (int)k)); }
        }
        finally { DragFinish(hDrop); }
        return list;
    }
}
