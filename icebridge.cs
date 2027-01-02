//-----------------------------------------------------------------------------
// Copyright (C) 2027 Iceman
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// See LICENSE for the text of the license.
//-----------------------------------------------------------------------------
// IceBridge: small admin front end for usbipd-win (bind / unbind / attach / detach / recycle).
// Builds with the C# 5 compiler that ships with Windows (.NET Framework 4.x), see build.sh.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("IceBridge")]
[assembly: AssemblyProduct("IceBridge")]
// the version of IceBridge, shown as v1.0.0. The fourth number stays 0
[assembly: AssemblyVersion("1.0.0.0")]

namespace IceBridge {

    // One entry of `usbipd state`. Property names match the JSON.
    public class Dev {
        public string BusId { get; set; }
        public string ClientIPAddress { get; set; }
        public string Description { get; set; }
        public string InstanceId { get; set; }
        public bool IsForced { get; set; }
        public string PersistedGuid { get; set; }
        public string StubInstanceId { get; set; }

        // USB product string the device itself reports, "" if Windows has none
        public string Product = "";

        // serial port: tty name under /dev in WSL while attached, else the Windows COM port
        public string Port = "";

        static readonly Regex ComRx = new Regex(@"\s*\((COM\d+)\)");

        public string ComPort {
            get {
                Match m = ComRx.Match(Description ?? "");
                return m.Success ? m.Groups[1].Value : "";
            }
        }

        // product string first, then what Windows calls the device; the port has its own column
        public string Label {
            get {
                string p = (Product ?? "").Trim();
                string d = ComRx.Replace(Description ?? "", "").Trim();
                if (p.Length == 0 || d.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0) return d;
                return p + " - " + d;
            }
        }

        public bool Connected { get { return !string.IsNullOrEmpty(BusId); } }
        public bool Bound { get { return !string.IsNullOrEmpty(PersistedGuid); } }
        public bool Attached { get { return !string.IsNullOrEmpty(ClientIPAddress); } }

        public string VidPid {
            get {
                Match m = Regex.Match(InstanceId ?? "", "VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
                if (!m.Success) return "";
                return (m.Groups[1].Value + ":" + m.Groups[2].Value).ToLowerInvariant();
            }
        }

        public string State {
            get {
                if (!Connected) return "not connected";
                if (Attached) return "attached";
                if (Bound) return IsForced ? "shared, forced" : "shared";
                return "not shared";
            }
        }

        public override string ToString() {
            return string.Format("{0,-5} {1}  {2}  {3}  [{4}]", Connected ? BusId : "-", VidPid, Label, Port.Length > 0 ? Port : "-", State);
        }
    }

    // Reads DEVPKEY_Device_BusReportedDeviceDesc, the same property pm3 --list shows.
    public static class UsbNames {
        [StructLayout(LayoutKind.Sequential)]
        struct DEVPROPKEY {
            public Guid fmtid;
            public uint pid;
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_DevNode_PropertyW(uint devInst, ref DEVPROPKEY key, out uint type, byte[] buffer, ref uint size, uint flags);

        const uint CM_LOCATE_DEVNODE_PHANTOM = 1;
        const uint DEVPROP_TYPE_STRING = 0x12;

        static readonly Dictionary<string, string> cache = new Dictionary<string, string>();

        public static string Product(Dev d) {
            string key = d.InstanceId ?? "";
            lock (cache) {
                string hit;
                if (cache.TryGetValue(key, out hit)) return hit;
            }
            string name = Read(d.InstanceId);
            if (name.Length == 0) name = Read(d.StubInstanceId);
            // only hits are kept, a device may get its name later
            if (name.Length > 0) lock (cache) cache[key] = name;
            return name;
        }

        static string Read(string instanceId) {
            if (string.IsNullOrEmpty(instanceId)) return "";
            try {
                uint node;
                if (CM_Locate_DevNodeW(out node, instanceId, CM_LOCATE_DEVNODE_PHANTOM) != 0) return "";
                DEVPROPKEY key = new DEVPROPKEY();
                key.fmtid = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2");
                key.pid = 4;
                byte[] buf = new byte[1024];
                uint size = (uint)buf.Length;
                uint type;
                if (CM_Get_DevNode_PropertyW(node, ref key, out type, buf, ref size, 0) != 0 || type != DEVPROP_TYPE_STRING) return "";
                string name = Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0').Trim();
                // capital initial, like the Windows device names
                if (name.Length > 0 && char.IsLower(name[0])) name = char.ToUpperInvariant(name[0]) + name.Substring(1);
                return name;
            } catch {
                return "";
            }
        }
    }

    public class StateDoc {
        public List<Dev> Devices { get; set; }
    }

    // auto mode bookkeeping per device
    public class AutoState {
        public int Fails;
        public bool WslWarned;
        public DateTime Next = DateTime.MinValue;
    }

    // what a running WSL 2 distribution sees
    public class WslView {
        // VID:PID -> number of USB devices
        public Dictionary<string, int> Counts = new Dictionary<string, int>();
        // usbipd bus id -> tty names under /dev, "ttyACM0"
        public Dictionary<string, string> Ports = new Dictionary<string, string>();
    }

    public class RunResult {
        public int Code;
        public string Out = "";
        public string Err = "";
    }

    public class MainForm : Form {
        const string AnyDistro = "(default distro)";

        // log colours
        static readonly Color ColBack = Color.FromArgb(0x1E, 0x1E, 0x1E);
        static readonly Color ColText = Color.FromArgb(0xD4, 0xD4, 0xD4);
        static readonly Color ColTime = Color.FromArgb(0x80, 0x80, 0x80);
        static readonly Color ColInfo = Color.FromArgb(0x9A, 0x9A, 0x9A);
        static readonly Color ColCmd = Color.FromArgb(0x6C, 0xB6, 0xFF);
        static readonly Color ColAuto = Color.FromArgb(0x4E, 0xC9, 0xB0);
        static readonly Color ColOk = Color.FromArgb(0x7E, 0xD3, 0x7E);
        static readonly Color ColWarn = Color.FromArgb(0xE5, 0xC0, 0x7B);
        static readonly Color ColErr = Color.FromArgb(0xF4, 0x6A, 0x6A);

        // window, buttons
        static readonly Color ColForm = Color.FromArgb(0x2B, 0x2B, 0x2D);
        static readonly Color ColBtn = Color.FromArgb(0x3C, 0x3C, 0x40);
        static readonly Color ColBtnHot = Color.FromArgb(0x4A, 0x4A, 0x50);
        static readonly Color ColBtnBorder = Color.FromArgb(0x5A, 0x5A, 0x60);
        static readonly Color ColAccent = Color.FromArgb(0x0E, 0x63, 0x9C);
        static readonly Color ColAccentHot = Color.FromArgb(0x17, 0x7A, 0xBD);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, ref HeaderHit lParam);

        // HDHITTESTINFO
        [StructLayout(LayoutKind.Sequential)]
        struct HeaderHit {
            public int X, Y, Flags, Item;
        }

        // dark title bar, 20 on current Windows, 19 on early Windows 10 builds
        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            try {
                int on = 1;
                if (DwmSetWindowAttribute(Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(Handle, 19, ref on, 4);
            } catch { }
        }

        // WM_DEVICECHANGE with DBT_DEVNODES_CHANGED: Windows added or removed a device.
        // One plug sends a burst, devTimer waits until it is over
        protected override void WndProc(ref Message m) {
            base.WndProc(ref m);
            if (m.Msg == 0x0219 && m.WParam.ToInt64() == 0x0007 && timer.Enabled) {
                devTimer.Stop();
                devTimer.Start();
            }
        }

        static System.Drawing.Drawing2D.GraphicsPath RoundPath(RectangleF r, float d) {
            System.Drawing.Drawing2D.GraphicsPath path = new System.Drawing.Drawing2D.GraphicsPath();
            d = Math.Max(1F, Math.Min(d, Math.Min(r.Width, r.Height)));
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        // group box: rounded frame with the title set into the top edge
        public class DarkGroup : Panel {
            public string Title = "";
            public float Unit = 1F;

            public DarkGroup() {
                DoubleBuffered = true;
                ResizeRedraw = true;
            }

            protected override void OnPaint(PaintEventArgs e) {
                Graphics g = e.Graphics;
                g.Clear(BackColor);
                Size ts = TextRenderer.MeasureText(Title, Font);
                float top = ts.Height / 2F;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (System.Drawing.Drawing2D.GraphicsPath path = RoundPath(new RectangleF(0.5F, top, Width - 1F, Height - top - 1F), 10F * Unit))
                using (Pen pen = new Pen(ColBtnBorder)) g.DrawPath(pen, path);
                int tx = (int)(10 * Unit);
                using (SolidBrush b = new SolidBrush(BackColor)) g.FillRectangle(b, tx - 2 * Unit, 0, ts.Width + 4 * Unit, ts.Height);
                TextRenderer.DrawText(g, Title, Font, new Point(tx, 0), ColInfo);
            }
        }

        DarkGroup NewGroup(string title) {
            DarkGroup gb = new DarkGroup();
            gb.Title = title;
            gb.Unit = scale;
            gb.BackColor = ColForm;
            gb.Font = Font;
            gb.Padding = new Padding(Px(10), Px(24), Px(10), Px(10));
            gb.Margin = new Padding(0, 0, Px(8), Px(6));
            return gb;
        }

        // body filling the group; the row above it holds an optional control left and a button right
        Control WithHeader(Control body, Control left, Control button) {
            TableLayoutPanel t = new TableLayoutPanel();
            t.Dock = DockStyle.Fill;
            t.Margin = new Padding(0);
            t.ColumnCount = 2;
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.RowCount = 2;
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            if (left != null) {
                left.Anchor = AnchorStyles.Left;
                t.Controls.Add(left, 0, 0);
            }
            button.Anchor = AnchorStyles.Right;
            t.Controls.Add(button, 1, 0);
            body.Dock = DockStyle.Fill;
            body.Margin = new Padding(0);
            t.Controls.Add(body, 0, 1);
            t.SetColumnSpan(body, 2);
            return t;
        }

        // width the right side needs for its widest group in the 2 column layout
        int RightMinWidth() {
            int two = 2 * btnBind.Width + Px(6) + grpActions.Padding.Horizontal;
            return Math.Max(two, grpOptions.Width) + Px(12);
        }

        // a shrinking window must not squeeze the right side below what its groups need
        void KeepRightSide() {
            int max = split.Width - split.SplitterWidth - RightMinWidth();
            if (max < split.Panel1MinSize || split.SplitterDistance <= max) return;
            try { split.SplitterDistance = max; } catch { }
        }

        // smallest window that still shows every group whole, and the log with its header and a few lines
        void FitMinSize() {
            if (IsDisposed || WindowState != FormWindowState.Normal) return;
            int minW = (Width - split.Width) + split.Panel1MinSize + split.SplitterWidth + RightMinWidth();
            int minH = (Height - split.Panel2.ClientSize.Height) + topFlowPanel.Height + Px(170);
            if (MinimumSize.Width != minW || MinimumSize.Height != minH) MinimumSize = new Size(minW, minH);
        }

        // 3 columns of buttons when the options still fit next to them, else 2
        void LayoutActions() {
            if (actionPanel == null) return;
            int bw = btnBind.Width, bh = btnBind.Height, gap = Px(6);
            int pad = grpActions.Padding.Horizontal + grpActions.Margin.Horizontal;
            int need3 = 3 * bw + 2 * gap + pad + grpOptions.Width + grpOptions.Margin.Horizontal + Px(4);
            int cols = split.Panel2.ClientSize.Width >= need3 ? 3 : 2;
            if (IsHandleCreated) BeginInvoke((MethodInvoker)FitMinSize);
            if (cols == actionCols) return;
            actionCols = cols;
            DarkButton[][] grid = cols == 3
                ? new DarkButton[][] { new DarkButton[] { btnBind, btnUnbind }, new DarkButton[] { btnAttach, btnDetach, btnReattach }, new DarkButton[] { btnFree, btnRecycle } }
                : new DarkButton[][] { new DarkButton[] { btnBind, btnUnbind, btnFree, btnRecycle }, new DarkButton[] { btnAttach, btnDetach, btnReattach } };
            int rows = 0;
            actionPanel.SuspendLayout();
            for (int c = 0; c < grid.Length; c++) {
                rows = Math.Max(rows, grid[c].Length);
                for (int r = 0; r < grid[c].Length; r++) grid[c][r].Location = new Point(c * (bw + gap), r * (bh + gap));
            }
            actionPanel.Size = new Size(cols * bw + (cols - 1) * gap, rows * bh + (rows - 1) * gap);
            actionPanel.ResumeLayout();
        }

        // rounded, flat button with hover / pressed / disabled looks
        public class DarkButton : Button {
            public Color Fill = ColBtn;
            public Color FillHot = ColBtnHot;
            public Color Border = ColBtnBorder;
            public int Radius = 5;
            bool hot, down;

            public DarkButton() {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            }

            protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { hot = false; down = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
            protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
            protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

            protected override void OnPaint(PaintEventArgs e) {
                Graphics g = e.Graphics;
                g.Clear(Parent != null ? Parent.BackColor : ColForm);
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Color fill = !Enabled ? ColForm : down ? Border : hot ? FillHot : Fill;
                Color edge = !Enabled ? ColBtn : (Focused && Fill == ColBtn) ? ColAccentHot : Border;
                using (System.Drawing.Drawing2D.GraphicsPath path = RoundPath(new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F), Radius * 2F)) {
                    using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, path);
                    using (Pen pen = new Pen(edge)) g.DrawPath(pen, path);
                }
                TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? ForeColor : ColBtnBorder,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }
        }

        // dark scrollbars and drop-down for a native control
        static void DarkTheme(Control c, string theme) {
            c.HandleCreated += delegate { try { SetWindowTheme(c.Handle, theme, null); } catch { } };
        }

        // device list colours
        static readonly Color ColRowAlt = Color.FromArgb(0x25, 0x25, 0x26);
        static readonly Color ColSel = Color.FromArgb(0x09, 0x47, 0x71);
        static readonly Color ColHead = Color.FromArgb(0x33, 0x33, 0x37);

        ListView lvDev = new ListView();
        HeaderHook headerHook;
        SplitContainer split = new SplitContainer();
        ComboBox cmbDistro = new ComboBox();
        DarkButton btnRefresh = new DarkButton();
        DarkButton btnBind = new DarkButton();
        DarkButton btnUnbind = new DarkButton();
        DarkButton btnAttach = new DarkButton();
        DarkButton btnDetach = new DarkButton();
        DarkButton btnFree = new DarkButton();
        DarkButton btnReattach = new DarkButton();
        DarkButton btnRecycle = new DarkButton();
        DarkButton btnShortcut = new DarkButton();
        DarkButton btnClear = new DarkButton();
        CheckBox chkForce = new CheckBox();
        CheckBox chkAuto = new CheckBox();
        CheckBox chkShowDisc = new CheckBox();
        CheckBox chkWrap = new CheckBox();
        CheckBox chkTime = new CheckBox();
        HoverMenu devMenu = new HoverMenu();
        ToolStripMenuItem menuAuto = new ToolStripMenuItem();
        RichTextBox txtLog = new RichTextBox();
        ToolTip tip = new ToolTip();
        System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer devTimer = new System.Windows.Forms.Timer();

        string usbipd;
        List<Dev> devs = new List<Dev>();
        List<Dev> shown = new List<Dev>();
        string shownText = "";
        string selectedKey = "";
        string savedDistro = "";
        DarkGroup grpActions, grpOptions;
        Panel actionPanel;
        FlowLayoutPanel topFlowPanel;
        int actionCols;
        string savedWindow = "";
        int savedSplit;
        float scale = 1F;
        bool busy, refreshing, stateFailed, loading;
        // the -test build shares the settings file, it must never act on devices by itself
        static readonly bool testBuild = Path.GetFileNameWithoutExtension(Application.ExecutablePath).EndsWith("-test");

        HashSet<string> autoSet = new HashSet<string>();
        Dictionary<string, AutoState> autoState = new Dictionary<string, AutoState>();
        Dictionary<string, int> wslMissing = new Dictionary<string, int>();
        DateTime nextHealth = DateTime.MinValue;
        WslView wslView;
        DateTime wslViewTime = DateTime.MinValue, healthSeen = DateTime.MinValue;
        DateTime nextWslView = DateTime.MinValue, attachedChanged = DateTime.MinValue;
        string lastAttached = "";

        public static readonly string AppVersion = "v" + Assembly.GetExecutingAssembly().GetName().Version.ToString(3);

        public MainForm() {
            Text = "IceBridge " + AppVersion;
            Font = SystemFonts.MessageBoxFont;
            BackColor = ColForm;
            ForeColor = ColText;
            // fonts follow the DPI by themselves, pixel sizes are scaled here
            AutoScaleMode = AutoScaleMode.None;
            using (Graphics g = CreateGraphics()) scale = g.DpiX / 96F;
            ClientSize = new Size(Px(1340), Px(600));
            MinimumSize = new Size(Px(560), Px(300));
            StartPosition = FormStartPosition.CenterScreen;
            try {
                using (Stream st = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.ico")) Icon = new Icon(st);
            } catch { }

            // left: device list
            lvDev.View = View.Details;
            lvDev.FullRowSelect = true;
            lvDev.MultiSelect = false;
            lvDev.HideSelection = false;
            lvDev.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lvDev.Dock = DockStyle.Fill;
            lvDev.Columns.Add("Bus", Px(42));
            lvDev.Columns.Add("Auto", Px(42));
            lvDev.Columns.Add("VID:PID", Px(80));
            lvDev.Columns.Add("Device", Px(200));
            lvDev.Columns.Add("Port", Px(76));
            lvDev.Columns.Add("State", Px(98));
            lvDev.BackColor = ColBack;
            lvDev.ForeColor = ColText;
            lvDev.BorderStyle = BorderStyle.FixedSingle;
            lvDev.OwnerDraw = true;
            lvDev.DrawColumnHeader += DrawListHeader;
            lvDev.DrawSubItem += DrawListCell;
            // owner drawn lists flicker without this
            try {
                typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(lvDev, true, null);
            } catch { }
            lvDev.SelectedIndexChanged += delegate { OnSelectionChanged(true); };
            lvDev.Resize += delegate { FitColumns(); };
            headerHook = new HeaderHook(this);
            // LVM_GETHEADER
            lvDev.HandleCreated += delegate { headerHook.AssignHandle(SendMessage(lvDev.Handle, 0x101F, IntPtr.Zero, IntPtr.Zero)); };
            SetupButton(btnRefresh, "\uE72C", "Refresh\nRead the device list again now.\nIt also refreshes by itself every 2 seconds.");
            btnRefresh.Click += async delegate { await RefreshAsync(true); };

            // row 1: actions
            Panel actions = new Panel();
            SetupButton(btnBind, "Bind", "Bind\nShare the device, so WSL is allowed to use it.\nWindows keeps using it until it is attached.\nusbipd bind");
            SetupButton(btnUnbind, "Unbind", "Unbind\nStop sharing the device. It goes back to Windows.\nusbipd unbind");
            SetupButton(btnAttach, "Attach", "Attach\nConnect the device to WSL. Binds it first if needed.\nWindows cannot use the device while it is attached.\nusbipd attach --wsl");
            SetupButton(btnDetach, "Detach", "Detach\nDisconnect the device from WSL.\nIt stays shared, so it can be attached again quickly.\nusbipd detach");
            SetupButton(btnFree, "Free", "Free\nDetach and unbind in one step.\nThe device is fully back with Windows.\nusbipd detach, unbind");
            SetupButton(btnReattach, "Reattach", "Reattach\nDetach, then attach again.\nThe quick fix for a device that stopped answering in WSL.\nusbipd detach, attach --wsl");
            SetupButton(btnRecycle, "Recycle", "Recycle\nThe full cycle, for a port that hangs and that Reattach does not fix.\nusbipd unbind, bind, attach --wsl");
            btnBind.Click += async delegate { await DoBind(); };
            btnUnbind.Click += async delegate { await DoUnbind(); };
            btnAttach.Click += async delegate { await DoAttach(); };
            btnDetach.Click += async delegate { await DoDetach(); };
            btnFree.Click += async delegate { await DoFree(); };
            btnReattach.Click += async delegate { await DoReattach(); };
            btnRecycle.Click += async delegate { await DoRecycle(); };
            HoverHelp(actions);
            // fixed size buttons, LayoutActions puts them in 2 or 3 columns
            foreach (DarkButton b in new DarkButton[] { btnBind, btnUnbind, btnAttach, btnDetach, btnFree, btnReattach, btnRecycle }) {
                b.AutoSize = false;
                b.Size = new Size(Px(100), Px(30));
                b.Margin = Padding.Empty;
                actions.Controls.Add(b);
            }
            btnRefresh.Font = new Font("Segoe MDL2 Assets", 10F);
            btnRefresh.AutoSize = false;
            btnRefresh.Size = new Size(Px(34), Px(28));
            btnRefresh.Margin = new Padding(0, 0, 0, Px(6));

            // row 2: options
            SetupCheck(chkAuto, "Auto keep attached", "Auto keep attached\nAttach the selected device whenever it shows up unattached,\nfor example after a flash or a reboot, and recycle its port when it hangs.\nRemembered per VID:PID. Detach, Unbind and Free switch it off.");
            SetupCheck(chkForce, "Force bind", "Force bind\nBind with --force. Needed when a Windows driver or USB filter\nwill not let go of the device.\nIceBridge also does this by itself when usbipd says it is required.");
            SetupCheck(chkShowDisc, "Show unplugged", "Show unplugged\nAlso list devices that are shared but not plugged in,\nso an old share can be removed with Unbind.");
            chkAuto.CheckedChanged += delegate { OnAutoChanged(); };
            SetupDeviceMenu();
            chkForce.CheckedChanged += delegate { if (!loading) SaveSettings(); };
            SetupCheck(chkWrap, "Wrap text", "Wrap text\nBreak long log lines at the window edge\ninstead of scrolling sideways.");
            chkWrap.CheckedChanged += delegate {
                txtLog.WordWrap = chkWrap.Checked;
                txtLog.Select(txtLog.TextLength, 0);
                txtLog.ScrollToCaret();
                if (!loading) SaveSettings();
            };
            chkShowDisc.CheckedChanged += delegate { if (!loading) { SaveSettings(); UpdateCombo(); UpdateButtons(); } };
            cmbDistro.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbDistro.FlatStyle = FlatStyle.Standard;
            cmbDistro.BackColor = ColBtn;
            cmbDistro.ForeColor = ColText;
            DarkTheme(cmbDistro, "DarkMode_CFD");
            DarkTheme(lvDev, "DarkMode_Explorer");
            DarkTheme(txtLog, "DarkMode_Explorer");
            cmbDistro.Width = Px(150);
            cmbDistro.Margin = new Padding(0, Px(3), 0, Px(3));
            cmbDistro.Anchor = AnchorStyles.Left;
            cmbDistro.Items.Add(AnyDistro);
            cmbDistro.SelectedIndex = 0;
            cmbDistro.SelectedIndexChanged += delegate { if (!loading) SaveSettings(); };
            tip.SetToolTip(cmbDistro, "WSL distribution\nThe distribution used to attach.\nAn attached device shows up in every WSL 2 distribution.");
            SetupButton(btnShortcut, "Desktop shortcut", "Desktop shortcut\nPut a shortcut to IceBridge on the desktop.");
            btnShortcut.Click += delegate { CreateDesktopShortcut(); };
            SetupButton(btnClear, "Clear log", "Clear log\nEmpty the log below.");
            btnClear.Click += delegate { logLines.Clear(); txtLog.Clear(); };
            // options: check boxes in a column, then the distro and the shortcut
            TableLayoutPanel opts = new TableLayoutPanel();
            opts.AutoSize = true;
            opts.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            opts.ColumnCount = 2;
            opts.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            opts.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            opts.RowCount = 4;
            for (int i = 0; i < 4; i++) opts.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            CheckBox[] checks = new CheckBox[] { chkAuto, chkForce };
            for (int i = 0; i < checks.Length; i++) {
                checks[i].Margin = new Padding(0, Px(1), 0, Px(1));
                opts.Controls.Add(checks[i], 0, i);
                opts.SetColumnSpan(checks[i], 2);
            }
            Label lblDistro = new Label();
            lblDistro.Text = "WSL distro";
            lblDistro.AutoSize = true;
            lblDistro.ForeColor = ColText;
            lblDistro.Anchor = AnchorStyles.Left;
            lblDistro.Margin = new Padding(0, 0, Px(8), 0);
            opts.Controls.Add(lblDistro, 0, 2);
            opts.Controls.Add(cmbDistro, 1, 2);
            btnShortcut.Margin = new Padding(0, Px(4), 0, 0);
            opts.Controls.Add(btnShortcut, 0, 3);
            opts.SetColumnSpan(btnShortcut, 2);

            // row 3: log
            txtLog.ReadOnly = true;
            txtLog.WordWrap = false;
            txtLog.DetectUrls = false;
            txtLog.HideSelection = false;
            txtLog.BorderStyle = BorderStyle.None;
            txtLog.Font = new Font("Consolas", 9.75F);
            txtLog.BackColor = ColBack;
            txtLog.ForeColor = ColText;
            txtLog.Dock = DockStyle.Fill;

            // right: buttons, options, log
            tip.OwnerDraw = true;
            tip.InitialDelay = 350;
            tip.ReshowDelay = 100;
            tip.AutoPopDelay = 30000;
            tip.Popup += TipPopup;
            tip.Draw += TipDraw;

            // groups
            grpActions = NewGroup("Device");
            grpActions.AutoSize = true;
            grpActions.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            actions.Location = new Point(grpActions.Padding.Left, grpActions.Padding.Top);
            grpActions.Controls.Add(actions);
            actionPanel = actions;

            grpOptions = NewGroup("Options");
            grpOptions.AutoSize = true;
            grpOptions.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            opts.Location = new Point(grpOptions.Padding.Left, grpOptions.Padding.Top);
            grpOptions.Controls.Add(opts);

            FlowLayoutPanel topFlow = NewFlow();
            topFlowPanel = topFlow;
            topFlow.Margin = new Padding(0);
            topFlow.Controls.Add(grpActions);
            topFlow.Controls.Add(grpOptions);

            DarkGroup grpLog = NewGroup("Log");
            grpLog.Dock = DockStyle.Fill;
            Panel logFrame = new Panel();
            logFrame.Dock = DockStyle.Fill;
            logFrame.Padding = new Padding(1);
            logFrame.Margin = new Padding(0);
            logFrame.BackColor = ColBtnBorder;
            logFrame.Controls.Add(txtLog);
            btnClear.Margin = new Padding(0, 0, 0, Px(6));
            SetupCheck(chkTime, "Time", "Time\nShow the time in front of every log line.");
            chkTime.CheckedChanged += delegate {
                RenderLog();
                if (!loading) SaveSettings();
            };
            chkWrap.Margin = new Padding(0, 0, Px(14), 0);
            chkTime.Margin = new Padding(0);
            FlowLayoutPanel logChecks = new FlowLayoutPanel();
            logChecks.AutoSize = true;
            logChecks.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            logChecks.WrapContents = false;
            logChecks.Margin = new Padding(0, 0, 0, Px(6));
            logChecks.Controls.Add(chkWrap);
            logChecks.Controls.Add(chkTime);
            grpLog.Controls.Add(WithHeader(logFrame, logChecks, btnClear));

            DarkGroup grpDev = NewGroup("USB devices");
            grpDev.Dock = DockStyle.Fill;
            grpDev.Margin = new Padding(0);
            chkShowDisc.Margin = new Padding(0, 0, 0, Px(6));
            grpDev.Controls.Add(WithHeader(lvDev, chkShowDisc, btnRefresh));

            TableLayoutPanel right = new TableLayoutPanel();
            right.Dock = DockStyle.Fill;
            right.ColumnCount = 1;
            right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            right.RowCount = 2;
            right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            right.Controls.Add(topFlow, 0, 0);
            right.Controls.Add(grpLog, 0, 1);

            split.Dock = DockStyle.Fill;
            // both sides follow the window size
            split.FixedPanel = FixedPanel.None;
            split.SplitterWidth = Px(6);
            split.BackColor = ColForm;
            split.Panel1.Controls.Add(grpDev);
            split.Panel2.Controls.Add(right);
            Padding = new Padding(Px(8));
            Controls.Add(split);

            usbipd = FindUsbipd();
            LoadSettings();
            RestoreWindow();
            UpdateButtons();
            FormClosing += delegate { RememberWindow(); savedSplit = split.SplitterDistance; SaveSettings(); };

            timer.Interval = 2000;
            timer.Tick += async delegate { await RefreshAsync(false); };
            devTimer.Interval = 300;
            devTimer.Tick += async delegate {
                // a refresh that is already running may have read the old state, try again after it
                if (refreshing) return;
                devTimer.Stop();
                await RefreshAsync(false);
            };
            Load += async delegate {
                try {
                    split.Panel1MinSize = Px(200);
                    split.SplitterDistance = Math.Max(Px(200), Math.Min(savedSplit > 0 ? savedSplit : Px(500), split.Width - RightMinWidth() - split.SplitterWidth));
                    split.Panel2MinSize = RightMinWidth();
                } catch { }
                FitColumns();
                LayoutActions();
                split.Panel2.Resize += delegate { LayoutActions(); };
                split.Resize += delegate { KeepRightSide(); };
                await StartAsync();
            };
        }

        // the Device column takes what the others leave
        void FitColumns() {
            if (lvDev.Columns.Count < 6) return;
            int w = lvDev.ClientSize.Width - lvDev.Columns[0].Width - lvDev.Columns[1].Width - lvDev.Columns[2].Width - lvDev.Columns[4].Width - lvDev.Columns[5].Width;
            lvDev.Columns[3].Width = Math.Max(w, Px(90));
        }

        // double click on a column divider, done here: the native auto size ignores the header text and the cell padding
        class HeaderHook : NativeWindow {
            readonly MainForm form;

            public HeaderHook(MainForm f) {
                form = f;
            }

            protected override void WndProc(ref Message m) {
                // WM_LBUTTONDBLCLK
                if (m.Msg == 0x0203) {
                    HeaderHit hit = new HeaderHit();
                    hit.X = (short)(m.LParam.ToInt64() & 0xFFFF);
                    hit.Y = (short)((m.LParam.ToInt64() >> 16) & 0xFFFF);
                    // HDM_HITTEST, HHT_ONDIVIDER or HHT_ONDIVOPEN
                    SendMessage(Handle, 0x1206, IntPtr.Zero, ref hit);
                    if ((hit.Flags & 0x0C) != 0 && hit.Item >= 0) {
                        form.FitColumn(hit.Item);
                        return;
                    }
                }
                base.WndProc(ref m);
            }
        }

        // widest of header and cells, then the Device column takes what is left
        void FitColumn(int c) {
            if (c >= lvDev.Columns.Count) return;
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            int w = TextRenderer.MeasureText(lvDev.Columns[c].Text, lvDev.Font, Size.Empty, flags).Width;
            foreach (ListViewItem it in lvDev.Items) {
                if (c < it.SubItems.Count) w = Math.Max(w, TextRenderer.MeasureText(it.SubItems[c].Text, lvDev.Font, Size.Empty, flags).Width);
            }
            w += Px(10);
            if (c != 3) lvDev.Columns[c].Width = w;
            FitColumns();
            // the Device column fills the list, it only grows past that for a long name
            if (c == 3 && w > lvDev.Columns[3].Width) lvDev.Columns[3].Width = w;
        }

        int Px(int v) {
            return (int)Math.Round(v * scale);
        }

        // saved as x,y,w,h,maximized
        void RememberWindow() {
            if (WindowState == FormWindowState.Minimized && savedWindow.Length > 0 && RestoreBounds.Width == 0) return;
            Rectangle b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            if (b.Width <= 0 || b.Height <= 0) return;
            savedWindow = b.X + "," + b.Y + "," + b.Width + "," + b.Height + "," + (WindowState == FormWindowState.Maximized ? "1" : "0");
        }

        void RestoreWindow() {
            string[] t = savedWindow.Split(',');
            int x, y, w, h;
            if (t.Length < 5 || !int.TryParse(t[0], out x) || !int.TryParse(t[1], out y) || !int.TryParse(t[2], out w) || !int.TryParse(t[3], out h)) return;
            Rectangle b = new Rectangle(x, y, Math.Max(w, MinimumSize.Width), Math.Max(h, MinimumSize.Height));
            // a monitor that is gone must not leave the window off screen
            bool visible = false;
            foreach (Screen sc in Screen.AllScreens) {
                Rectangle i = Rectangle.Intersect(sc.WorkingArea, b);
                if (i.Width >= 100 && i.Height >= 50) visible = true;
            }
            if (!visible) return;
            StartPosition = FormStartPosition.Manual;
            Bounds = b;
            if (t[4] == "1") WindowState = FormWindowState.Maximized;
        }

        static FlowLayoutPanel NewFlow() {
            FlowLayoutPanel p = new FlowLayoutPanel();
            p.Dock = DockStyle.Fill;
            p.AutoSize = true;
            p.WrapContents = true;
            p.Margin = new Padding(0, 4, 0, 0);
            return p;
        }

        void SetupButton(DarkButton b, string text, string hint) {
            b.Text = text;
            b.AutoSize = true;
            b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            b.Padding = new Padding(Px(10), Px(3), Px(10), Px(3));
            b.Margin = new Padding(Px(3));
            b.Radius = Px(5);
            b.ForeColor = ColText;
            tip.SetToolTip(b, hint);
        }

        // ---- hover help ----

        Control tipFor;

        const TextFormatFlags TipFlags = TextFormatFlags.Left | TextFormatFlags.NoPrefix;

        // first line is the title, the rest the explanation
        void TipPopup(object sender, PopupEventArgs e) {
            string text = tip.GetToolTip(tipFor ?? e.AssociatedControl);
            Size sz = TextRenderer.MeasureText(text, Font, new Size(Px(600), 0), TipFlags);
            e.ToolTipSize = new Size(sz.Width + Px(16), sz.Height + Px(12));
        }

        void TipDraw(object sender, DrawToolTipEventArgs e) {
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(ColHead)) g.FillRectangle(b, e.Bounds);
            using (Pen pen = new Pen(ColBtnBorder)) g.DrawRectangle(pen, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
            string text = e.ToolTipText ?? "";
            int nl = text.IndexOf('\n');
            string title = nl < 0 ? text : text.Substring(0, nl);
            Rectangle r = new Rectangle(Px(8), Px(6), e.Bounds.Width - Px(16), e.Bounds.Height - Px(12));
            TextRenderer.DrawText(g, title, Font, r, ColCmd, TipFlags);
            if (nl < 0) return;
            r.Y += TextRenderer.MeasureText(title, Font).Height;
            TextRenderer.DrawText(g, text.Substring(nl + 1), Font, r, ColText, TipFlags);
        }

        // a disabled button gets no mouse events, so its panel shows the help for it
        void HoverHelp(Control panel) {
            panel.MouseMove += delegate(object s, MouseEventArgs e) {
                Control c = panel.GetChildAtPoint(e.Location);
                if (c != null && !c.Enabled && tip.GetToolTip(c).Length > 0) {
                    if (c == tipFor) return;
                    tipFor = c;
                    tip.Show(tip.GetToolTip(c), panel, c.Left, c.Bottom + Px(4), 30000);
                } else if (tipFor != null) {
                    tipFor = null;
                    tip.Hide(panel);
                }
            };
            panel.MouseLeave += delegate {
                if (tipFor == null) return;
                tipFor = null;
                tip.Hide(panel);
            };
        }

        // ---- device list menu ----

        // right click on a row: the Device buttons and Auto keep attached
        void SetupDeviceMenu() {
            devMenu.Renderer = new DarkMenuRenderer(this);
            devMenu.Font = Font;
            devMenu.BackColor = ColHead;
            devMenu.ForeColor = ColText;
            devMenu.ShowItemToolTips = false;
            devMenu.ImageScalingSize = new Size(Px(16), Px(16));
            AddMenuItem(btnAttach, DoAttach);
            AddMenuItem(btnDetach, DoDetach);
            AddMenuItem(btnReattach, DoReattach);
            AddMenuSeparator();
            AddMenuItem(btnBind, DoBind);
            AddMenuItem(btnUnbind, DoUnbind);
            AddMenuItem(btnFree, DoFree);
            AddMenuItem(btnRecycle, DoRecycle);
            AddMenuSeparator();
            menuAuto.Text = chkAuto.Text;
            menuAuto.Tag = chkAuto;
            menuAuto.Padding = new Padding(0, Px(2), 0, Px(2));
            menuAuto.Click += delegate { if (chkAuto.Enabled) chkAuto.Checked = !chkAuto.Checked; };
            devMenu.Items.Add(menuAuto);

            devMenu.Opening += delegate(object s, System.ComponentModel.CancelEventArgs e) {
                // only for the selected row under the mouse, not for empty space or the header
                Point p = lvDev.PointToClient(Cursor.Position);
                ListViewItem hit = lvDev.HitTest(p).Item;
                if (Selected() == null || (lvDev.ClientRectangle.Contains(p) && (hit == null || !hit.Selected))) {
                    e.Cancel = true;
                    return;
                }
                UpdateMenu();
            };
            // the menu takes the mouse, so it shows the hover help of the button or option itself
            devMenu.HoverMove += delegate(object s, MouseEventArgs e) {
                ToolStripItem it = devMenu.GetItemAt(e.Location);
                Control c = it != null ? it.Tag as Control : null;
                if (c == tipFor) return;
                HideMenuTip();
                if (c == null) return;
                tipFor = c;
                tip.Show(tip.GetToolTip(c), devMenu, devMenu.Width + Px(4), it.Bounds.Top, 30000);
            };
            devMenu.MouseLeave += delegate { HideMenuTip(); };
            devMenu.Closed += delegate { HideMenuTip(); };
            lvDev.ContextMenuStrip = devMenu;
        }

        void AddMenuItem(DarkButton b, Func<Task> action) {
            ToolStripMenuItem it = new ToolStripMenuItem(b.Text);
            it.Tag = b;
            it.Padding = new Padding(0, Px(2), 0, Px(2));
            // the device may have changed while the menu was open
            it.Click += async delegate { if (b.Enabled) await action(); };
            devMenu.Items.Add(it);
        }

        void AddMenuSeparator() {
            ToolStripSeparator sep = new ToolStripSeparator();
            sep.AutoSize = false;
            sep.Height = Px(7);
            devMenu.Items.Add(sep);
        }

        void HideMenuTip() {
            if (tipFor == null) return;
            tipFor = null;
            tip.Hide(devMenu);
        }

        // greyed out exactly when the matching button or check box is
        void UpdateMenu() {
            foreach (ToolStripItem it in devMenu.Items) {
                Control c = it.Tag as Control;
                if (c != null) it.Enabled = c.Enabled;
            }
            menuAuto.Checked = chkAuto.Checked;
        }

        // ToolStrip raises MouseMove only away from its items, this sees every move
        class HoverMenu : ContextMenuStrip {
            public event MouseEventHandler HoverMove;

            protected override void OnMouseMove(MouseEventArgs e) {
                base.OnMouseMove(e);
                if (HoverMove != null) HoverMove(this, e);
            }
        }

        // dark menu in the look of the hover help
        class DarkMenuRenderer : ToolStripRenderer {
            readonly MainForm form;

            public DarkMenuRenderer(MainForm f) {
                form = f;
            }

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) {
                using (SolidBrush b = new SolidBrush(ColHead)) e.Graphics.FillRectangle(b, e.AffectedBounds);
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) {
                using (Pen pen = new Pen(ColBtnBorder)) e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) {
                if (!e.Item.Selected || !e.Item.Enabled) return;
                Rectangle r = new Rectangle(form.Px(2), 0, e.Item.Width - form.Px(4), e.Item.Height);
                using (SolidBrush b = new SolidBrush(ColBtnHot)) e.Graphics.FillRectangle(b, r);
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) {
                TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, e.Item.Enabled ? ColText : ColBtnBorder, e.TextFormat);
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e) {
                int y = e.Item.Height / 2;
                using (Pen pen = new Pen(ColBtnBorder)) e.Graphics.DrawLine(pen, form.Px(4), y, e.Item.Width - form.Px(4), y);
            }

            protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) {
                Rectangle r = e.ImageRectangle;
                float u = r.Width / 16F;
                System.Drawing.Drawing2D.SmoothingMode old = e.Graphics.SmoothingMode;
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (Pen pen = new Pen(e.Item.Enabled ? ColText : ColBtnBorder, Math.Max(1.6F, 1.6F * u))) {
                    e.Graphics.DrawLines(pen, new PointF[] {
                        new PointF(r.Left + 3 * u, r.Top + 8 * u),
                        new PointF(r.Left + 6.5F * u, r.Top + 11.5F * u),
                        new PointF(r.Left + 13 * u, r.Top + 4.5F * u) });
                }
                e.Graphics.SmoothingMode = old;
            }
        }

        // the stock check box has no dark look
        void PaintCheck(object sender, PaintEventArgs e) {
            CheckBox c = (CheckBox)sender;
            Graphics g = e.Graphics;
            g.Clear(ColForm);
            int box = Px(14);
            Rectangle r = new Rectangle(0, (c.Height - box) / 2, box - 1, box - 1);
            using (SolidBrush b = new SolidBrush(c.Checked ? ColAccent : ColBtn)) g.FillRectangle(b, r);
            using (Pen pen = new Pen(c.Checked ? ColAccentHot : ColBtnBorder)) g.DrawRectangle(pen, r);
            if (c.Checked) {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (Pen pen = new Pen(Color.White, Math.Max(1.6F, 1.6F * scale))) {
                    float u = box / 14F;
                    g.DrawLines(pen, new PointF[] {
                        new PointF(r.Left + 3 * u, r.Top + 7 * u),
                        new PointF(r.Left + 6 * u, r.Top + 10 * u),
                        new PointF(r.Left + 11 * u, r.Top + 4 * u) });
                }
            }
            Rectangle tr = new Rectangle(box + Px(6), 0, c.Width - box - Px(6), c.Height);
            TextRenderer.DrawText(g, c.Text, c.Font, tr, c.Enabled ? ColText : ColTime, CellFlags);
        }

        void SetupCheck(CheckBox c, string text, string hint) {
            c.Text = text;
            c.AutoSize = true;
            c.Margin = new Padding(3, 6, 8, 3);
            c.AutoSize = false;
            c.Size = new Size(Px(14) + Px(6) + TextRenderer.MeasureText(text, Font).Width + Px(4), Px(24));
            c.Paint += PaintCheck;
            c.EnabledChanged += delegate { c.Invalidate(); };
            tip.SetToolTip(c, hint);
        }

        // ---- startup ----

        async Task StartAsync() {
            Log("IceBridge " + AppVersion);
            if (usbipd == null) {
                Log("usbipd.exe not found. Install usbipd-win (winget install usbipd) and start again.");
                return;
            }
            RunResult v = await Task.Run(() => Run(usbipd, "--version", Encoding.UTF8, 15000));
            Log("usbipd " + v.Out.Trim().Split('+')[0] + "  ( " + usbipd + " )");

            List<string> distros = await Task.Run(() => ListDistros());
            loading = true;
            foreach (string d in distros) cmbDistro.Items.Add(d);
            int idx = cmbDistro.Items.IndexOf(savedDistro);
            cmbDistro.SelectedIndex = idx > 0 ? idx : 0;
            loading = false;

            await RefreshAsync(true);
            await WarnAutoLoops();
            timer.Start();
        }

        static string FindUsbipd() {
            List<string> dirs = new List<string>();
            string pf = Environment.GetEnvironmentVariable("ProgramW6432");
            if (string.IsNullOrEmpty(pf)) pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            dirs.Add(Path.Combine(pf, "usbipd-win"));
            foreach (string d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')) {
                if (d.Trim().Length > 0) dirs.Add(d.Trim());
            }
            foreach (string d in dirs) {
                try {
                    string p = Path.Combine(d, "usbipd.exe");
                    if (File.Exists(p)) return p;
                } catch { }
            }
            return null;
        }

        static string WslExe() {
            return Path.Combine(Environment.SystemDirectory, "wsl.exe");
        }

        // names of the WSL 2 distributions, usbipd cannot attach to WSL 1
        static List<string> ListDistros() {
            List<string> res = new List<string>();
            try {
                if (!File.Exists(WslExe())) return res;
                RunResult r = Run(WslExe(), "-l -v", Encoding.Unicode, 15000);
                if (r.Code != 0) return res;
                foreach (string line in r.Out.Split('\n')) {
                    string[] t = line.Replace("\0", "").Replace("*", " ").Split(new char[] { ' ', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                    if (t.Length >= 3 && t[t.Length - 1] == "2" && !res.Contains(t[0])) res.Add(t[0]);
                }
            } catch { }
            return res;
        }

        static List<string> RunningDistros() {
            List<string> res = new List<string>();
            try {
                RunResult r = Run(WslExe(), "-l --running -q", Encoding.Unicode, 15000);
                if (r.Code != 0) return res;
                List<string> wsl2 = ListDistros();
                foreach (string line in r.Out.Split('\n')) {
                    string s = line.Replace("\0", "").Trim();
                    if (s.Length > 0 && wsl2.Contains(s) && !res.Contains(s)) res.Add(s);
                }
            } catch { }
            return res;
        }

        // USB devices and their ttys as WSL sees them. null = cannot tell (never starts a distro).
        public static WslView QueryWsl(string preferred) {
            try {
                List<string> running = RunningDistros();
                if (running.Count == 0) return null;
                string distro = running.Contains(preferred) ? preferred : running[0];
                string cmd = "grep -H . /sys/bus/usb/devices/*/idVendor /sys/bus/usb/devices/*/idProduct;"
                    + " cat /sys/devices/platform/vhci_hcd.*/status*;"
                    + " ls -d /sys/bus/usb/devices/*/tty/* /sys/bus/usb/devices/*/ttyUSB*";
                RunResult r = Run(WslExe(), "-d " + distro + " -e sh -c \"" + cmd + "\"", Encoding.UTF8, 15000);
                Dictionary<string, string> vid = new Dictionary<string, string>();
                Dictionary<string, string> pid = new Dictionary<string, string>();
                foreach (Match m in Regex.Matches(r.Out, "devices/([^/]+)/id(Vendor|Product):([0-9a-fA-F]{4})")) {
                    (m.Groups[2].Value == "Vendor" ? vid : pid)[m.Groups[1].Value] = m.Groups[3].Value.ToLowerInvariant();
                }
                if (vid.Count == 0) return null;
                WslView v = new WslView();
                foreach (KeyValuePair<string, string> kv in vid) {
                    string p;
                    if (!pid.TryGetValue(kv.Key, out p)) continue;
                    string id = kv.Value + ":" + p;
                    int n;
                    v.Counts.TryGetValue(id, out n);
                    v.Counts[id] = n + 1;
                }

                // ttys per WSL-side device, "1-1" -> "ttyACM0"
                Dictionary<string, string> ttys = new Dictionary<string, string>();
                foreach (Match m in Regex.Matches(r.Out, @"devices/([^/:\s]+):[^/\s]+/(?:tty/)?(tty\w+)")) {
                    string have;
                    ttys.TryGetValue(m.Groups[1].Value, out have);
                    ttys[m.Groups[1].Value] = (string.IsNullOrEmpty(have) ? "" : have + ", ") + m.Groups[2].Value;
                }
                // vhci status: the dev field is the usbipd bus id, bus << 16 | port
                foreach (Match m in Regex.Matches(r.Out, @"^\w+\s+\d+\s+\d+\s+\d+\s+([0-9a-fA-F]{8})\s+\d+\s+(\d+-[\d.]+)\s*$", RegexOptions.Multiline)) {
                    uint dev = Convert.ToUInt32(m.Groups[1].Value, 16);
                    string tty;
                    if (dev == 0 || !ttys.TryGetValue(m.Groups[2].Value, out tty)) continue;
                    v.Ports[(dev >> 16) + "-" + (dev & 0xFFFF)] = tty;
                }
                return v;
            } catch {
                return null;
            }
        }

        // ---- process helper ----

        public static RunResult Run(string exe, string args, Encoding enc, int timeoutMs) {
            RunResult res = new RunResult();
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = enc;
            psi.StandardErrorEncoding = enc;
            // wsl.exe prints UTF-16 unless this is set
            psi.EnvironmentVariables.Remove("WSL_UTF8");
            try {
                using (Process p = Process.Start(psi)) {
                    StringBuilder so = new StringBuilder();
                    StringBuilder se = new StringBuilder();
                    p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (so) so.AppendLine(e.Data); };
                    p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (se) se.AppendLine(e.Data); };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs)) {
                        try { p.Kill(); } catch { }
                        p.WaitForExit();
                        res.Code = -1;
                        lock (so) res.Out = so.ToString();
                        res.Err = "timed out after " + (timeoutMs / 1000) + " s";
                        return res;
                    }
                    p.WaitForExit();
                    res.Code = p.ExitCode;
                    lock (so) res.Out = so.ToString();
                    lock (se) res.Err = se.ToString();
                }
            } catch (Exception ex) {
                res.Code = -1;
                res.Err = ex.Message;
            }
            return res;
        }

        async Task<RunResult> Exec(string args, bool quiet) {
            if (!quiet) Log("> usbipd " + args);
            RunResult r = await Task.Run(() => Run(usbipd, args, Encoding.UTF8, 60000));
            if (!quiet) {
                if (r.Out.Trim().Length > 0) Log(r.Out);
                if (r.Err.Trim().Length > 0) Log(r.Err);
                Log(r.Code == 0 ? "ok" : "failed ( exit code " + r.Code + " )");
            }
            return r;
        }

        static Color LineColour(string line) {
            string t = line.ToLowerInvariant();
            if (t.StartsWith("> ")) return ColCmd;
            if (t.Contains("error") || t.Contains("failed") || t.Contains("cannot") || t.Contains("not found") || t.Contains("timed out")) return ColErr;
            if (t.Contains("warning") || t.StartsWith("note:") || t.Contains("needs a forced bind")) return ColWarn;
            if (t == "ok" || t.StartsWith("shortcut created") || (t.StartsWith("auto:") && t.EndsWith(" attached"))) return ColOk;
            if (t.StartsWith("auto:")) return ColAuto;
            if (t.Contains("usbipd: info")) return ColInfo;
            return ColText;
        }

        // kept so that the time stamps can be switched on and off for lines already logged
        readonly List<KeyValuePair<DateTime, string>> logLines = new List<KeyValuePair<DateTime, string>>();

        void Log(string s) {
            if (IsDisposed || txtLog.IsDisposed) return;
            DateTime now = DateTime.Now;
            bool trimmed = false;
            if (logLines.Count > 3000) {
                logLines.RemoveRange(0, 1000);
                trimmed = true;
            }
            int first = logLines.Count;
            foreach (string raw in s.Replace("\r", "").Split('\n')) {
                string line = raw.TrimEnd();
                if (line.Trim().Length > 0) logLines.Add(new KeyValuePair<DateTime, string>(now, line));
            }
            if (trimmed) {
                RenderLog();
                return;
            }
            for (int i = first; i < logLines.Count; i++) AppendLogLine(logLines[i]);
            txtLog.Select(txtLog.TextLength, 0);
            txtLog.ScrollToCaret();
        }

        void AppendLogLine(KeyValuePair<DateTime, string> line) {
            if (chkTime.Checked) {
                txtLog.Select(txtLog.TextLength, 0);
                txtLog.SelectionColor = ColTime;
                txtLog.AppendText(line.Key.ToString("HH:mm:ss") + "  ");
            }
            txtLog.Select(txtLog.TextLength, 0);
            txtLog.SelectionColor = LineColour(line.Value);
            txtLog.AppendText(line.Value + "\n");
        }

        void RenderLog() {
            txtLog.Clear();
            foreach (KeyValuePair<DateTime, string> line in logLines) AppendLogLine(line);
            txtLog.Select(txtLog.TextLength, 0);
            txtLog.ScrollToCaret();
        }

        // ---- device list ----

        public static List<Dev> ParseState(string json) {
            JavaScriptSerializer js = new JavaScriptSerializer();
            StateDoc doc = js.Deserialize<StateDoc>(json);
            List<Dev> list = (doc != null && doc.Devices != null) ? doc.Devices : new List<Dev>();
            foreach (Dev d in list) d.Product = UsbNames.Product(d);
            list.Sort(CompareDev);
            return list;
        }

        static int CompareDev(Dev a, Dev b) {
            if (a.Connected != b.Connected) return a.Connected ? -1 : 1;
            if (a.Connected) {
                int c = BusKey(a.BusId).CompareTo(BusKey(b.BusId));
                if (c != 0) return c;
            }
            return string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase);
        }

        static int BusKey(string busId) {
            string[] p = (busId ?? "").Split('-');
            int bus = 0, port = 0;
            if (p.Length > 0) int.TryParse(p[0], out bus);
            if (p.Length > 1) int.TryParse(p[1], out port);
            return bus * 1000 + port;
        }

        async Task RefreshAsync(bool verbose) {
            if (refreshing || usbipd == null || IsDisposed) return;
            refreshing = true;
            try {
                RunResult r = await Task.Run(() => Run(usbipd, "state", Encoding.UTF8, 15000));
                if (IsDisposed) return;
                if (r.Code != 0) {
                    if (verbose || !stateFailed) Log("usbipd state failed: " + (r.Err + r.Out).Trim());
                    stateFailed = true;
                    return;
                }
                stateFailed = false;
                try {
                    devs = ParseState(r.Out);
                } catch (Exception ex) {
                    Log("cannot parse usbipd state: " + ex.Message);
                    return;
                }
                ApplyPorts();
                UpdateCombo();
                UpdateButtons();
                await UpdateWslViewAsync();
                if (!busy) await AutoAttachAsync();
                if (!busy) await HealthCheckAsync();
            } finally {
                refreshing = false;
            }
        }

        void ApplyPorts() {
            foreach (Dev d in devs) {
                string tty = "";
                if (d.Attached && wslView != null) wslView.Ports.TryGetValue(d.BusId ?? "", out tty);
                d.Port = d.Attached ? (tty ?? "") : d.ComPort;
            }
        }

        // ask WSL which ttys the attached devices got; more often right after something attached
        async Task UpdateWslViewAsync() {
            StringBuilder sb = new StringBuilder();
            foreach (Dev d in devs) if (d.Connected && d.Attached) sb.Append(d.BusId).Append(' ');
            string attached = sb.ToString();
            if (attached.Length == 0) {
                wslView = null;
                lastAttached = "";
                return;
            }
            if (attached != lastAttached) {
                lastAttached = attached;
                attachedChanged = DateTime.Now;
            } else if (DateTime.Now < nextWslView) {
                return;
            }
            nextWslView = DateTime.Now.AddSeconds((DateTime.Now - attachedChanged).TotalSeconds < 10 ? 1.5 : 5);
            string pref = cmbDistro.SelectedIndex > 0 ? cmbDistro.SelectedItem.ToString() : "";
            WslView v = await Task.Run(() => QueryWsl(pref));
            if (IsDisposed) return;
            wslView = v;
            wslViewTime = DateTime.Now;
            ApplyPorts();
            UpdateCombo();
        }

        public void SetDevices(List<Dev> list) {
            devs = list;
            wslView = QueryWsl("");
            ApplyPorts();
            UpdateCombo();
            UpdateButtons();
        }

        public IEnumerable<string> ShownLines() {
            foreach (Dev d in shown) yield return d.ToString();
        }

        static Color StateColour(Dev d) {
            if (!d.Connected) return ColTime;
            if (d.Attached) return ColOk;
            if (d.Bound) return ColCmd;
            return ColText;
        }

        const TextFormatFlags CellFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

        void DrawListHeader(object sender, DrawListViewColumnHeaderEventArgs e) {
            using (SolidBrush b = new SolidBrush(ColHead)) e.Graphics.FillRectangle(b, e.Bounds);
            Rectangle r = Rectangle.Inflate(e.Bounds, -Px(4), 0);
            TextRenderer.DrawText(e.Graphics, e.Header.Text, lvDev.Font, r, ColInfo, CellFlags);
        }

        void DrawListCell(object sender, DrawListViewSubItemEventArgs e) {
            Color back = e.Item.Selected ? ColSel : (e.ItemIndex % 2 == 1 ? ColRowAlt : ColBack);
            using (SolidBrush b = new SolidBrush(back)) e.Graphics.FillRectangle(b, e.Bounds);
            // "A" marks a device with Auto keep attached
            if (e.ColumnIndex == 1) {
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, lvDev.Font, e.Bounds, ColAuto,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                return;
            }
            Rectangle r = Rectangle.Inflate(e.Bounds, -Px(4), 0);
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, lvDev.Font, r, e.Item.ForeColor, CellFlags);
        }

        void UpdateCombo() {
            List<Dev> list = new List<Dev>();
            StringBuilder sb = new StringBuilder();
            foreach (Dev d in devs) {
                if (!d.Connected && !chkShowDisc.Checked) continue;
                list.Add(d);
                sb.Append(d.ToString()).Append(autoSet.Contains(d.VidPid) ? " auto" : "").Append('\n');
            }
            string text = sb.ToString();
            if (text == shownText) {
                shown = list;
                return;
            }

            loading = true;
            lvDev.BeginUpdate();
            lvDev.Items.Clear();
            int sel = -1;
            for (int i = 0; i < list.Count; i++) {
                Dev d = list[i];
                ListViewItem it = new ListViewItem(new string[] { d.Connected ? d.BusId : "-", autoSet.Contains(d.VidPid) ? "A" : "", d.VidPid, d.Label, d.Port, d.State });
                it.ForeColor = StateColour(d);
                lvDev.Items.Add(it);
                if (d.InstanceId == selectedKey) sel = i;
            }
            if (sel < 0 && selectedKey.Length == 0 && list.Count > 0) sel = 0;
            if (sel >= 0) {
                lvDev.Items[sel].Selected = true;
                lvDev.Items[sel].Focused = true;
                lvDev.EnsureVisible(sel);
            }
            lvDev.EndUpdate();
            loading = false;
            shown = list;
            shownText = text;
            OnSelectionChanged(false);
        }

        Dev Selected() {
            int i = lvDev.SelectedIndices.Count > 0 ? lvDev.SelectedIndices[0] : -1;
            return (i >= 0 && i < shown.Count) ? shown[i] : null;
        }

        void OnSelectionChanged(bool byUser) {
            if (loading) return;
            Dev d = Selected();
            if (d != null && (byUser || selectedKey.Length == 0)) {
                selectedKey = d.InstanceId ?? "";
                if (byUser) SaveSettings();
            }
            loading = true;
            chkAuto.Checked = d != null && autoSet.Contains(d.VidPid);
            loading = false;
            UpdateButtons();
        }

        void UpdateButtons() {
            Dev d = Selected();
            bool ok = !busy && usbipd != null && d != null;
            btnBind.Enabled = ok && d.Connected && !d.Bound;
            btnUnbind.Enabled = ok && d.Bound;
            btnAttach.Enabled = ok && d.Connected && !d.Attached;
            btnDetach.Enabled = ok && d.Attached;
            btnFree.Enabled = ok && (d.Bound || d.Attached);
            btnReattach.Enabled = ok && d.Connected;
            btnRecycle.Enabled = ok && d.Connected;
            chkAuto.Enabled = d != null && d.VidPid.Length > 0;
            btnRefresh.Enabled = usbipd != null;
            UpdateMenu();
        }

        // ---- actions ----

        async Task Guarded(Func<Task> body) {
            if (busy) return;
            busy = true;
            UpdateButtons();
            try {
                await body();
            } catch (Exception ex) {
                Log("error: " + ex.Message);
            } finally {
                busy = false;
                UpdateButtons();
            }
            await RefreshAsync(true);
        }

        string BindArgs(Dev d, bool force) {
            return "bind --busid " + d.BusId + (force ? " --force" : "");
        }

        string UnbindArgs(Dev d) {
            return d.Connected ? "unbind --busid " + d.BusId : "unbind --guid " + d.PersistedGuid;
        }

        string AttachArgs(Dev d) {
            string distro = cmbDistro.SelectedIndex > 0 ? " \"" + cmbDistro.SelectedItem + "\"" : "";
            return "attach --wsl" + distro + " --busid " + d.BusId;
        }

        // bind, and bind again with --force when usbipd says the device needs it
        async Task<RunResult> Bind(Dev d, bool force, bool quiet) {
            RunResult r = await Exec(BindArgs(d, force), quiet);
            string t = r.Out + r.Err;
            if (force || r.Code != 0 || !t.Contains("--force") || !t.Contains("required")) return r;
            if (!quiet) Log("this device needs a forced bind, binding again with --force");
            await Exec("unbind --busid " + d.BusId, quiet);
            await Task.Delay(1000);
            r = await Exec(BindArgs(d, true), quiet);
            if (r.Code == 0) await Task.Delay(1000);
            return r;
        }

        async Task<bool> BindOk(Dev d, bool quiet) {
            return (await Bind(d, chkForce.Checked, quiet)).Code == 0;
        }

        // attach; a device somebody else attached first counts as done
        async Task<RunResult> Attach(Dev d, bool quiet) {
            RunResult r = await Exec(AttachArgs(d), quiet);
            if (r.Code != 0 && (r.Err + r.Out).Contains("already attached")) {
                r.Code = 0;
                if (!quiet) Log("note: " + d.BusId + " was already attached by another program, nothing left to do");
                await WarnAutoLoops();
            }
            return r;
        }

        // a freshly bound device can need a moment before attach works
        async Task<RunResult> AttachWithRetry(Dev d, int tries, bool quiet) {
            RunResult r = null;
            for (int i = 0; i < tries; i++) {
                if (i > 0) await Task.Delay(1500);
                r = await Attach(d, quiet);
                if (r.Code == 0 || NoWsl(r)) break;
            }
            return r;
        }

        // "usbipd attach --auto-attach" consoles race this program: they attach first and undo Detach / Free
        static List<string> FindAutoLoops() {
            List<string> res = new List<string>();
            try {
                using (System.Management.ManagementObjectSearcher q = new System.Management.ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'usbipd.exe'"))
                using (System.Management.ManagementObjectCollection rows = q.Get()) {
                    foreach (System.Management.ManagementBaseObject o in rows) {
                        string cmd = Convert.ToString(o["CommandLine"]);
                        if (!Regex.IsMatch(cmd, @"\sattach\s") || !Regex.IsMatch(cmd, @"\s(-a|--auto-attach)(\s|$)")) continue;
                        Match m = Regex.Match(cmd, @"\s(-b|--busid|-i|--hardware-id)[\s=]+(\S+)");
                        res.Add((m.Success ? m.Groups[2].Value : "a device") + " ( pid " + o["ProcessId"] + " )");
                    }
                }
            } catch { }
            return res;
        }

        string lastLoopWarning = "";

        async Task WarnAutoLoops() {
            List<string> loops = await Task.Run(() => FindAutoLoops());
            string all = string.Join(", ", loops.ToArray());
            if (all == lastLoopWarning) return;
            lastLoopWarning = all;
            if (loops.Count == 0) return;
            Log("warning: 'usbipd attach --auto-attach' is also running for " + all);
            Log("warning: it attaches those devices by itself and undoes Detach, Free and Recycle here. Close those consoles and tick Auto keep attached.");
        }

        // full cycle: unbind, bind, attach. Returns the result of the last step run.
        async Task<RunResult> RecycleSeq(Dev d, bool force, bool quiet) {
            await Exec("unbind --busid " + d.BusId, quiet);
            await Task.Delay(1500);
            RunResult r = await Bind(d, force, quiet);
            if (r.Code != 0) return r;
            await Task.Delay(1000);
            return await AttachWithRetry(d, 3, quiet);
        }

        static bool NoWsl(RunResult r) {
            string t = (r.Err + r.Out).ToLowerInvariant();
            return r.Code != 0 && t.Contains("wsl") && t.Contains("running");
        }

        void DropAuto(Dev d) {
            if (autoSet.Remove(d.VidPid)) {
                Log("auto mode switched off for " + d.VidPid);
                loading = true;
                chkAuto.Checked = false;
                loading = false;
                SaveSettings();
                UpdateCombo();
            }
        }

        Task DoBind() {
            Dev d = Selected();
            if (d == null) return Task.FromResult(0);
            return Guarded(async delegate { await Bind(d, chkForce.Checked, false); });
        }

        Task DoUnbind() {
            Dev d = Selected();
            if (d == null) return Task.FromResult(0);
            return Guarded(async delegate {
                DropAuto(d);
                await Exec(UnbindArgs(d), false);
            });
        }

        Task DoAttach() {
            Dev d = Selected();
            if (d == null) return Task.FromResult(0);
            return Guarded(async delegate {
                bool fresh = !d.Bound;
                if (fresh && !await BindOk(d, false)) return;
                await AttachWithRetry(d, fresh ? 3 : 1, false);
            });
        }

        Task DoDetach() {
            Dev d = Selected();
            if (d == null) return Task.FromResult(0);
            return Guarded(async delegate {
                DropAuto(d);
                await Exec("detach --busid " + d.BusId, false);
            });
        }

        Task DoFree() {
            Dev d = Selected();
            if (d == null) return Task.FromResult(0);
            return Guarded(async delegate {
                DropAuto(d);
                if (d.Attached) {
                    await Exec("detach --busid " + d.BusId, false);
                    await Task.Delay(500);
                }
                await Exec(UnbindArgs(d), false);
            });
        }

        Task DoReattach() {
            Dev d = Selected();
            if (d == null) return Task.FromResult(0);
            return Guarded(async delegate {
                bool fresh = !d.Bound;
                if (d.Attached) {
                    await Exec("detach --busid " + d.BusId, false);
                    await Task.Delay(1000);
                }
                if (fresh && !await BindOk(d, false)) return;
                await AttachWithRetry(d, 3, false);
            });
        }

        Task DoRecycle() {
            Dev d = Selected();
            if (d == null) return Task.FromResult(0);
            return Guarded(async delegate { await RecycleSeq(d, d.IsForced || chkForce.Checked, false); });
        }

        // ---- auto mode: attach, and recycle a port that hangs ----

        void OnAutoChanged() {
            if (loading) return;
            Dev d = Selected();
            if (d == null || d.VidPid.Length == 0) return;
            if (chkAuto.Checked) autoSet.Add(d.VidPid); else autoSet.Remove(d.VidPid);
            autoState.Remove(d.InstanceId ?? "");
            wslMissing.Remove(d.VidPid);
            SaveSettings();
            UpdateCombo();
        }

        static string DevName(Dev d) {
            return d.BusId + " " + d.VidPid + " " + d.Label;
        }

        async Task AutoAttachAsync() {
            if (autoSet.Count == 0 || testBuild) return;
            foreach (Dev d in devs.ToArray()) {
                if (busy || IsDisposed) return;
                string key = d.InstanceId ?? "";
                if (!d.Connected || d.Attached) {
                    autoState.Remove(key);
                    continue;
                }
                if (!autoSet.Contains(d.VidPid)) continue;
                AutoState st;
                if (!autoState.TryGetValue(key, out st)) {
                    st = new AutoState();
                    autoState[key] = st;
                }
                if (DateTime.Now < st.Next) continue;

                // two plain attaches failed: the port hangs, do the full cycle.
                // from the third failure on keep going, but without filling the log
                bool stuck = st.Fails >= 2;
                bool quiet = st.Fails >= 3 || st.WslWarned;
                RunResult r = null;
                busy = true;
                UpdateButtons();
                try {
                    if (stuck) {
                        if (!quiet) Log("auto: " + DevName(d) + " does not attach, recycling the port");
                        r = await RecycleSeq(d, d.IsForced || chkForce.Checked, quiet);
                    } else {
                        if (!quiet) Log("auto: attaching " + DevName(d));
                        if (!d.Bound) r = await Bind(d, chkForce.Checked, quiet);
                        if (r == null || r.Code == 0) r = await Attach(d, quiet);
                    }
                } catch (Exception ex) {
                    Log("error: " + ex.Message);
                } finally {
                    busy = false;
                    UpdateButtons();
                }

                if (r != null && r.Code == 0) {
                    if (quiet) Log("auto: " + DevName(d) + " attached");
                    autoState.Remove(key);
                } else if (r != null && NoWsl(r)) {
                    // nothing wrong with the port, so no recycle
                    if (!st.WslWarned) Log("auto: WSL is not running, " + DevName(d) + " is attached as soon as it is");
                    st.WslWarned = true;
                    st.Fails = 0;
                    st.Next = DateTime.Now.AddSeconds(5);
                } else {
                    st.WslWarned = false;
                    st.Fails++;
                    st.Next = DateTime.Now.AddSeconds(st.Fails < 3 ? 3 : 30);
                    if (st.Fails == 3) Log("auto: " + DevName(d) + " still fails, recycling it every 30 s from now on");
                }
            }
        }

        // usbipd says attached, but does WSL really have the device?
        async Task HealthCheckAsync() {
            if (busy || testBuild) return;
            Dictionary<string, int> want = new Dictionary<string, int>();
            foreach (Dev d in devs) {
                if (!d.Connected || !d.Attached || !autoSet.Contains(d.VidPid)) continue;
                int n;
                want.TryGetValue(d.VidPid, out n);
                want[d.VidPid] = n + 1;
            }
            if (want.Count == 0) {
                wslMissing.Clear();
                return;
            }
            // judge each view of WSL once, and not more often than every 10 s
            if (wslView == null || wslViewTime <= healthSeen || DateTime.Now < nextHealth) return;
            healthSeen = wslViewTime;
            nextHealth = DateTime.Now.AddSeconds(10);
            Dictionary<string, int> have = wslView.Counts;

            foreach (KeyValuePair<string, int> kv in want) {
                int n, miss;
                have.TryGetValue(kv.Key, out n);
                if (n >= kv.Value) {
                    wslMissing.Remove(kv.Key);
                    continue;
                }
                // a device that just attached is still enumerating, wait for a second miss
                wslMissing.TryGetValue(kv.Key, out miss);
                wslMissing[kv.Key] = ++miss;
                if (miss < 2) continue;
                if (n > 0) {
                    // cannot tell which of the identical devices hangs, don't disturb the working one
                    if (miss == 2) Log("auto: " + kv.Value + " x " + kv.Key + " attached but WSL sees only " + n + ", select the hanging one and press Recycle");
                    continue;
                }
                wslMissing.Remove(kv.Key);
                foreach (Dev d in devs.ToArray()) {
                    if (!d.Connected || !d.Attached || d.VidPid != kv.Key) continue;
                    Log("auto: " + DevName(d) + " is attached but WSL does not see it, recycling the port");
                    busy = true;
                    UpdateButtons();
                    try {
                        await RecycleSeq(d, d.IsForced || chkForce.Checked, false);
                    } catch (Exception ex) {
                        Log("error: " + ex.Message);
                    } finally {
                        busy = false;
                        UpdateButtons();
                    }
                }
            }
        }

        // ---- desktop shortcut ----

        void CreateDesktopShortcut() {
            try {
                string exe = Application.ExecutablePath;
                string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string lnk = Path.Combine(desk, "IceBridge.lnk");
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                dynamic shell = Activator.CreateInstance(t);
                try {
                    dynamic sc = shell.CreateShortcut(lnk);
                    sc.TargetPath = exe;
                    sc.WorkingDirectory = Path.GetDirectoryName(exe);
                    sc.Description = "IceBridge - share USB devices with WSL";
                    sc.IconLocation = exe + ",0";
                    sc.Save();
                    Marshal.FinalReleaseComObject(sc);
                } finally {
                    Marshal.FinalReleaseComObject(shell);
                }
                Log("shortcut created: " + lnk);
                if (exe.StartsWith("\\\\")) Log("note: the program runs from a network / WSL path, copy it to a local disk and create the shortcut again");
            } catch (Exception ex) {
                Log("cannot create shortcut: " + ex.Message);
            }
        }

        // ---- settings ----

        static string SettingsPath() {
            // lets a test run use its own settings file
            string over = Environment.GetEnvironmentVariable("ICEBRIDGE_SETTINGS");
            if (!string.IsNullOrEmpty(over)) return over;
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IceBridge");
            return Path.Combine(dir, "settings.txt");
        }

        void LoadSettings() {
            loading = true;
            try {
                string p = SettingsPath();
                if (File.Exists(p)) {
                    foreach (string line in File.ReadAllLines(p)) {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq).Trim();
                        string v = line.Substring(eq + 1).Trim();
                        if (k == "auto" && v.Length > 0) autoSet.Add(v);
                        else if (k == "last") selectedKey = v;
                        else if (k == "distro") savedDistro = v;
                        else if (k == "window") savedWindow = v;
                        else if (k == "split") int.TryParse(v, out savedSplit);
                        else if (k == "force") chkForce.Checked = v == "1";
                        else if (k == "wrap") chkWrap.Checked = v == "1";
                        else if (k == "time") chkTime.Checked = v == "1";
                        else if (k == "showdisconnected") chkShowDisc.Checked = v == "1";
                    }
                }
            } catch { }
            loading = false;
        }

        void SaveSettings() {
            try {
                string p = SettingsPath();
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                List<string> lines = new List<string>();
                lines.Add("last=" + selectedKey);
                if (cmbDistro.SelectedIndex > 0) savedDistro = cmbDistro.SelectedItem.ToString();
                else if (cmbDistro.Items.Count > 1) savedDistro = "";
                lines.Add("distro=" + savedDistro);
                lines.Add("window=" + savedWindow);
                lines.Add("split=" + savedSplit);
                lines.Add("force=" + (chkForce.Checked ? "1" : "0"));
                lines.Add("wrap=" + (chkWrap.Checked ? "1" : "0"));
                lines.Add("time=" + (chkTime.Checked ? "1" : "0"));
                lines.Add("showdisconnected=" + (chkShowDisc.Checked ? "1" : "0"));
                foreach (string a in autoSet) lines.Add("auto=" + a);
                File.WriteAllLines(p, lines.ToArray());
            } catch { }
        }
    }

    static class Program {
        [STAThread]
        static int Main(string[] args) {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args.Length > 0 && args[0] == "--version") {
                Console.Out.WriteLine("IceBridge " + MainForm.AppVersion);
                return 0;
            }

            // --dump: print the device list as the drop-down would show it, no window
            if (args.Length > 0 && args[0] == "--dump") {
                using (MainForm f = new MainForm()) {
                    string exe = null;
                    foreach (string c in new string[] { Environment.GetEnvironmentVariable("ProgramW6432"), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) }) {
                        if (!string.IsNullOrEmpty(c) && File.Exists(Path.Combine(c, "usbipd-win", "usbipd.exe"))) { exe = Path.Combine(c, "usbipd-win", "usbipd.exe"); break; }
                    }
                    if (exe == null) { Console.Error.WriteLine("usbipd.exe not found"); return 1; }
                    RunResult r = MainForm.Run(exe, "state", Encoding.UTF8, 15000);
                    if (r.Code != 0) { Console.Error.WriteLine(r.Err); return 1; }
                    f.SetDevices(MainForm.ParseState(r.Out));
                    foreach (string line in f.ShownLines()) Console.Out.WriteLine(line);
                    WslView view = MainForm.QueryWsl("");
                    if (view == null) Console.Out.WriteLine("wsl: n/a");
                    else foreach (KeyValuePair<string, int> kv in view.Counts) Console.Out.WriteLine("wsl: " + kv.Key + " x " + kv.Value);
                }
                return 0;
            }

            bool first;
            using (Mutex m = new Mutex(true, "Local\\" + Path.GetFileNameWithoutExtension(Application.ExecutablePath) + "-single-instance", out first)) {
                if (!first) {
                    MessageBox.Show("IceBridge is already running.", "IceBridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                Application.Run(new MainForm());
            }
            return 0;
        }
    }
}
