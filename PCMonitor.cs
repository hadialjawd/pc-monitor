// PCMonitor - tiny gaming-HUD that docks inside the Windows taskbar + crash logger.
// GPU data: nvidia-smi (ships with the NVIDIA driver). CPU power: Windows "Energy Meter" (Intel RAPL).
// Network: the real internet adapter only (VPN/virtual adapters skipped). Ping: 1.1.1.1 every 2 s.
// Logs one line per second to logs\yyyy-MM-dd.csv, flushed every line so the last
// readings before a freeze survive. Right-click the tray icon for options / exit.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

class Overlay : Form
{
    // ---------- Win32 ----------
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [StructLayout(LayoutKind.Sequential)]
    class MEMSTATUS { public uint len = 64; public uint load; public ulong total, avail, pt, pa, vt, va, ve; }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] MEMSTATUS m);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr v);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            // layered | click-through | no taskbar/alt-tab | never takes focus | topmost
            cp.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x08000000 | 0x8;
            return cp;
        }
    }
    protected override bool ShowWithoutActivation { get { return true; } }

    // ---------- look ----------
    // one wide row: GPU | CPU | PWR | RAM | NET | PING
    static readonly int[] CW = { 58, 54, 64, 58, 112, 62 };
    const int Gap = 10;
    const int H = 44;
    static readonly int W = Sum(CW) + Gap * (CW.Length + 1);
    static int Sum(int[] a) { int t = 0; foreach (int v in a) t += v; return t; }
    static readonly Color BgCol = Color.FromArgb(10, 14, 24), CellCol = Color.FromArgb(22, 29, 46),
        Track = Color.FromArgb(38, 48, 73), LabelDim = Color.FromArgb(150, 160, 185), Txt = Color.FromArgb(240, 244, 255),
        CGpu = Color.FromArgb(255, 122, 69), CCpu = Color.FromArgb(56, 189, 248), CPwr = Color.FromArgb(250, 204, 21),
        CRam = Color.FromArgb(167, 139, 250), CNet = Color.FromArgb(52, 211, 153), CPing = Color.FromArgb(244, 114, 182),
        Good = Color.FromArgb(74, 222, 128), Warn = Color.FromArgb(250, 204, 21), Bad = Color.FromArgb(244, 63, 94);
    Font fVal, fMid, fLbl;
    Color bg = Color.FromArgb(29, 35, 43);   // replaced by the real taskbar colour when docked
    bool docked;
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern uint GetPixel(IntPtr dc, int x, int y);

    // read the taskbar colour just to the right of the HUD so we paint the exact same shade
    void SampleTaskbarColour()
    {
        if (!docked) return;
        int sx = Left + Width + 6, cy = Top + Height / 2;
        IntPtr dc = GetDC(IntPtr.Zero);
        try
        {
            uint a = GetPixel(dc, sx, cy - 12), b = GetPixel(dc, sx, cy), c = GetPixel(dc, sx, cy + 12);
            if (a == 0xFFFFFFFF || b == 0xFFFFFFFF) return;
            Color ca = FromRef(a), cb = FromRef(b), cc = FromRef(c);
            // only trust it if it's a flat area (not an icon)
            if (Diff(ca, cb) < 14 && Diff(cb, cc) < 14 && Diff(cb, bg) > 2) { bg = cb; Invalidate(); }
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }
    static Color FromRef(uint r) { return Color.FromArgb((int)(r & 0xFF), (int)((r >> 8) & 0xFF), (int)((r >> 16) & 0xFF)); }
    static int Diff(Color x, Color y) { return Math.Abs(x.R - y.R) + Math.Abs(x.G - y.G) + Math.Abs(x.B - y.B); }

    // ---------- state ----------
    readonly object gpuLock = new object();
    string[] gpu; DateTime gpuTime = DateTime.MinValue;
    Process smi;
    volatile bool quitting;
    long lastIdle, lastKernel, lastUser;
    StreamWriter log; string logDay;
    readonly string baseDir = AppDomain.CurrentDomain.BaseDirectory;
    readonly NotifyIcon tray = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly System.Windows.Forms.Timer zTimer = new System.Windows.Forms.Timer();
    int corner = 1;           // floating mode: 0 TL, 1 TR, 2 BL, 3 BR
    int screenIdx = -1;       // -1 = first non-primary screen if any
    bool dock = true;         // sit inside the taskbar
    MenuItem dockItem;

    PerformanceCounter cpuPowerCounter;
    const double OtherWatts = 45;        // board, RAM, drives, fans: can't be measured
    const double PsuEfficiency = 0.88;   // wall draw = DC load / efficiency (logged only)

    // network
    NetworkInterface[] nics = new NetworkInterface[0];
    int nicRefresh;
    long lastRx = -1, lastTx = -1; DateTime lastNetT;
    static readonly Regex VirtualNic = new Regex("virtual|vpn|zerotier|radmin|tap-|wireguard|warp|cloudflare|hyper-v|vethernet|loopback|npcap|tunnel|miniport|wsl|vmware|virtualbox|bluetooth", RegexOptions.IgnoreCase);
    volatile int pingMs = -2;            // -2 = not yet, -1 = timeout

    // latest values for painting
    double vTemp = double.NaN, vGpuUtil = double.NaN, vCpu, vRamUsed, vRamTot, vTotalW = double.NaN, vDown = double.NaN, vUp = double.NaN;
    ulong vThr;

    const string Query = "temperature.gpu,utilization.gpu,power.draw,power.limit,clocks.gr,memory.used,memory.total,fan.speed,clocks_throttle_reasons.active";

    Overlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = BgCol;
        Opacity = 0.99;   // exactly 1.0 makes a click-through layered window invisible
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        Size = new Size(W, H);

        // same family as the taskbar clock
        fVal = MakeFont("Segoe UI Variable Display Semibold", 16f);
        fMid = MakeFont("Segoe UI Variable Display Semibold", 14f);
        fLbl = MakeFont("Segoe UI Variable Text", 11f);

        GetSystemTimes(out lastIdle, out lastKernel, out lastUser);
        CleanOldLogs();
        LoadSettings();
        try { cpuPowerCounter = new PerformanceCounter("Energy Meter", "Power", "rapl_package0_pkg", true); cpuPowerCounter.NextValue(); }
        catch { cpuPowerCounter = null; }
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += delegate { BeginInvoke((MethodInvoker)Place); };

        ContextMenu menu = new ContextMenu();
        menu.MenuItems.Add("Show / hide", delegate { Visible = !Visible; });
        dockItem = new MenuItem("Dock on taskbar", delegate { dock = !dock; dockItem.Checked = dock; Place(); SaveSettings(); });
        dockItem.Checked = dock;
        menu.MenuItems.Add(dockItem);
        menu.MenuItems.Add("Move to next screen", delegate { NextScreen(); });
        menu.MenuItems.Add("Move to next corner (when not docked)", delegate { corner = (corner + 1) % 4; Place(); SaveSettings(); });
        menu.MenuItems.Add("Open logs folder", delegate { Process.Start("explorer.exe", LogDir()); });
        MenuItem autoItem = null;
        autoItem = new MenuItem("Start with Windows", delegate { SetAutostart(!GetAutostart()); autoItem.Checked = GetAutostart(); });
        autoItem.Checked = GetAutostart();
        menu.MenuItems.Add(autoItem);
        menu.MenuItems.Add("-");
        menu.MenuItems.Add("Exit", delegate { Close(); });
        tray.ContextMenu = menu;
        tray.Icon = LoadAppIcon();
        tray.Text = "PC Monitor";
        tray.Visible = true;

        new Thread(SmiLoop) { IsBackground = true }.Start();
        new Thread(PingLoop) { IsBackground = true }.Start();

        timer.Interval = 1000;
        timer.Tick += delegate { Tick(); };
        timer.Start();
        // the taskbar keeps raising itself; stay above it without stealing focus
        zTimer.Interval = 250;
        zTimer.Tick += delegate { if (Visible) SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); };
        zTimer.Start();
        Place();
    }

    static Font MakeFont(string family, float px)
    {
        Font f = new Font(family, px, GraphicsUnit.Pixel);
        if (!f.Name.StartsWith(family.Split(' ')[0])) { f.Dispose(); f = new Font("Segoe UI Semibold", px, GraphicsUnit.Pixel); }
        return f;
    }

    static GraphicsPath Rounded(Rectangle r, int rad)
    {
        GraphicsPath p = new GraphicsPath(); int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    // ---------- placement ----------
    Screen TargetScreen()
    {
        Screen[] all = Screen.AllScreens;
        if (screenIdx >= 0 && screenIdx < all.Length) return all[screenIdx];
        foreach (Screen s in all) if (!s.Primary) return s;
        return Screen.PrimaryScreen;
    }

    void NextScreen()
    {
        Screen[] all = Screen.AllScreens; Screen cur = TargetScreen(); int i = 0;
        for (int k = 0; k < all.Length; k++) if (all[k].DeviceName == cur.DeviceName) i = k;
        screenIdx = (i + 1) % all.Length;
        Place(); SaveSettings();
    }

    bool FindTaskbar(Screen s, out Rectangle tb)
    {
        Rectangle found = Rectangle.Empty; Rectangle sb = s.Bounds;
        EnumWindows(delegate (IntPtr h, IntPtr l)
        {
            StringBuilder c = new StringBuilder(64); GetClassName(h, c, 64);
            string cn = c.ToString();
            if ((cn == "Shell_TrayWnd" || cn == "Shell_SecondaryTrayWnd") && IsWindowVisible(h))
            {
                RECT r; GetWindowRect(h, out r);
                Rectangle inter = Rectangle.Intersect(Rectangle.FromLTRB(r.L, r.T, r.R, r.B), sb);
                if (inter.Height >= 30 && inter.Width > inter.Height) { found = inter; return false; }
            }
            return true;
        }, IntPtr.Zero);
        tb = found;
        return !found.IsEmpty;
    }

    void Place()
    {
        Screen s = TargetScreen();
        Rectangle tb = Rectangle.Empty;
        Point want;
        docked = dock && FindTaskbar(s, out tb);
        if (docked)
            want = new Point(tb.Left + 6, tb.Top + (tb.Height - H) / 2 + 1);   // free space left of the centered icons
        else
        {
            bg = Color.FromArgb(20, 24, 32);
            Rectangle wa = s.WorkingArea; int m = 8;
            int x = (corner == 1 || corner == 3) ? wa.Right - W - m : wa.Left + m;
            int y = (corner >= 2) ? wa.Bottom - H - m : wa.Top + m;
            want = new Point(x, y);
        }
        if (Location != want) Location = want;
        double op = docked ? 0.99 : 0.92;
        if (Opacity != op) Opacity = op;
    }

    // icon.ico is embedded at build time; pick the frame that matches the tray size (DPI aware)
    static Icon LoadAppIcon()
    {
        try
        {
            using (Stream st = typeof(Overlay).Assembly.GetManifestResourceStream("PCMonitor.icon.ico"))
                if (st != null) return new Icon(st, SystemInformation.SmallIconSize);
        }
        catch { }
        return SystemIcons.Information;
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static string ExePath() { return "\"" + Application.ExecutablePath + "\""; }
    static bool GetAutostart()
    {
        try { using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
              { object v = k == null ? null : k.GetValue("PCMonitor"); return v != null && string.Equals((string)v, ExePath(), StringComparison.OrdinalIgnoreCase); } }
        catch { return false; }
    }
    static void SetAutostart(bool on)
    {
        try { using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
              { if (on) k.SetValue("PCMonitor", ExePath()); else k.DeleteValue("PCMonitor", false); } }
        catch { }
    }

    string SettingsPath() { return Path.Combine(baseDir, "settings.txt"); }
    void LoadSettings()
    {
        try
        {
            string[] p = File.ReadAllText(SettingsPath()).Trim().Split(',');
            screenIdx = int.Parse(p[0]); corner = int.Parse(p[1]) % 4;
            if (p.Length > 2) dock = p[2].Trim() != "0";
        }
        catch { }
    }
    void SaveSettings() { try { File.WriteAllText(SettingsPath(), screenIdx + "," + corner + "," + (dock ? 1 : 0)); } catch { } }

    // ---------- data sources ----------
    void SmiLoop()
    {
        while (!quitting)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("nvidia-smi.exe",
                    "--query-gpu=" + Query + " --format=csv,noheader,nounits -lms 1000");
                psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true;
                smi = Process.Start(psi);
                string l;
                while (!quitting && (l = smi.StandardOutput.ReadLine()) != null)
                {
                    string[] f = l.Split(',');
                    if (f.Length < 9) continue;
                    for (int i = 0; i < f.Length; i++) f[i] = f[i].Trim();
                    lock (gpuLock) { gpu = f; gpuTime = DateTime.Now; }
                }
            }
            catch { }
            if (!quitting) Thread.Sleep(3000);
        }
    }

    void PingLoop()
    {
        using (Ping p = new Ping())
            while (!quitting)
            {
                DateTime t0 = DateTime.Now;
                try
                {
                    PingReply r = p.Send("1.1.1.1", 1000);
                    pingMs = r.Status == IPStatus.Success ? (int)r.RoundtripTime : -1;
                }
                catch { pingMs = -1; }
                int left = 2000 - (int)(DateTime.Now - t0).TotalMilliseconds;
                if (left > 0) Thread.Sleep(left);
            }
    }

    void RefreshNics()
    {
        List<NetworkInterface> l = new List<NetworkInterface>();
        try
        {
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                if (VirtualNic.IsMatch(n.Description) || VirtualNic.IsMatch(n.Name)) continue;
                bool gw = false;
                foreach (GatewayIPAddressInformation g in n.GetIPProperties().GatewayAddresses)
                    if (g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)) gw = true;
                if (gw) l.Add(n);
            }
        }
        catch { }
        nics = l.ToArray();
        lastRx = -1; // counters may differ after a change
    }

    void ReadNet()
    {
        if (nicRefresh-- <= 0) { RefreshNics(); nicRefresh = 15; }
        long rx = 0, tx = 0;
        try { foreach (NetworkInterface n in nics) { IPInterfaceStatistics st = n.GetIPStatistics(); rx += st.BytesReceived; tx += st.BytesSent; } }
        catch { nicRefresh = 0; }
        DateTime now = DateTime.Now;
        if (lastRx >= 0 && rx >= lastRx && tx >= lastTx)
        {
            double dt = (now - lastNetT).TotalSeconds;
            if (dt > 0.2) { vDown = (rx - lastRx) / dt; vUp = (tx - lastTx) / dt; }
        }
        else { vDown = double.NaN; vUp = double.NaN; }
        lastRx = rx; lastTx = tx; lastNetT = now;
    }

    static double Num(string s) { double v; return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : double.NaN; }
    static string N0(double v) { return double.IsNaN(v) ? "" : v.ToString("0", CultureInfo.InvariantCulture); }
    static string N1(double v) { return double.IsNaN(v) ? "" : v.ToString("0.0", CultureInfo.InvariantCulture); }
    static string Rate(double bps)
    {
        if (double.IsNaN(bps)) return "-";
        if (bps >= 1048576) return (bps / 1048576).ToString(bps >= 10485760 ? "0" : "0.0", CultureInfo.InvariantCulture) + "M";
        return (bps / 1024).ToString("0", CultureInfo.InvariantCulture) + "K";
    }

    void Tick()
    {
        long idle, kernel, user;
        GetSystemTimes(out idle, out kernel, out user);
        long total = (kernel - lastKernel) + (user - lastUser);
        vCpu = total > 0 ? 100.0 * (total - (idle - lastIdle)) / total : 0;
        lastIdle = idle; lastKernel = kernel; lastUser = user;

        MEMSTATUS ms = new MEMSTATUS(); GlobalMemoryStatusEx(ms);
        vRamUsed = (ms.total - ms.avail) / 1073741824.0; vRamTot = ms.total / 1073741824.0;

        string[] g; DateTime gt;
        lock (gpuLock) { g = gpu; gt = gpuTime; }
        bool fresh = g != null && (DateTime.Now - gt).TotalSeconds < 5;
        double pw = double.NaN, pl = double.NaN, clk = double.NaN, vu = double.NaN, vt = double.NaN, fan = double.NaN;
        vTemp = double.NaN; vGpuUtil = double.NaN; vThr = 0;
        if (fresh)
        {
            vTemp = Num(g[0]); vGpuUtil = Num(g[1]); pw = Num(g[2]); pl = Num(g[3]); clk = Num(g[4]);
            vu = Num(g[5]); vt = Num(g[6]); fan = Num(g[7]);
            string t = g[8].StartsWith("0x") ? g[8].Substring(2) : g[8];
            ulong.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vThr);
        }

        double cpuW = double.NaN;
        try { if (cpuPowerCounter != null) cpuW = cpuPowerCounter.NextValue() / 1000.0; } catch { }
        vTotalW = (!double.IsNaN(pw) && !double.IsNaN(cpuW)) ? pw + cpuW + OtherWatts : double.NaN;

        ReadNet();
        int ping = pingMs;

        Log(string.Join(",", new string[] {
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), N0(vTemp), N0(vGpuUtil), N1(pw), N0(pl), N0(clk),
            N0(vu), N0(vt), N0(fan), "0x" + vThr.ToString("X"), N0(vCpu), N1(vRamUsed), N1(cpuW), N0(vTotalW),
            N0(double.IsNaN(vTotalW) ? double.NaN : vTotalW / PsuEfficiency),
            double.IsNaN(vDown) ? "" : N0(vDown / 1024), double.IsNaN(vUp) ? "" : N0(vUp / 1024),
            ping >= 0 ? ping.ToString() : (ping == -1 ? "timeout" : ""), ForegroundExe() }));

        if (Visible) { Place(); SampleTaskbarColour(); Invalidate(); }
    }

    // ---------- drawing ----------
    static readonly Color Muted = Color.FromArgb(160, 168, 180);

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics gr = e.Graphics;
        gr.SmoothingMode = SmoothingMode.AntiAlias;
        gr.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        gr.Clear(bg);

        bool throttling = (vThr & 0x40) != 0 || (vThr & 0x20) != 0 || (vThr & 0x80) != 0 || (vThr & 0x8) != 0;
        double ramFrac = vRamTot > 0 ? vRamUsed / vRamTot : 0;
        int p = pingMs;

        // traffic light: green = good, yellow = medium, red = bad
        Color gpuC = throttling ? Bad : Level(vTemp, 70, 83);
        Color cpuC = Level(vCpu, 70, 90);
        Color pwrC = Level(vTotalW, 350, 450);
        Color ramC = Level(ramFrac * 100, 70, 90);
        Color pingC = p == -1 ? Bad : p < 0 ? Muted : Level(p, 60, 120);

        int x = Gap;
        Item(gr, x, CW[0], double.IsNaN(vTemp) ? "--" : N0(vTemp) + "\u00b0C", gpuC, throttling ? "THROTTLE" : "GPU",
             double.IsNaN(vGpuUtil) ? -1 : vGpuUtil / 100, gpuC); x += CW[0] + Gap;
        Item(gr, x, CW[1], N0(vCpu) + "%", cpuC, "CPU", vCpu / 100, cpuC); x += CW[1] + Gap;
        Item(gr, x, CW[2], double.IsNaN(vTotalW) ? "--" : N0(vTotalW) + "W", pwrC, "POWER",
             double.IsNaN(vTotalW) ? -1 : vTotalW / 500, pwrC); x += CW[2] + Gap;
        Item(gr, x, CW[3], N1(vRamUsed) + "G", ramC, "RAM", ramFrac, ramC); x += CW[3] + Gap;
        NetItem(gr, x, CW[4]); x += CW[4] + Gap;
        Item(gr, x, CW[5], p >= 0 ? p + "ms" : (p == -1 ? "LOST" : "--"), pingC, "PING", -1, pingC);
    }

    // value below mid = green, mid..bad = yellow, at/above bad = red; unknown = grey
    static Color Level(double v, double mid, double bad)
    {
        if (double.IsNaN(v)) return Muted;
        return v >= bad ? Bad : v >= mid ? Warn : Good;
    }

    float ItemTop() { return (H - (fVal.Height + fLbl.Height - 2)) / 2f - 1; }

    // clock-style: value on top, coloured label underneath, thin coloured load bar at the bottom
    void Item(Graphics gr, int x, int w, string value, Color valCol, string label, double frac, Color barCol)
    {
        SizeF vs = gr.MeasureString(value, fVal, PointF.Empty, StringFormat.GenericTypographic);
        SizeF ls = gr.MeasureString(label, fLbl, PointF.Empty, StringFormat.GenericTypographic);
        float top = ItemTop();
        using (SolidBrush vb = new SolidBrush(valCol))
            gr.DrawString(value, fVal, vb, x + (w - vs.Width) / 2f, top, StringFormat.GenericTypographic);
        using (SolidBrush lb = new SolidBrush(label == "THROTTLE" ? Bad : Muted))
            gr.DrawString(label, fLbl, lb, x + (w - ls.Width) / 2f, top + fVal.Height - 1, StringFormat.GenericTypographic);
        if (frac >= 0) Bar(gr, x, w, frac, barCol);
    }

    void Bar(Graphics gr, int x, int w, double frac, Color fc)
    {
        frac = Math.Max(0, Math.Min(1, frac));
        int bx = x + 4, bw = w - 8, by = H - 3;
        Color track = Color.FromArgb(Math.Min(255, bg.R + 22), Math.Min(255, bg.G + 22), Math.Min(255, bg.B + 22));
        using (SolidBrush t = new SolidBrush(track)) gr.FillRectangle(t, bx, by, bw, 2);
        using (SolidBrush f = new SolidBrush(fc)) gr.FillRectangle(f, bx, by, Math.Max(1, (int)(bw * frac)), 2);
    }

    // NETWORK: green download, blue upload, green label
    void NetItem(Graphics gr, int x, int w)
    {
        string down = "\u2193" + Rate(vDown), up = "\u2191" + Rate(vUp), sep = "  ";
        SizeF ds = gr.MeasureString(down, fMid, PointF.Empty, StringFormat.GenericTypographic);
        SizeF ss = new SizeF(9, 0); // typographic measuring drops spaces, so use a fixed gap
        SizeF us = gr.MeasureString(up, fMid, PointF.Empty, StringFormat.GenericTypographic);
        float top = ItemTop() + (fVal.Height - fMid.Height) / 2f;
        float sx = x + (w - (ds.Width + ss.Width + us.Width)) / 2f;
        using (SolidBrush g = new SolidBrush(Txt)) gr.DrawString(down, fMid, g, sx, top, StringFormat.GenericTypographic);
        using (SolidBrush b = new SolidBrush(Txt)) gr.DrawString(up, fMid, b, sx + ds.Width + ss.Width, top, StringFormat.GenericTypographic);
        SizeF ls = gr.MeasureString("NETWORK", fLbl, PointF.Empty, StringFormat.GenericTypographic);
        using (SolidBrush lb = new SolidBrush(Muted))
            gr.DrawString("NETWORK", fLbl, lb, x + (w - ls.Width) / 2f, ItemTop() + fVal.Height - 1, StringFormat.GenericTypographic);
    }

    // ---------- logging ----------
    static string ForegroundExe()
    {
        try
        {
            uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid);
            return Process.GetProcessById((int)pid).ProcessName.Replace(",", " ");
        }
        catch { return ""; }
    }

    string LogDir() { string d = Path.Combine(baseDir, "logs"); Directory.CreateDirectory(d); return d; }

    const string Header = "time,gpu_temp_c,gpu_util_pct,gpu_power_w,gpu_power_limit_w,gpu_clock_mhz,vram_used_mb,vram_total_mb,gpu_fan_pct,throttle_reasons,cpu_pct,ram_used_gb,cpu_power_w,est_pc_power_w,est_wall_power_w,net_down_kbs,net_up_kbs,ping_ms,foreground_app";

    void Log(string line)
    {
        try
        {
            string day = DateTime.Now.ToString("yyyy-MM-dd");
            if (log == null || day != logDay)
            {
                if (log != null) log.Dispose();
                string path = Path.Combine(LogDir(), day + ".csv");
                try
                {
                    if (File.Exists(path))
                    {
                        string head;
                        using (StreamReader r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                            head = r.ReadLine() ?? "";
                        if (head != Header)
                        {
                            // older column layout: keep it under another name
                            string old = Path.Combine(LogDir(), day + "-old.csv"); int n = 2;
                            while (File.Exists(old)) old = Path.Combine(LogDir(), day + "-old" + (n++) + ".csv");
                            File.Move(path, old);
                        }
                    }
                }
                catch { }
                bool isNew = !File.Exists(path);
                log = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read));
                log.AutoFlush = true; // every line hits the disk -> survives a hard freeze
                if (isNew) log.WriteLine(Header);
                else log.WriteLine("# --- monitor started (a gap before this line = PC froze or was off) ---");
                logDay = day;
            }
            log.WriteLine(line);
        }
        catch { }
    }

    void CleanOldLogs()
    {
        try
        {
            foreach (string f in Directory.GetFiles(LogDir(), "*.csv"))
                if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-14)) File.Delete(f);
        }
        catch { }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        quitting = true;
        timer.Stop(); zTimer.Stop();
        tray.Visible = false;
        try { if (smi != null && !smi.HasExited) smi.Kill(); } catch { }
        if (log != null) log.Dispose();
        base.OnFormClosed(e);
    }

    [STAThread]
    static void Main()
    {
        // exact pixel placement on every monitor
        try { if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetProcessDPIAware(); } catch { try { SetProcessDPIAware(); } catch { } }
        bool first;
        using (new Mutex(true, "PCMonitorOverlaySingleInstance", out first))
        {
            if (!first) return;
            Application.EnableVisualStyles();
            Application.Run(new Overlay());
        }
    }
}
