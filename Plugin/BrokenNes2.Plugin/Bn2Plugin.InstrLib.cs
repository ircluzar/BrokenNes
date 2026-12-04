// SNES instrument management (2026-12-03), the library's section 4 through the real DLL: a .bn2preset dropped on the window (the editor's WM_DROPFILES calls the same
// PresetLibrary.Dropped this hook does), the extra read-only folders (BROKENNES_PRESETS_EXTRA, read every time), and the library's counts. Hooks 360 - 369.
//   360  drop the file named by the UTF-16 string at <value> on this instance (0 done, 1 refused; the words: 361)
//   361  the last words of 360 / 364
//   362  rows of the library: index 0 every row, 1 the read-only rows, 2 the rows the duplicates filter shows
//   363  the first read-only row's id (text)
//   364  rename the first read-only row to "x" and delete it: 1 when both were refused and its file is untouched, 0 when either went through, -1 no read-only row
using System.Runtime.InteropServices;
using BrokenNes2.Ui;

namespace BrokenNes2;

public sealed unsafe partial class Bn2Plugin
{
    private static string lastInstrResult = "";

    private nint InstrLibTestHook(int n, nint index, nint value)
    {
        var libr = PresetLibrary.Instance;
        switch (n)
        {
            case 360:
            {
                string path = Marshal.PtrToStringUni(value) ?? "";
                PresetHost.Current = this;
                var r = libr.Dropped(path);
                lastInstrResult = r.Message;
                return r.Ok && r.Message.Length > 0 ? 0 : 1;
            }
            case 361: return CopyText(lastInstrResult, index, value);
            case 362:
                libr.Rescan();
                return index switch
                {
                    0 => libr.Search("", null).Count,
                    1 => libr.Search("", null).Count(r => libr.IsReadOnly(r.Id)),
                    2 => libr.Duplicates("", null).Count,
                    _ => -1,
                };
            case 363:
            {
                var ro = libr.Search("", null).FirstOrDefault(r => libr.IsReadOnly(r.Id));
                return ro == null ? -1 : CopyText(ro.Id, index, value);
            }
            case 364:
            {
                var ro = libr.Search("", null).FirstOrDefault(r => libr.IsReadOnly(r.Id));
                if (ro == null) return -1;
                var a = libr.Rename(ro.Id, "x");
                var b = libr.Delete(ro.Id);
                lastInstrResult = a.Message + " / " + b.Message;
                return !a.Ok && !b.Ok ? 1 : 0;
            }
        }
        return 0;
    }
}
