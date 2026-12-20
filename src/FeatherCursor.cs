using System.Runtime.InteropServices;

namespace Lightning;

/// <summary>Shows the supplied Feather cursor system-wide while Feather is controlling the desktop.</summary>
internal static class FeatherCursor
{
    const uint OCR_NORMAL = 32512;
    const uint SPI_SETCURSORS = 0x0057;
    const uint SPIF_SENDCHANGE = 0x0002;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr LoadCursorFromFile(string path);
    [DllImport("user32.dll")]
    static extern bool SetSystemCursor(IntPtr hcur, uint id);
    [DllImport("user32.dll")]
    static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    static readonly object Gate = new();
    static bool active;
    static bool restoreFailed;

    internal static bool Active { get { lock (Gate) return active; } }

    internal static void SetActive(bool on)
    {
        lock (Gate)
        {
            if (on == active) return;
            if (on)
            {
                try
                {
                    string file = Path.Combine(AppContext.BaseDirectory, "ui", "assets", "Feather.cur");
                    if (!File.Exists(file)) file = Path.Combine(AppContext.BaseDirectory, "ui", "assets", "Cursor.cur");
                    if (!File.Exists(file))
                    {
                        Program.Log("FeatherCursor: cursor asset missing");
                        return;
                    }
                    IntPtr handle = LoadCursorFromFile(file);
                    if (handle == IntPtr.Zero)
                    {
                        Program.Log("FeatherCursor: LoadCursorFromFile failed");
                        return;
                    }
                    if (!SetSystemCursor(handle, OCR_NORMAL))
                    {
                        Program.Log("FeatherCursor: SetSystemCursor failed err=" + Marshal.GetLastWin32Error());
                        return;
                    }
                    active = true;
                }
                catch (Exception ex) { Program.Log("FeatherCursor activate: " + ex.Message); }
            }
            else
            {
                Restore();
            }
        }
    }

    internal static void Restore()
    {
        lock (Gate)
        {
            if (!active) return;
            active = false;
            try
            {
                if (!SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, SPIF_SENDCHANGE))
                {
                    restoreFailed = true;
                    Program.Log("FeatherCursor: restore failed err=" + Marshal.GetLastWin32Error());
                }
            }
            catch (Exception ex) { Program.Log("FeatherCursor restore: " + ex.Message); }
        }
    }
}
