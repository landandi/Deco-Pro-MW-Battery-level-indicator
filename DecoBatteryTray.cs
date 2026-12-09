using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;

internal sealed class DecoBattery : ApplicationContext
{
    private const string DriverHash = "BC6807CDED5A2C5AAC391903ACAB37A2B266DC49EC58C4A40F3E39D3CA1508C7";
    private const int FirstDevicePointer = 0xD0A7D4;
    private const int ActiveOffset = 0x0C;
    private const int BatteryOffset = 0x10;

    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, int size, out IntPtr read);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);

    private readonly NotifyIcon tray;
    private readonly System.Windows.Forms.Timer timer;
    private Icon icon;
    private bool resourcesDisposed;
    private ContextMenuStrip menu;
    private ToolStripMenuItem showPen;
    private const string PreferenceKey = @"Software\DecoProBatteryTray";
    private readonly System.Collections.Generic.Dictionary<IntPtr, BatteryStrip> strips = new System.Collections.Generic.Dictionary<IntPtr, BatteryStrip>();
    private System.Windows.Forms.Timer placementTimer;
    private int current = -2;
    private int verifiedPid = -1;
    private bool driverMatches;

    [STAThread]
    private static void Main(string[] args)
    {
        using (var app = new DecoBattery(args.Length == 2 && args[0] == "--probe"))
        {
            if (app.tray == null)
            {
                File.WriteAllText(args[1], app.ReadBattery().ToString());
                return;
            }
            using (var mutex = new Mutex(false, "Local\\DecoProBatteryTray"))
            {
                if (!mutex.WaitOne(0)) return;
                try { app.Start(); Application.Run(app); }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }

    private DecoBattery(bool probe)
    {
        if (probe) return;
        menu = new ContextMenuStrip();
        showPen = new ToolStripMenuItem("Show pen icon")
        {
            CheckOnClick = true,
            Checked = (Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\" + PreferenceKey, "ShowPen", 1) as int? ?? 1) != 0
        };
        showPen.CheckedChanged += delegate
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(PreferenceKey))
                key.SetValue("ShowPen", showPen.Checked ? 1 : 0);
            UpdatePlacement();
        };
        menu.Items.Add(showPen);
        menu.Items.Add("Refresh", null, delegate { RefreshStatus(); });
        menu.Items.Add("Exit", null, delegate { ExitThread(); });
        tray = new NotifyIcon { ContextMenuStrip = menu };
        timer = new System.Windows.Forms.Timer { Interval = 12000 };
        timer.Tick += delegate { RefreshStatus(); };
    }

    private void Start()
    {
        RefreshStatus();
        placementTimer = new System.Windows.Forms.Timer { Interval = 750 };
        placementTimer.Tick += delegate { UpdatePlacement(); };
        placementTimer.Start();
        UpdatePlacement();
        timer.Start();
    }

    private static byte[] Read(IntPtr handle, long address, int count)
    {
        var data = new byte[count];
        IntPtr actual;
        return ReadProcessMemory(handle, new IntPtr(address), data, count, out actual)
            && actual.ToInt64() == count ? data : null;
    }

    private int ReadBattery()
    {
        try
        {
            using (var query = new ManagementObjectSearcher(
                "SELECT Name FROM Win32_PnPEntity WHERE Name = 'Deco Pro MW' AND Present = True AND Status = 'OK'"))
            using (var devices = query.Get())
                if (devices.Count != 1) return -1;

            foreach (Process driver in Process.GetProcessesByName("XPPenTablet"))
            using (driver)
            {
                ProcessModule module = driver.MainModule;
                if (verifiedPid != driver.Id)
                {
                    using (var sha = SHA256.Create())
                    using (var file = File.OpenRead(module.FileName))
                        driverMatches = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") == DriverHash;
                    verifiedPid = driver.Id;
                }
                if (!driverMatches) continue;

                IntPtr handle = OpenProcess(0x10, false, driver.Id);
                if (handle == IntPtr.Zero) continue;
                try
                {
                    byte[] pointer = Read(handle, module.BaseAddress.ToInt64() + FirstDevicePointer, 4);
                    if (pointer == null) continue;
                    uint address = BitConverter.ToUInt32(pointer, 0);
                    if (address == 0) continue;
                    byte[] data = Read(handle, address + (long)ActiveOffset, 8);
                    if (data == null || data[0] != 1) continue;
                    int percentage = BitConverter.ToInt32(data, BatteryOffset - ActiveOffset);
                    if (percentage >= 0 && percentage <= 100) return percentage;
                }
                finally { CloseHandle(handle); }
            }
        }
        catch (IOException) {}
        catch (ManagementException) {}
        catch (System.ComponentModel.Win32Exception) {}
        catch (InvalidOperationException) {}
        catch (UnauthorizedAccessException) {}
        return -1;
    }

    private void RefreshStatus()
    {
        int percentage = ReadBattery();
        if (percentage == current) return;
        current = percentage;
        UpdatePlacement();
        if (icon == null) tray.Icon = icon = DrawPenIcon();
        tray.Text = percentage < 0 ? "Deco Pro MW: battery unavailable" : "Deco Pro MW: " + percentage + "%";
    }

    private void UpdatePlacement()
    {
        if (placementTimer == null) return;
        IntPtr[] bars = BatteryStrip.Taskbars();
        foreach (IntPtr previous in new System.Collections.Generic.List<IntPtr>(strips.Keys))
        {
            if (Array.IndexOf(bars, previous) >= 0) continue;
            strips[previous].Dispose();
            strips.Remove(previous);
        }
        bool placed = false;
        foreach (IntPtr bar in bars)
        {
            BatteryStrip strip;
            if (!strips.TryGetValue(bar, out strip)) strips.Add(bar, strip = new BatteryStrip(menu));
            placed |= strip.Place(bar, current, showPen.Checked);
        }
        tray.Visible = !placed;
    }

    private static Icon DrawPenIcon()
    {
        using (var bitmap = new Bitmap(32, 32))
        using (Graphics graphics = Graphics.FromImage(bitmap))
        using (var pen = new Pen(Color.Black, 2.2f))
        {
            graphics.Clear(Color.Transparent);
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            pen.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
            graphics.DrawPolygon(pen, new PointF[]
            {
                new PointF(5, 27), new PointF(7, 19), new PointF(22, 4),
                new PointF(25, 4), new PointF(28, 7), new PointF(28, 10),
                new PointF(13, 25)
            });
            graphics.DrawLine(pen, 19, 7, 25, 13);
            graphics.DrawLine(pen, 8, 19, 13, 24);
            IntPtr handle = bitmap.GetHicon();
            try { using (Icon borrowed = Icon.FromHandle(handle)) return (Icon)borrowed.Clone(); }
            finally { DestroyIcon(handle); }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !resourcesDisposed && tray != null)
        {
            resourcesDisposed = true;
            timer.Dispose();
            if (placementTimer != null) placementTimer.Dispose();
            foreach (BatteryStrip strip in strips.Values) strip.Dispose();
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            if (icon != null) icon.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class BatteryStrip : Form
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PointNative { public int X, Y; public PointNative(int x, int y) { X = x; Y = y; } }
    [StructLayout(LayoutKind.Sequential)]
    private struct Blend { public byte Operation, Flags, Opacity, AlphaFormat; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string name, string caption);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string name, string caption);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen,
        ref PointNative position, ref PointNative size, IntPtr image, ref PointNative origin, int key, ref Blend blend, int flags);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    private IntPtr taskbarOwner;
    private Rectangle lastBounds;
    private int lastPercentage = -2;
    private bool lastShowPen;

    private readonly ContextMenuStrip menu;

    internal BatteryStrip(ContextMenuStrip menu)
    {
        this.menu = menu;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x80 | 0x80000;
            return cp;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Right) menu.Show(PointToScreen(e.Location));
    }

    internal static IntPtr[] Taskbars()
    {
        var bars = new System.Collections.Generic.List<IntPtr>();
        IntPtr primary = FindWindow("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero) bars.Add(primary);
        IntPtr secondary = IntPtr.Zero;
        while ((secondary = FindWindowEx(IntPtr.Zero, secondary, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            bars.Add(secondary);
        return bars.ToArray();
    }

    internal bool Place(IntPtr bar, int percentage, bool showPen)
    {
        Rect taskbar, widget, primaryRect;
        IntPtr primary = FindWindow("Shell_TrayWnd", null);
        IntPtr neighbor = FindWindowEx(bar, IntPtr.Zero, "WirelessBatteryWidget", null);
        if (!IsWindowVisible(bar) || !GetWindowRect(bar, out taskbar) ||
            taskbar.Bottom - taskbar.Top < 12 ||
            taskbar.Right - taskbar.Left < 2 * (taskbar.Bottom - taskbar.Top))
            return HideStrip();

        float scale = Math.Max(1f, GetDpiForWindow(bar) / 96f);
        int anchor;
        if (neighbor != IntPtr.Zero && IsWindowVisible(neighbor) && GetWindowRect(neighbor, out widget)
            && widget.Right > widget.Left)
            anchor = widget.Left;
        else
        {
            IntPtr original = FindWindowEx(primary, IntPtr.Zero, "WirelessBatteryWidget", null);
            if (bar == primary || original == IntPtr.Zero || !GetWindowRect(original, out widget)
                || widget.Right <= widget.Left || !GetWindowRect(primary, out primaryRect))
                return HideStrip();
            float primaryScale = Math.Max(1f, GetDpiForWindow(primary) / 96f);
            anchor = taskbar.Right - (int)((primaryRect.Right - widget.Left) * scale / primaryScale);
        }

        int width = (int)Math.Ceiling(53 * scale);
        int height = (int)Math.Ceiling(24 * scale);
        var bounds = new Rectangle(anchor - width - (int)(4 * scale),
            taskbar.Top + (taskbar.Bottom - taskbar.Top - height) / 2, width, height);
        if (bounds.Left < taskbar.Left || bounds.Top < taskbar.Top || bounds.Bottom > taskbar.Bottom)
            return HideStrip();
        if (!Visible || bounds != lastBounds || percentage != lastPercentage || showPen != lastShowPen)
        {
            if (!Render(bounds, scale, percentage, showPen)) return HideStrip();
            if (taskbarOwner != bar)
            {
                SetWindowLongPtr(Handle, -8, bar);
                taskbarOwner = bar;
            }
            if (!Visible) Show();
            RaiseAboveTaskbar();
            lastBounds = bounds;
            lastPercentage = percentage;
            lastShowPen = showPen;
        }
        else
        {
            for (IntPtr below = GetWindow(bar, 2); below != IntPtr.Zero; below = GetWindow(below, 2))
            {
                if (below != Handle) continue;
                RaiseAboveTaskbar();
                break;
            }
        }
        return true;
    }

    private void RaiseAboveTaskbar()
    {
        SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x13);
    }

    private bool HideStrip()
    {
        if (Visible) Hide();
        return false;
    }

    private bool Render(Rectangle bounds, float scale, int percentage, bool showPen)
    {
        using (var bitmap = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
        {
            using (Graphics graphics = Graphics.FromImage(bitmap))
            using (var pen = new Pen(Color.Black, 1.2f))
            using (var font = new Font(SystemFonts.MessageBoxFont.FontFamily, 12f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var format = new StringFormat { LineAlignment = StringAlignment.Center })
            {
                graphics.Clear(Color.FromArgb(1, 0, 0, 0));
                graphics.ScaleTransform(scale, scale);
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                if (showPen)
                {
                    pen.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
                    graphics.DrawPolygon(pen, new PointF[]
                    {
                        new PointF(2, 18), new PointF(3, 13), new PointF(11, 5),
                        new PointF(13, 5), new PointF(15, 7), new PointF(15, 9), new PointF(7, 17)
                    });
                    graphics.DrawLine(pen, 10, 6, 14, 10);
                }
                string label = percentage < 0 ? "?" : percentage.ToString() + "%";
                graphics.DrawString(label, font, Brushes.Black, new RectangleF(19, 0, 34, 24), format);
            }

            IntPtr screen = GetDC(IntPtr.Zero);
            IntPtr memory = CreateCompatibleDC(screen);
            IntPtr image = bitmap.GetHbitmap(Color.FromArgb(0));
            IntPtr previous = SelectObject(memory, image);
            try
            {
                var position = new PointNative(bounds.X, bounds.Y);
                var size = new PointNative(bounds.Width, bounds.Height);
                var origin = new PointNative(0, 0);
                var blend = new Blend { Opacity = 255, AlphaFormat = 1 };
                return UpdateLayeredWindow(Handle, screen, ref position, ref size, memory, ref origin, 0, ref blend, 2);
            }
            finally
            {
                SelectObject(memory, previous);
                DeleteObject(image);
                DeleteDC(memory);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }
}
