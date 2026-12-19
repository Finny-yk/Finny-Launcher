using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Windows.Media.Imaging;

namespace FinnyLauncher
{
    // ------------------------------------------------------------------
    //  Entry point
    // ------------------------------------------------------------------
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            try { SetProcessDPIAware(); } catch { }
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            AccessConfig.Load();
            if (!AccessConfig.Configured && !FirstRunSetup()) return;

            Application.Run(new MainForm());
        }

        // Shown only the first time the app runs.
        static bool FirstRunSetup()
        {
            while (true)
            {
                int choice;
                using (ModeChoiceForm f = new ModeChoiceForm())
                {
                    if (f.ShowDialog() != DialogResult.OK) return false;   // window closed: ask again next start
                    choice = f.Choice;
                }

                if (choice == ModeChoiceForm.Normal)
                {
                    if (AccessConfig.SetNormalUser()) return true;
                    continue;
                }

                using (PasswordSetupForm s = new PasswordSetupForm(false))
                {
                    if (s.ShowDialog() != DialogResult.OK) continue;       // back to the question
                    if (AccessConfig.SetAdmin(s.NewPassword))
                    {
                        AccessConfig.StartInAdmin = true;                  // starts with admin mode on
                        return true;
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------------
    //  Minecraft Dirt Block Icon + Offline UUID helper
    // ------------------------------------------------------------------
    static class DirtIcon
    {
        public static readonly string IconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dirt.ico");

        public static Bitmap CreateDirtBitmap(int size)
        {
            Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            Color[] dirtPalette = new Color[]
            {
                Color.FromArgb(134, 96, 67),
                Color.FromArgb(121, 85, 58),
                Color.FromArgb(150, 109, 76),
                Color.FromArgb(104, 71, 47)
            };
            Color[] grassPalette = new Color[]
            {
                Color.FromArgb(92, 168, 56),
                Color.FromArgb(78, 148, 46),
                Color.FromArgb(110, 186, 68)
            };

            int grid = 16;
            float cell = size / (float)grid;
            int grassRows = Math.Max(2, grid / 4);

            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.None;

                int seed = 1337;
                for (int y = 0; y < grid; y++)
                {
                    for (int x = 0; x < grid; x++)
                    {
                        seed = (seed * 1103515245 + 12345) & 0x7fffffff;
                        Color c;
                        if (y < grassRows || (y == grassRows && (seed % 3 == 0) && (x % 2 == 0)))
                            c = grassPalette[seed % grassPalette.Length];
                        else
                            c = dirtPalette[seed % dirtPalette.Length];

                        using (SolidBrush b = new SolidBrush(c))
                        {
                            float rx = (float)Math.Floor(x * cell);
                            float ry = (float)Math.Floor(y * cell);
                            float rw = (float)Math.Ceiling((x + 1) * cell) - rx;
                            float rh = (float)Math.Ceiling((y + 1) * cell) - ry;
                            g.FillRectangle(b, rx, ry, rw, rh);
                        }
                    }
                }
            }
            return bmp;
        }

        public static string EnsureIconFile()
        {
            try
            {
                if (File.Exists(IconPath)) return IconPath;
                int[] sizes = new int[] { 16, 32, 48, 256 };
                List<byte[]> pngFrames = new List<byte[]>();
                foreach (int sz in sizes)
                {
                    using (Bitmap bm = CreateDirtBitmap(sz))
                    using (MemoryStream ms = new MemoryStream())
                    {
                        bm.Save(ms, ImageFormat.Png);
                        pngFrames.Add(ms.ToArray());
                    }
                }

                using (FileStream fs = new FileStream(IconPath, FileMode.Create, FileAccess.Write))
                using (BinaryWriter bw = new BinaryWriter(fs))
                {
                    bw.Write((ushort)0); // reserved
                    bw.Write((ushort)1); // ICO type
                    bw.Write((ushort)pngFrames.Count);

                    int offset = 6 + (16 * pngFrames.Count);
                    for (int i = 0; i < pngFrames.Count; i++)
                    {
                        int sz = sizes[i] >= 256 ? 0 : sizes[i];
                        bw.Write((byte)sz);
                        bw.Write((byte)sz);
                        bw.Write((byte)0);
                        bw.Write((byte)0);
                        bw.Write((ushort)1);
                        bw.Write((ushort)32);
                        bw.Write((uint)pngFrames[i].Length);
                        bw.Write((uint)offset);
                        offset += pngFrames[i].Length;
                    }

                    foreach (byte[] frame in pngFrames)
                        bw.Write(frame);
                }
                return IconPath;
            }
            catch
            {
                return null;
            }
        }

        public static Icon LoadFormIcon()
        {
            string path = EnsureIconFile();
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try { return new Icon(path); } catch { }
            }
            using (Bitmap bm = CreateDirtBitmap(32))
            {
                return Icon.FromHandle(bm.GetHicon());
            }
        }
    }

    static class OfflineAccount
    {
        public static string GetOfflineUuid(string username)
        {
            string user = string.IsNullOrWhiteSpace(username) ? "Player" : username.Trim();
            byte[] data = Encoding.UTF8.GetBytes("OfflinePlayer:" + user);
            byte[] hash;
            using (MD5 md5 = MD5.Create())
            {
                hash = md5.ComputeHash(data);
            }
            // Set UUID version 3 (name-based MD5) and RFC 4122 variant
            hash[6] = (byte)((hash[6] & 0x0f) | 0x30);
            hash[8] = (byte)((hash[8] & 0x3f) | 0x80);

            StringBuilder sb = new StringBuilder(32);
            for (int i = 0; i < hash.Length; i++)
                sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }

        public static string ApplyPlayerToCommand(string command, string username)
        {
            if (string.IsNullOrWhiteSpace(command)) return command;
            string cleanUser = string.IsNullOrWhiteSpace(username) ? "Player" : username.Trim();
            string uuid = GetOfflineUuid(cleanUser);

            string updated = Regex.Replace(
                command,
                @"(--username\s+)([^\s""]+|""[^""]*"")",
                m => m.Groups[1].Value + cleanUser,
                RegexOptions.IgnoreCase);

            updated = Regex.Replace(
                updated,
                @"(--uuid\s+)([^\s""]+|""[^""]*"")",
                m => m.Groups[1].Value + uuid,
                RegexOptions.IgnoreCase);

            return updated;
        }
    }

    // ------------------------------------------------------------------
    //  Theme, fonts, native helpers
    // ------------------------------------------------------------------
    static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(18, 20, 25);
        public static readonly Color Panel = Color.FromArgb(26, 29, 36);
        public static readonly Color Item = Color.FromArgb(34, 38, 47);
        public static readonly Color ItemHover = Color.FromArgb(46, 51, 63);
        public static readonly Color Border = Color.FromArgb(52, 58, 72);
        public static readonly Color Accent = Color.FromArgb(67, 160, 71);
        public static readonly Color Blue = Color.FromArgb(59, 130, 246);
        public static readonly Color Orange = Color.FromArgb(230, 140, 30);
        public static readonly Color Danger = Color.FromArgb(200, 62, 62);
        public static readonly Color Neutral = Color.FromArgb(56, 62, 76);
        public static readonly Color Disabled = Color.FromArgb(40, 44, 53);
        public static readonly Color Muted = Color.FromArgb(148, 156, 172);
    }

    static class Fx
    {
        public static readonly Font Button = new Font("Segoe UI Semibold", 10f);
        public static readonly Font ListItem = new Font("Segoe UI Semibold", 11f);
        public static readonly Font CardTitle = new Font("Segoe UI Semibold", 12f);
        public static readonly Font CardBody = new Font("Segoe UI", 9.5f);
    }

    // ------------------------------------------------------------------
    //  Detect Minecraft started by ANOTHER launcher (reads javaw.exe command line)
    // ------------------------------------------------------------------
    class McProc
    {
        public int Pid;
        public string CommandLine;
    }

    static class McDetector
    {
        public static List<McProc> Find()
        {
            List<McProc> res = new List<McProc>();
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'javaw.exe' OR Name = 'java.exe'"))
            using (ManagementObjectCollection c = s.Get())
            {
                foreach (ManagementBaseObject o in c)
                {
                    try
                    {
                        object cl = o["CommandLine"];
                        if (cl == null) continue;
                        string cmd = cl.ToString();
                        if (!LooksLikeMinecraft(cmd)) continue;
                        McProc p = new McProc();
                        p.Pid = Convert.ToInt32(o["ProcessId"]);
                        p.CommandLine = cmd;
                        res.Add(p);
                    }
                    finally { o.Dispose(); }
                }
            }
            return res;
        }

        // Every Minecraft client is started with --gameDir and --version.
        static bool LooksLikeMinecraft(string cmd)
        {
            string c = cmd.ToLowerInvariant();
            return c.Contains("--gamedir") && c.Contains("--version");
        }

        // Makes the captured command safe to store in a .bat file.
        public static string Sanitize(string cmd)
        {
            // never store the other launcher's real login token on disk
            string s = Regex.Replace(cmd, @"(--accessToken\s+)(""[^""]*""|\S+)", "${1}0", RegexOptions.IgnoreCase);
            s = s.Replace("%", "%%");
            return s.Trim();
        }

        public static string SuggestName(string cmd)
        {
            Match m = Regex.Match(cmd, @"--version\s+(""([^""]+)""|(\S+))", RegexOptions.IgnoreCase);
            string n = "Minecraft";
            if (m.Success) n = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            foreach (char ch in Path.GetInvalidFileNameChars()) n = n.Replace(ch.ToString(), "_");
            n = n.Trim();
            if (n.Length == 0) n = "Minecraft";

            string baseName = n;
            int i = 2;
            while (Store.Exists(n)) { n = baseName + " (" + i + ")"; i++; }
            return n;
        }
    }

    class McDetectedForm : Form
    {
        public McDetectedForm()
        {
            UI.Dialog(this, "Minecraft Detected", 520, 220);
            TopMost = true;

            Panel content = new Panel();
            content.Dock = DockStyle.Fill;
            content.BackColor = Theme.Bg;

            Label l1 = UI.Lbl("Minecraft Command Line Detected", 14f, Color.White, true);
            l1.Location = new Point(30, 30);
            Label l2 = UI.Lbl("Do You Want To Add It To Versions?", 11f, Theme.Muted, false);
            l2.Location = new Point(32, 72);

            content.Controls.Add(l1);
            content.Controls.Add(l2);

            FlowLayoutPanel row = UI.ButtonRow();
            ModernButton yes = UI.Btn("Yes", Theme.Accent, 100, 40);
            ModernButton no = UI.Btn("No", Theme.Neutral, 100, 40);
            yes.DialogResult = DialogResult.Yes;
            no.DialogResult = DialogResult.No;
            row.Controls.Add(yes);
            row.Controls.Add(no);

            Controls.Add(content);
            Controls.Add(row);
            AcceptButton = yes;
            CancelButton = no;
        }
    }

    static class Native
    {
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hWnd, string app, string idList);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        public static void DarkScroll(Control c)
        {
            Action apply = delegate
            {
                try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch { }
            };
            if (c.IsHandleCreated) apply();
            else c.HandleCreated += delegate { apply(); };
        }

        public static void Cue(TextBox t, string text)
        {
            Action apply = delegate
            {
                try { SendMessage(t.Handle, 0x1501, (IntPtr)1, text); } catch { }
            };
            if (t.IsHandleCreated) apply();
            else t.HandleCreated += delegate { apply(); };
        }
    }

    // ------------------------------------------------------------------
    //  Modern rounded button. Width automatically fits the text.
    // ------------------------------------------------------------------
    class ModernButton : Button
    {
        bool hovered;
        bool pressed;
        bool ghost;
        Color baseColor;

        public int MinWidth;
        public int DesignHeight;

        public Color BaseColor
        {
            get { return baseColor; }
            set { baseColor = value; Invalidate(); }
        }

        public bool Ghost
        {
            get { return ghost; }
            set { ghost = value; Invalidate(); }
        }

        public ModernButton(string text, Color color)
        {
            baseColor = color;
            Text = text;
            Font = Fx.Button;
            ForeColor = Color.White;
            BackColor = color;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
            Margin = new Padding(8, 4, 8, 4);
            MinWidth = 0;
            DesignHeight = 40;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            Size t = TextRenderer.MeasureText(Text ?? "", Font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            int w = Math.Max(UI.S(MinWidth), t.Width + UI.S(44));
            int h = Math.Max(UI.S(DesignHeight), t.Height + UI.S(14));
            return new Size(w, h);
        }

        public void FitToText()
        {
            AutoSize = false;
            Size = GetPreferredSize(Size.Empty);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            hovered = true; Invalidate(); base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hovered = false; pressed = false; Invalidate(); base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && Enabled) pressed = true;
            Invalidate(); base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            pressed = false; Invalidate(); base.OnMouseUp(e);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(UI.ParentBack(this)))
                e.Graphics.FillRectangle(b, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));

            UI.PaintParent(this, e.Graphics);
            Color fill;
            Color txt = Color.White;
            if (!Enabled)
            {
                fill = Theme.Disabled;
                txt = Color.FromArgb(130, 136, 148);
            }
            else if (ghost)
            {
                fill = pressed ? Theme.ItemHover : (hovered ? Theme.Item : Color.Empty);
                txt = hovered ? Color.White : Theme.Muted;
            }
            else
            {
                fill = pressed ? UI.Darken(baseColor, 20) : (hovered ? UI.Lighten(baseColor, 16) : baseColor);
            }

            int rad = Math.Min(Height / 2, UI.S(10));
            using (GraphicsPath path = UI.Round(r, rad))
            {
                if (!fill.IsEmpty)
                    using (SolidBrush b = new SolidBrush(fill))
                        e.Graphics.FillPath(b, path);

                if (Focused && ShowFocusCues && Enabled)
                    using (Pen p = new Pen(Color.FromArgb(150, 255, 255, 255), 1.5f))
                        e.Graphics.DrawPath(p, path);
            }

            TextRenderer.DrawText(e.Graphics, Text, Font,
                new Rectangle(UI.S(8), 0, Math.Max(0, Width - UI.S(16)), Height), txt,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    // ------------------------------------------------------------------
    //  Rounded card / input container
    // ------------------------------------------------------------------
    class RoundedPanel : Panel
    {
        public int Radius;
        public Color BorderColor = Color.Empty;

        public RoundedPanel()
        {
            Radius = UI.S(12);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(UI.ParentBack(this)))
                e.Graphics.FillRectangle(b, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
            UI.PaintParent(this, e.Graphics);
            using (GraphicsPath p = UI.Round(r, Radius))
            {
                using (SolidBrush b = new SolidBrush(BackColor))
                    e.Graphics.FillPath(b, p);
                if (!BorderColor.IsEmpty)
                    using (Pen pen = new Pen(BorderColor, 1f))
                        e.Graphics.DrawPath(pen, p);
            }
        }
    }

    // Small rounded pill label (admin badge)
    class PillLabel : Control
    {
        public Color Fill = Theme.Orange;

        public PillLabel()
        {
            Font = new Font("Segoe UI Semibold", 9f);
            ForeColor = Color.White;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(UI.ParentBack(this)))
                e.Graphics.FillRectangle(b, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
            UI.PaintParent(this, e.Graphics);
            using (GraphicsPath p = UI.Round(r, Height / 2))
            using (SolidBrush b = new SolidBrush(Fill))
                e.Graphics.FillPath(b, p);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    // Thin rounded progress bar
    class ModernProgress : Control
    {
        int val;

        public int Value
        {
            get { return val; }
            set { val = Math.Max(0, Math.Min(100, value)); Invalidate(); }
        }

        public ModernProgress()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(UI.ParentBack(this)))
                e.Graphics.FillRectangle(b, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            UI.PaintParent(this, e.Graphics);
            Rectangle track = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
            using (GraphicsPath p = UI.Round(track, Height / 2))
            using (SolidBrush b = new SolidBrush(Theme.Item))
                e.Graphics.FillPath(b, p);

            int fw = (int)(track.Width * (val / 100.0));
            if (fw > 1)
            {
                Rectangle fr = new Rectangle(0, 0, fw, track.Height);
                using (GraphicsPath p = UI.Round(fr, Height / 2))
                using (SolidBrush b = new SolidBrush(Theme.Accent))
                    e.Graphics.FillPath(b, p);
            }
        }
    }

    class DarkFlow : FlowLayoutPanel
    {
        public DarkFlow()
        {
            DoubleBuffered = true;
            Native.DarkScroll(this);
        }
    }

    // ------------------------------------------------------------------
    //  UI helpers
    // ------------------------------------------------------------------
    static class UI
    {
        static float scale = -1f;

        public static float Scale
        {
            get
            {
                if (scale < 0f)
                {
                    try
                    {
                        using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                            scale = g.DpiX / 96f;
                    }
                    catch { scale = 1f; }
                }
                return scale;
            }
        }

        public static int S(int px)
        {
            return (int)Math.Round(px * Scale);
        }

        public static Color ParentBack(Control c)
        {
            Control p = c.Parent;
            while (p != null && p.BackColor.A == 0) p = p.Parent;
            return p != null ? p.BackColor : Theme.Bg;
        }

        public static void PaintParent(Control c, Graphics g)
        {
            using (SolidBrush b = new SolidBrush(ParentBack(c)))
                g.FillRectangle(b, c.ClientRectangle);
        }

        public static Color Lighten(Color c, int amt)
        {
            return Color.FromArgb(Math.Min(255, c.R + amt), Math.Min(255, c.G + amt), Math.Min(255, c.B + amt));
        }

        public static Color Darken(Color c, int amt)
        {
            return Color.FromArgb(Math.Max(0, c.R - amt), Math.Max(0, c.G - amt), Math.Max(0, c.B - amt));
        }

        public static ModernButton Btn(string text, Color back, int minWidth, int height)
        {
            ModernButton b = new ModernButton(text, back);
            b.MinWidth = minWidth;
            b.DesignHeight = height;
            b.Size = b.GetPreferredSize(Size.Empty);
            return b;
        }

        public static Label Lbl(string text, float size, Color color, bool bold)
        {
            return Lbl(text, size, color, bold, Color.Transparent);
        }

        public static Label Lbl(string text, float size, Color color, bool bold, Color back)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.ForeColor = color;
            l.BackColor = back;
            l.Font = new Font(bold ? "Segoe UI Semibold" : "Segoe UI", size);
            return l;
        }

        public static TextBox Txt(bool multiline)
        {
            TextBox t = new TextBox();
            t.BackColor = Theme.Item;
            t.ForeColor = Color.White;
            t.BorderStyle = BorderStyle.FixedSingle;
            t.Font = multiline ? new Font("Consolas", 10f) : new Font("Segoe UI", 11f);
            if (multiline)
            {
                t.Multiline = true;
                t.ScrollBars = ScrollBars.Vertical;
                t.AcceptsReturn = true;
                t.WordWrap = true;
                Native.DarkScroll(t);
            }
            t.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.Control && e.KeyCode == Keys.A)
                {
                    t.SelectAll();
                    e.SuppressKeyPress = true;
                    e.Handled = true;
                }
            };
            return t;
        }

        public static RoundedPanel Field(TextBox t, bool multiline, int height)
        {
            RoundedPanel p = new RoundedPanel();
            p.Radius = S(10);
            p.BackColor = Theme.Item;
            p.BorderColor = Theme.Border;
            p.Height = height;
            p.Padding = multiline ? new Padding(12, 10, 6, 10) : new Padding(12, 9, 12, 0);
            t.BorderStyle = BorderStyle.None;
            t.BackColor = Theme.Item;
            t.Dock = DockStyle.Fill;
            t.Enter += delegate { p.BorderColor = Theme.Accent; p.Invalidate(); };
            t.Leave += delegate { p.BorderColor = Theme.Border; p.Invalidate(); };
            p.Click += delegate { t.Focus(); };
            p.Controls.Add(t);
            return p;
        }

        public static void StyleCombo(ComboBox c)
        {
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.FlatStyle = FlatStyle.Flat;
            c.BackColor = Theme.Item;
            c.ForeColor = Color.White;
            c.Font = new Font("Segoe UI", 10f);
            c.DrawMode = DrawMode.OwnerDrawFixed;
            c.ItemHeight = S(24);
            c.DrawItem += delegate (object s, DrawItemEventArgs e)
            {
                if (e.Index < 0) return;
                bool sel = (e.State & DrawItemState.Selected) != 0 &&
                           (e.State & DrawItemState.ComboBoxEdit) == 0;
                using (SolidBrush b = new SolidBrush(sel ? Theme.Accent : Theme.Item))
                    e.Graphics.FillRectangle(b, e.Bounds);
                TextRenderer.DrawText(e.Graphics, c.Items[e.Index].ToString(), c.Font,
                    new Rectangle(e.Bounds.X + 8, e.Bounds.Y, e.Bounds.Width - 10, e.Bounds.Height),
                    Color.White, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            };
        }

        public static void Dialog(Form f, string title, int w, int h)
        {
            f.Text = title;
            f.Icon = DirtIcon.LoadFormIcon();
            f.AutoScaleDimensions = new SizeF(96F, 96F);
            f.AutoScaleMode = AutoScaleMode.Dpi;
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.MaximizeBox = false;
            f.MinimizeBox = false;
            f.ShowInTaskbar = false;
            f.StartPosition = FormStartPosition.CenterParent;
            f.ClientSize = new Size(w, h);
            f.BackColor = Theme.Bg;
            f.ForeColor = Color.White;
            f.Font = new Font("Segoe UI", 10f);
        }

        public static FlowLayoutPanel ButtonRow()
        {
            FlowLayoutPanel f = new FlowLayoutPanel();
            f.Dock = DockStyle.Bottom;
            f.Height = 68;
            f.FlowDirection = FlowDirection.RightToLeft;
            f.WrapContents = false;
            f.Padding = new Padding(20, 10, 20, 10);
            f.BackColor = Theme.Panel;
            return f;
        }

        public static GraphicsPath Round(Rectangle r, int rad)
        {
            GraphicsPath p = new GraphicsPath();
            int d = Math.Max(2, Math.Min(rad * 2, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static Bitmap CreatePlaceholder(string title, int size)
        {
            Bitmap bmp = new Bitmap(size, size);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath p = Round(new Rectangle(0, 0, size - 1, size - 1), size / 6))
                using (Brush b = new SolidBrush(Color.FromArgb(48, 54, 68)))
                    g.FillPath(b, p);

                string letter = string.IsNullOrWhiteSpace(title) ? "M" : title.Trim().Substring(0, 1).ToUpperInvariant();
                using (Font f = new Font("Segoe UI Semibold", Math.Max(12f, size * 0.26f)))
                    TextRenderer.DrawText(g, letter, f, new Rectangle(0, 0, size, size), Theme.Accent,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            return bmp;
        }

        public static Bitmap RoundImage(Image src, int size)
        {
            Bitmap bmp = new Bitmap(size, size);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                using (GraphicsPath p = Round(new Rectangle(0, 0, size - 1, size - 1), size / 6))
                {
                    g.SetClip(p);
                    g.DrawImage(src, new Rectangle(0, 0, size, size));
                }
            }
            return bmp;
        }
    }

    // ------------------------------------------------------------------
    //  Version storage + Automatic .minecraft folder paths
    // ------------------------------------------------------------------
    static class Store
    {
        public static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        public static readonly string Dir = Path.Combine(BaseDir, "versions");

        public static string DotMinecraftDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft"); }
        }

        public static string GetTargetFolderForProjectType(string projectType)
        {
            return LauncherSettings.GetDirectory(projectType);
        }

        public static string PathOf(string name)
        {
            return Path.Combine(Dir, name + ".bat");
        }

        public static bool Exists(string name)
        {
            return File.Exists(PathOf(name));
        }

        public static List<string> Names()
        {
            Directory.CreateDirectory(Dir);
            List<string> list = Directory.GetFiles(Dir, "*.bat")
                .Select(f => Path.GetFileNameWithoutExtension(f)).ToList();
            list.Sort(Natural);
            return list;
        }

        public static string ReadCommand(string name)
        {
            string[] lines = File.ReadAllLines(PathOf(name), Encoding.Default);
            int skip = 0;
            if (lines.Length > 0 && lines[0].Trim().Equals("@echo off", StringComparison.OrdinalIgnoreCase))
                skip = 1;
            return string.Join(Environment.NewLine, lines.Skip(skip).ToArray());
        }

        public static void Write(string name, string command)
        {
            Directory.CreateDirectory(Dir);
            string text = "@echo off" + Environment.NewLine + command + Environment.NewLine;
            File.WriteAllText(PathOf(name), text, Encoding.Default);
        }

        public static int Natural(string a, string b)
        {
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
                {
                    int si = i, sj = j;
                    while (i < a.Length && char.IsDigit(a[i])) i++;
                    while (j < b.Length && char.IsDigit(b[j])) j++;
                    string x = a.Substring(si, i - si).TrimStart('0');
                    string y = b.Substring(sj, j - sj).TrimStart('0');
                    if (x.Length != y.Length) return x.Length - y.Length;
                    int c = string.CompareOrdinal(x, y);
                    if (c != 0) return c;
                }
                else
                {
                    int c = char.ToLowerInvariant(a[i]).CompareTo(char.ToLowerInvariant(b[j]));
                    if (c != 0) return c;
                    i++; j++;
                }
            }
            return (a.Length - i) - (b.Length - j);
        }
    }

    // ------------------------------------------------------------------
    //  Modrinth API client + .webp support via WIC BitmapDecoder
    // ------------------------------------------------------------------
    // ------------------------------------------------------------------
    //  Per-version folders: read the version's command line, find its
    //  ".minecraft" folder (or --gameDir), and use mods / shaderpacks /
    //  resourcepacks / modpacks inside it (created if missing).
    // ------------------------------------------------------------------
    static class VersionPaths
    {
        public static string SubFolderFor(string projectType)
        {
            string pt = (projectType ?? "mod").ToLowerInvariant();
            if (pt == "resourcepack") return "resourcepacks";
            if (pt == "shader") return "shaderpacks";
            if (pt == "modpack") return "modpacks";
            return "mods";
        }

        static string Clean(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim().Trim('"').Replace("%%", "%");
            try { s = Environment.ExpandEnvironmentVariables(s); } catch { }
            s = s.Replace('/', '\\');
            try
            {
                if (!Path.IsPathRooted(s)) s = Path.Combine(Store.BaseDir, s);
                s = Path.GetFullPath(s);
            }
            catch { return null; }
            return s.TrimEnd('\\');
        }

        // Returns the path cut at the ".minecraft" folder, or null if there is none.
        static string CutAtDotMinecraft(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string p = path.Replace('/', '\\');
            int from = 0;
            while (true)
            {
                int idx = p.IndexOf("\\.minecraft", from, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return null;
                int end = idx + "\\.minecraft".Length;
                if (end == p.Length || p[end] == '\\') return p.Substring(0, end);
                from = end;
            }
        }

        public static string GetGameDir(string command)
        {
            string gameDir = null;
            if (!string.IsNullOrWhiteSpace(command))
            {
                // 1) --gameDir is used exactly as written, e.g.
                //    F:\Minecraft\.minecraft\versions\Finny  ->  ...\versions\Finny\mods
                Match m = Regex.Match(command, @"--?gameDir\s+(?:""([^""]*)""|(\S+))", RegexOptions.IgnoreCase);
                if (m.Success)
                    gameDir = Clean(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                if (gameDir != null) return gameDir;

                // 2) no gameDir: find the version's jar, e.g. ...\versions\Name\Name.jar -> ...\versions\Name
                Match jar = Regex.Match(command,
                    @"([A-Za-z]:[\\/][^""\r\n]*?[\\/]versions[\\/][^\\/""\r\n]+)[\\/][^\\/""\r\n]+\.jar",
                    RegexOptions.IgnoreCase);
                if (jar.Success)
                {
                    string jd = Clean(jar.Groups[1].Value);
                    if (jd != null) return jd;
                }

                // 3) last resort: the .minecraft folder found anywhere in the command
                foreach (Match pm in Regex.Matches(command,
                    @"[A-Za-z]:[\\/][^""\r\n]*?[\\/]\.minecraft(?=[\\/""\s]|$)", RegexOptions.IgnoreCase))
                {
                    string cand = Clean(pm.Value);
                    if (cand != null) return cand;
                }
            }
            return Store.DotMinecraftDir;
        }

        // Folder for a given launcher version + content type. Creates it if missing.
        public static string GetTargetFolder(string versionName, string projectType)
        {
            string cmd = "";
            try { if (!string.IsNullOrEmpty(versionName)) cmd = Store.ReadCommand(versionName); } catch { }
            string dir = Path.Combine(GetGameDir(cmd), SubFolderFor(projectType));
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    // ------------------------------------------------------------------
    //  Detects the Minecraft version + mod loader of a launcher version.
    //  1) from its command line  2) fallback: from its name ("Fabric 26.3")
    // ------------------------------------------------------------------
    static class VersionDetector
    {
        static readonly Regex NumRegex = new Regex(@"(?<![\d.])\d+\.\d+(?:\.\d+)?(?![\d.])", RegexOptions.Compiled);

        static string ArgValue(string cmd, string arg)
        {
            Match m = Regex.Match(cmd, Regex.Escape(arg) + @"\s+(?:""([^""]*)""|(\S+))", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        }

        static void AddNumbers(string text, List<string> into)
        {
            if (string.IsNullOrEmpty(text)) return;
            foreach (Match m in NumRegex.Matches(text))
                if (!into.Contains(m.Value)) into.Add(m.Value);
        }

        static string LoaderFrom(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string t = text.ToLowerInvariant();
            if (t.Contains("neoforge")) return "neoforge";
            if (t.Contains("quilt")) return "quilt";
            if (t.Contains("fabric")) return "fabric";
            if (t.Contains("forge")) return "forge";
            return null;
        }

        public static void Detect(string versionName, out List<string> mcCandidates, out string loader)
        {
            mcCandidates = new List<string>();
            loader = null;

            string cmd = "";
            try { cmd = Store.ReadCommand(versionName) ?? ""; } catch { }

            if (cmd.Length > 0)
            {
                string fmlMc = ArgValue(cmd, "--fml.mcVersion");
                string ver = ArgValue(cmd, "--version");
                string launchTarget = ArgValue(cmd, "--launchTarget");

                // ---- Minecraft version candidates (best sources first) ----
                AddNumbers(fmlMc, mcCandidates);
                AddNumbers(ver, mcCandidates);
                Match vf = Regex.Match(cmd, @"[\\/]versions[\\/]([^\\/""\s]+)", RegexOptions.IgnoreCase);
                if (vf.Success) AddNumbers(vf.Groups[1].Value, mcCandidates);

                // ---- loader ----
                loader = LoaderFrom((ver ?? "") + " " + (launchTarget ?? ""));
                if (loader == null) loader = LoaderFrom(cmd);
            }

            // ---- fallback: the version's name, e.g. "Fabric 26.3" ----
            AddNumbers(versionName, mcCandidates);
            if (loader == null) loader = LoaderFrom(versionName);
        }

        // Picks the most likely Minecraft version out of the candidates.
        public static string PickBest(List<string> candidates, List<string> known)
        {
            foreach (string c in candidates)
                foreach (string k in known)
                    if (string.Equals(c, k, StringComparison.OrdinalIgnoreCase)) return k;

            foreach (string c in candidates)
                if (c.StartsWith("1.")) return c;
            foreach (string c in candidates)
            {
                int major;
                if (int.TryParse(c.Split('.')[0], out major) && major >= 26) return c;
            }
            return candidates.Count > 0 ? candidates[0] : null;
        }
    }

    class ModSearchPage
    {
        public List<ModSearchItem> Items = new List<ModSearchItem>();
        public int Total;
    }

    class ModSearchItem
    {
        public string ProjectId { get; set; }
        public string Slug { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public string IconUrl { get; set; }
        public string Author { get; set; }
        public string ProjectType { get; set; }
    }

    class ModDepInfo
    {
        public string ProjectId { get; set; }
        public string DependencyType { get; set; }
        public string ResolvedName { get; set; }
        public string DownloadUrl { get; set; }
        public string FileName { get; set; }
    }

    class ModVersionMatch
    {
        public string VersionId { get; set; }
        public string Name { get; set; }
        public string VersionNumber { get; set; }
        public string DownloadUrl { get; set; }
        public string FileName { get; set; }
        public List<ModDepInfo> Dependencies { get; set; }
    }

    static class ModrinthApi
    {
        static readonly Regex ReleaseVersionRegex = new Regex(@"^\d+\.\d+(\.\d+)?$", RegexOptions.Compiled);

        static WebClient MakeClient()
        {
            WebClient wc = new WebClient();
            wc.Encoding = Encoding.UTF8;
            wc.Headers.Add("User-Agent", "FinnyLauncher/1.0 (windows-desktop)");
            return wc;
        }

        public static async Task<string> GetJsonAsync(string url)
        {
            using (WebClient wc = MakeClient())
            {
                return await wc.DownloadStringTaskAsync(url);
            }
        }

        public static async Task<Image> DownloadIconSafeAsync(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            try
            {
                using (WebClient wc = MakeClient())
                {
                    byte[] bytes = await wc.DownloadDataTaskAsync(url);
                    if (bytes == null || bytes.Length < 12) return null;

                    try
                    {
                        using (MemoryStream ms = new MemoryStream(bytes))
                        using (Image raw = Image.FromStream(ms))
                        {
                            return new Bitmap(raw);
                        }
                    }
                    catch
                    {
                        return DecodeWithWic(bytes);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        static Bitmap DecodeWithWic(byte[] bytes)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream(bytes))
                {
                    BitmapDecoder decoder = BitmapDecoder.Create(
                        ms,
                        BitmapCreateOptions.PreservePixelFormat,
                        BitmapCacheOption.OnLoad);

                    if (decoder == null || decoder.Frames == null || decoder.Frames.Count == 0)
                        return null;

                    BitmapFrame frame = decoder.Frames[0];
                    FormatConvertedBitmap conv = new FormatConvertedBitmap();
                    conv.BeginInit();
                    conv.Source = frame;
                    conv.DestinationFormat = System.Windows.Media.PixelFormats.Bgra32;
                    conv.EndInit();
                    conv.Freeze();

                    int w = conv.PixelWidth;
                    int h = conv.PixelHeight;
                    if (w <= 0 || h <= 0) return null;

                    Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                    BitmapData data = bmp.LockBits(
                        new Rectangle(0, 0, w, h),
                        ImageLockMode.WriteOnly,
                        PixelFormat.Format32bppArgb);

                    conv.CopyPixels(
                        System.Windows.Int32Rect.Empty,
                        data.Scan0,
                        data.Stride * h,
                        data.Stride);

                    bmp.UnlockBits(data);
                    return bmp;
                }
            }
            catch
            {
                return null;
            }
        }

        public static async Task DownloadFileAsync(string url, string destPath)
        {
            using (WebClient wc = MakeClient())
            {
                await wc.DownloadFileTaskAsync(new Uri(url), destPath);
            }
        }

        public static async Task<List<ModSearchItem>> SearchProjectsAsync(string projectType, string query)
        {
            ModSearchPage page = await SearchProjectsPageAsync(projectType, query, 0);
            return page.Items;
        }

        // One page (25 results) of Modrinth search starting at "offset", plus the total number of hits.
        public static async Task<ModSearchPage> SearchProjectsPageAsync(string projectType, string query, int offset)
        {
            string pt = string.IsNullOrWhiteSpace(projectType) ? "mod" : projectType.Trim().ToLowerInvariant();
            string q = string.IsNullOrWhiteSpace(query) ? "" : Uri.EscapeDataString(query.Trim());
            string url = "https://api.modrinth.com/v2/search?limit=25&offset=" + Math.Max(0, offset) +
                         "&facets=[[\"project_type:" + pt + "\"]]&query=" + q;
            string json = await GetJsonAsync(url);

            JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            Dictionary<string, object> root = ser.Deserialize<Dictionary<string, object>>(json);
            ArrayList hits = root != null && root.ContainsKey("hits") ? root["hits"] as ArrayList : null;

            ModSearchPage page = new ModSearchPage();
            if (root != null && root.ContainsKey("total_hits") && root["total_hits"] != null)
            {
                try { page.Total = Convert.ToInt32(root["total_hits"]); } catch { }
            }
            if (hits == null) return page;

            foreach (object obj in hits)
            {
                Dictionary<string, object> d = obj as Dictionary<string, object>;
                if (d == null) continue;

                page.Items.Add(new ModSearchItem
                {
                    ProjectId = Str(d, "project_id"),
                    Slug = Str(d, "slug"),
                    Title = Str(d, "title"),
                    Description = Str(d, "description"),
                    IconUrl = Str(d, "icon_url"),
                    Author = Str(d, "author"),
                    ProjectType = pt
                });
            }
            return page;
        }

        public static async Task<List<Dictionary<string, object>>> GetProjectVersionsRawAsync(string projectIdOrSlug)
        {
            string url = "https://api.modrinth.com/v2/project/" + Uri.EscapeDataString(projectIdOrSlug) + "/version";
            string json = await GetJsonAsync(url);
            JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            ArrayList arr = ser.Deserialize<ArrayList>(json);
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            if (arr == null) return list;
            foreach (object item in arr)
            {
                Dictionary<string, object> dict = item as Dictionary<string, object>;
                if (dict != null) list.Add(dict);
            }
            return list;
        }

        public static bool IsReleaseVersion(string version)
        {
            return !string.IsNullOrWhiteSpace(version) && ReleaseVersionRegex.IsMatch(version.Trim());
        }

        public static void ExtractOptions(List<Dictionary<string, object>> rawVersions, out List<string> mcVersions, out List<string> loaders)
        {
            HashSet<string> vSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> lSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Dictionary<string, object> ver in rawVersions)
            {
                ArrayList gv = ver.ContainsKey("game_versions") ? ver["game_versions"] as ArrayList : null;
                ArrayList ld = ver.ContainsKey("loaders") ? ver["loaders"] as ArrayList : null;

                bool hasRelease = false;
                if (gv != null)
                {
                    foreach (object x in gv)
                    {
                        if (x == null) continue;
                        string vStr = x.ToString().Trim();
                        if (IsReleaseVersion(vStr))
                        {
                            vSet.Add(vStr);
                            hasRelease = true;
                        }
                    }
                }

                if (hasRelease && ld != null)
                {
                    foreach (object x in ld)
                        if (x != null) lSet.Add(x.ToString().ToLowerInvariant());
                }
            }

            mcVersions = vSet.ToList();
            mcVersions.Sort((a, b) => Store.Natural(b, a));

            loaders = lSet.OrderBy(x => x).ToList();
            if (loaders.Count == 0)
            {
                loaders.AddRange(new[] { "fabric", "forge", "neoforge", "quilt", "minecraft" });
            }
        }

        public static ModVersionMatch FindMatch(List<Dictionary<string, object>> rawVersions, string mcVersion, string loader)
        {
            foreach (Dictionary<string, object> ver in rawVersions)
            {
                ArrayList gv = ver.ContainsKey("game_versions") ? ver["game_versions"] as ArrayList : null;
                ArrayList ld = ver.ContainsKey("loaders") ? ver["loaders"] as ArrayList : null;

                bool versionOk = gv != null && gv.Cast<object>().Any(x => x != null && string.Equals(x.ToString(), mcVersion, StringComparison.OrdinalIgnoreCase));
                bool loaderOk = (ld == null || ld.Count == 0) ||
                    ld.Cast<object>().Any(x => x != null && string.Equals(x.ToString(), loader, StringComparison.OrdinalIgnoreCase));

                if (!versionOk || !loaderOk) continue;

                ArrayList files = ver.ContainsKey("files") ? ver["files"] as ArrayList : null;
                if (files == null || files.Count == 0) continue;

                Dictionary<string, object> chosenFile = files[0] as Dictionary<string, object>;
                foreach (object fObj in files)
                {
                    Dictionary<string, object> fDict = fObj as Dictionary<string, object>;
                    if (fDict != null && fDict.ContainsKey("primary") && fDict["primary"] is bool && (bool)fDict["primary"])
                    {
                        chosenFile = fDict;
                        break;
                    }
                }

                List<ModDepInfo> deps = new List<ModDepInfo>();
                ArrayList rawDeps = ver.ContainsKey("dependencies") ? ver["dependencies"] as ArrayList : null;
                if (rawDeps != null)
                {
                    foreach (object dObj in rawDeps)
                    {
                        Dictionary<string, object> dd = dObj as Dictionary<string, object>;
                        if (dd == null) continue;
                        string depType = Str(dd, "dependency_type");
                        string depProj = Str(dd, "project_id");
                        deps.Add(new ModDepInfo
                        {
                            ProjectId = depProj,
                            DependencyType = string.IsNullOrEmpty(depType) ? "unknown" : depType,
                            ResolvedName = string.IsNullOrEmpty(depProj) ? "External / Versioned" : depProj
                        });
                    }
                }

                return new ModVersionMatch
                {
                    VersionId = Str(ver, "id"),
                    Name = Str(ver, "name"),
                    VersionNumber = Str(ver, "version_number"),
                    DownloadUrl = chosenFile != null ? Str(chosenFile, "url") : "",
                    FileName = chosenFile != null ? Str(chosenFile, "filename") : "",
                    Dependencies = deps
                };
            }
            return null;
        }

        public static async Task ResolveDependenciesAsync(ModVersionMatch match, string mcVersion, string loader)
        {
            if (match == null || match.Dependencies == null) return;
            foreach (ModDepInfo dep in match.Dependencies)
            {
                if (string.IsNullOrWhiteSpace(dep.ProjectId)) continue;
                try
                {
                    string projJson = await GetJsonAsync("https://api.modrinth.com/v2/project/" + Uri.EscapeDataString(dep.ProjectId));
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    Dictionary<string, object> pDict = ser.Deserialize<Dictionary<string, object>>(projJson);
                    string pTitle = pDict != null ? Str(pDict, "title") : "";
                    if (!string.IsNullOrEmpty(pTitle)) dep.ResolvedName = pTitle;

                    List<Dictionary<string, object>> depVers = await GetProjectVersionsRawAsync(dep.ProjectId);
                    ModVersionMatch depMatch = FindMatch(depVers, mcVersion, loader);
                    if (depMatch != null && !string.IsNullOrEmpty(depMatch.DownloadUrl) && !string.IsNullOrEmpty(depMatch.FileName))
                    {
                        dep.DownloadUrl = depMatch.DownloadUrl;
                        dep.FileName = depMatch.FileName;
                    }
                }
                catch { }
            }
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return "";
            return d[key].ToString();
        }
    }

    // ------------------------------------------------------------------
    //  Double-buffered, dark-scrollbar list box
    // ------------------------------------------------------------------
    class BufferedList : ListBox
    {
        public BufferedList()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            Native.DarkScroll(this);
        }
    }

    // ------------------------------------------------------------------
    //  Installed content: scanning a folder + enabling/disabling items
    //  (disabled = file/folder name ends with ".disabled")
    // ------------------------------------------------------------------
    class InstalledEntry
    {
        public string FullPath;
        public string DisplayName;
        public bool Enabled;
        public bool IsDir;
        public long Size;
    }

    static class InstalledScanner
    {
        const string DisabledExt = ".disabled";

        public static List<InstalledEntry> Scan(string dir, string projectType)
        {
            List<InstalledEntry> list = new List<InstalledEntry>();
            if (!Directory.Exists(dir)) return list;
            bool modsOnly = !(projectType == "resourcepack" || projectType == "shader" || projectType == "modpack");

            foreach (string f in Directory.GetFiles(dir))
            {
                try
                {
                    if ((File.GetAttributes(f) & FileAttributes.Hidden) != 0) continue;
                    string name = Path.GetFileName(f);
                    bool disabled = name.EndsWith(DisabledExt, StringComparison.OrdinalIgnoreCase);
                    string baseName = disabled ? name.Substring(0, name.Length - DisabledExt.Length) : name;
                    if (modsOnly && !baseName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;

                    InstalledEntry e = new InstalledEntry();
                    e.FullPath = f;
                    e.DisplayName = baseName;
                    e.Enabled = !disabled;
                    e.IsDir = false;
                    e.Size = new FileInfo(f).Length;
                    list.Add(e);
                }
                catch { }
            }

            if (!modsOnly)
            {
                foreach (string d in Directory.GetDirectories(dir))
                {
                    try
                    {
                        string name = Path.GetFileName(d);
                        if (name.StartsWith(".")) continue;
                        bool disabled = name.EndsWith(DisabledExt, StringComparison.OrdinalIgnoreCase);
                        InstalledEntry e = new InstalledEntry();
                        e.FullPath = d;
                        e.DisplayName = disabled ? name.Substring(0, name.Length - DisabledExt.Length) : name;
                        e.Enabled = !disabled;
                        e.IsDir = true;
                        list.Add(e);
                    }
                    catch { }
                }
            }

            list.Sort((a, b) => Store.Natural(a.DisplayName, b.DisplayName));
            return list;
        }

        // Renames the item to enable/disable it. Returns the new path.
        public static string SetEnabled(InstalledEntry e, bool enable)
        {
            string current = e.FullPath;
            string target;
            if (enable)
            {
                if (!current.EndsWith(DisabledExt, StringComparison.OrdinalIgnoreCase)) return current;
                target = current.Substring(0, current.Length - DisabledExt.Length);
            }
            else
            {
                if (current.EndsWith(DisabledExt, StringComparison.OrdinalIgnoreCase)) return current;
                target = current + DisabledExt;
            }

            if (File.Exists(target) || Directory.Exists(target))
                throw new IOException("An item with the name \"" + Path.GetFileName(target) + "\" already exists.");

            if (e.IsDir) Directory.Move(current, target);
            else File.Move(current, target);
            return target;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            return (bytes / (1024.0 * 1024.0)).ToString("0.#") + " MB";
        }
    }

    // Modern on/off switch
    class ToggleSwitch : Control
    {
        bool on;
        public event EventHandler Toggled;

        public bool Checked
        {
            get { return on; }
            set { on = value; Invalidate(); }
        }

        public ToggleSwitch()
        {
            Size = new Size(UI.S(52), UI.S(28));
            Cursor = Cursors.Hand;
            TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(UI.ParentBack(this)))
                e.Graphics.FillRectangle(b, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            UI.PaintParent(this, e.Graphics);
            Rectangle track = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
            using (GraphicsPath p = UI.Round(track, Height / 2))
            using (SolidBrush b = new SolidBrush(on ? Theme.Accent : Color.FromArgb(78, 85, 102)))
                e.Graphics.FillPath(b, p);

            int pad = UI.S(3);
            int d = Math.Max(4, track.Height - pad * 2);
            int x = on ? track.Width - pad - d : pad;
            using (SolidBrush kb = new SolidBrush(Color.White))
                e.Graphics.FillEllipse(kb, x, pad, d, d);
        }

        protected override void OnClick(EventArgs e)
        {
            on = !on;
            Invalidate();
            base.OnClick(e);
            if (Toggled != null) Toggled(this, EventArgs.Empty);
        }
    }

    // ------------------------------------------------------------------
    //  Access mode (normal user / internet cafe administrator) + saved password
    // ------------------------------------------------------------------
    static class AccessConfig
    {
        static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FinnyLauncher");
        static readonly string FilePath = Path.Combine(Dir, "access.json");
        const int Iterations = 20000;

        public static bool Configured;     // the first-run question has been answered
        public static bool NormalUser;     // no admin mode, no password: everything is unlocked
        public static bool StartInAdmin;   // true right after the administrator set the password
        static byte[] salt;
        static byte[] hash;

        public static void Load()
        {
            Configured = false;
            NormalUser = false;
            try
            {
                if (!File.Exists(FilePath)) return;
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(
                    File.ReadAllText(FilePath, Encoding.UTF8));
                if (d == null || !d.ContainsKey("mode")) return;
                string mode = Convert.ToString(d["mode"]);
                if (mode == "normal")
                {
                    NormalUser = true;
                    Configured = true;
                    return;
                }
                if (mode == "admin" && d.ContainsKey("salt") && d.ContainsKey("hash"))
                {
                    salt = Convert.FromBase64String(Convert.ToString(d["salt"]));
                    hash = Convert.FromBase64String(Convert.ToString(d["hash"]));
                    Configured = salt.Length > 0 && hash.Length > 0;
                }
            }
            catch { Configured = false; NormalUser = false; }
        }

        static byte[] Derive(string password, byte[] s)
        {
            using (System.Security.Cryptography.Rfc2898DeriveBytes k =
                new System.Security.Cryptography.Rfc2898DeriveBytes(password ?? "", s, Iterations))
                return k.GetBytes(32);
        }

        public static bool Verify(string password)
        {
            if (NormalUser || salt == null || hash == null) return false;
            byte[] h = Derive(password, salt);
            if (h.Length != hash.Length) return false;
            int diff = 0;
            for (int i = 0; i < h.Length; i++) diff |= h[i] ^ hash[i];
            return diff == 0;
        }

        static bool Write(string mode, byte[] s, byte[] h)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["mode"] = mode;
                if (s != null) d["salt"] = Convert.ToBase64String(s);
                if (h != null) d["hash"] = Convert.ToBase64String(h);
                JavaScriptSerializer ser = new JavaScriptSerializer();
                File.WriteAllText(FilePath, ser.Serialize(d), Encoding.UTF8);
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Couldn't save the access settings:\n" + ex.Message,
                    "Minecraft Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        // Saves a new administrator password (used for first-time setup and for changing it).
        public static bool SetAdmin(string password)
        {
            byte[] s = new byte[16];
            using (System.Security.Cryptography.RNGCryptoServiceProvider rng =
                new System.Security.Cryptography.RNGCryptoServiceProvider())
                rng.GetBytes(s);
            byte[] h = Derive(password, s);
            if (!Write("admin", s, h)) return false;
            salt = s;
            hash = h;
            Configured = true;
            NormalUser = false;
            return true;
        }

        public static bool SetNormalUser()
        {
            if (!Write("normal", null, null)) return false;
            salt = null;
            hash = null;
            Configured = true;
            NormalUser = true;
            return true;
        }
    }

    class ModeChoiceForm : Form
    {
        public const int Administrator = 1;
        public const int Normal = 2;
        public int Choice = 0;

        public ModeChoiceForm()
        {
            UI.Dialog(this, "Welcome", 700, 230);
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;

            Panel content = new Panel();
            content.Dock = DockStyle.Fill;
            content.BackColor = Theme.Bg;

            Label l1 = UI.Lbl("Are You A Normal User Or An Internet Cafe's Administrator?", 13f, Color.White, true);
            l1.Location = new Point(28, 30);
            Label l2 = UI.Lbl("Administrators protect admin mode with a password. Normal users get every feature with no password.",
                9.5f, Theme.Muted, false);
            l2.Location = new Point(30, 72);
            content.Controls.Add(l1);
            content.Controls.Add(l2);

            FlowLayoutPanel row = UI.ButtonRow();
            ModernButton normal = UI.Btn("Normal User", Theme.Neutral, 170, 42);
            ModernButton admin = UI.Btn("Internet Cafe Administrator", Theme.Accent, 270, 42);
            normal.Click += delegate { Choice = Normal; DialogResult = DialogResult.OK; };
            admin.Click += delegate { Choice = Administrator; DialogResult = DialogResult.OK; };
            row.Controls.Add(normal);
            row.Controls.Add(admin);

            Controls.Add(content);
            Controls.Add(row);
        }
    }

    // Set a new admin password, or change the existing one (asks for the current password first).
    class PasswordSetupForm : Form
    {
        TextBox txtOld, txtNew, txtConfirm;
        Label err;

        public string NewPassword { get { return txtNew.Text; } }

        public PasswordSetupForm(bool change)
        {
            UI.Dialog(this, change ? "Change Password" : "Set Admin Password", 440, change ? 392 : 320);
            if (!change)
            {
                StartPosition = FormStartPosition.CenterScreen;
                ShowInTaskbar = true;
            }

            Panel content = new Panel();
            content.Dock = DockStyle.Fill;
            content.BackColor = Theme.Bg;

            Label title = UI.Lbl(change ? "Change password" : "Set a password", 15f, Color.White, true);
            title.Location = new Point(28, 22);
            Label sub = UI.Lbl(change ? "Enter your current password, then choose a new one."
                                      : "You will need it to turn on admin mode.",
                9.5f, Theme.Muted, false);
            sub.Location = new Point(30, 52);
            content.Controls.Add(title);
            content.Controls.Add(sub);

            int y = 86;
            if (change) txtOld = AddField(content, "CURRENT PASSWORD", ref y);
            txtNew = AddField(content, "NEW PASSWORD", ref y);
            txtConfirm = AddField(content, "CONFIRM NEW PASSWORD", ref y);

            err = UI.Lbl("", 9.5f, Color.FromArgb(235, 90, 90), false);
            err.Location = new Point(30, y - 2);
            content.Controls.Add(err);

            FlowLayoutPanel row = UI.ButtonRow();
            ModernButton ok = UI.Btn("Save", Theme.Accent, 110, 40);
            ModernButton cancel = UI.Btn("Cancel", Theme.Neutral, 100, 40);
            cancel.DialogResult = DialogResult.Cancel;
            row.Controls.Add(ok);
            row.Controls.Add(cancel);

            ok.Click += delegate
            {
                if (txtOld != null && !AccessConfig.Verify(txtOld.Text)) { Fail("Current password is wrong.", txtOld); return; }
                if (txtNew.Text.Length < 4) { Fail("Use at least 4 characters.", txtNew); return; }
                if (txtNew.Text != txtConfirm.Text) { Fail("The two passwords don't match.", txtConfirm); return; }
                DialogResult = DialogResult.OK;
            };

            Controls.Add(content);
            Controls.Add(row);
            AcceptButton = ok;
            CancelButton = cancel;
            Shown += delegate { (txtOld != null ? txtOld : txtNew).Focus(); };
        }

        TextBox AddField(Panel host, string label, ref int y)
        {
            Label l = UI.Lbl(label, 8.5f, Theme.Muted, true);
            l.Location = new Point(30, y);
            TextBox t = UI.Txt(false);
            t.UseSystemPasswordChar = true;
            RoundedPanel f = UI.Field(t, false, 40);
            f.Location = new Point(28, y + 22);
            f.Size = new Size(384, 40);
            host.Controls.Add(l);
            host.Controls.Add(f);
            y += 72;
            return t;
        }

        void Fail(string message, TextBox box)
        {
            err.Text = message;
            box.Clear();
            box.Focus();
        }
    }

    // What you get when you press the admin hotkey while admin mode is already on.
    class AdminMenuForm : Form
    {
        public const int None = 0;
        public const int TurnOff = 1;
        public const int ChangePw = 2;
        public int Choice = None;

        public AdminMenuForm()
        {
            UI.Dialog(this, "Admin Mode", 620, 210);

            Panel content = new Panel();
            content.Dock = DockStyle.Fill;
            content.BackColor = Theme.Bg;
            Label l1 = UI.Lbl("Admin mode is on", 14f, Color.White, true);
            l1.Location = new Point(30, 28);
            Label l2 = UI.Lbl("Turn it off when you are done, or change the admin password.", 10f, Theme.Muted, false);
            l2.Location = new Point(32, 66);
            content.Controls.Add(l1);
            content.Controls.Add(l2);

            FlowLayoutPanel row = UI.ButtonRow();
            ModernButton off = UI.Btn("Turn Off Admin Mode", Theme.Accent, 220, 40);
            ModernButton change = UI.Btn("Change Password", Theme.Neutral, 180, 40);
            ModernButton close = UI.Btn("Close", Theme.Neutral, 90, 40);
            off.Click += delegate { Choice = TurnOff; DialogResult = DialogResult.OK; };
            change.Click += delegate { Choice = ChangePw; DialogResult = DialogResult.OK; };
            close.DialogResult = DialogResult.Cancel;
            row.Controls.Add(off);
            row.Controls.Add(change);
            row.Controls.Add(close);

            Controls.Add(content);
            Controls.Add(row);
            CancelButton = close;
        }
    }

    // ------------------------------------------------------------------
    //  Password dialog
    // ------------------------------------------------------------------
    class PasswordForm : Form
    {
        TextBox txt;
        Label err;

        public PasswordForm()
        {
            UI.Dialog(this, "Admin Login", 420, 240);

            Panel content = new Panel();
            content.Dock = DockStyle.Fill;
            content.BackColor = Theme.Bg;

            Label title = UI.Lbl("Enter password", 15f, Color.White, true);
            title.Location = new Point(28, 24);

            Label sub = UI.Lbl("Admin mode lets you manage Minecraft versions.", 9.5f, Theme.Muted, false);
            sub.Location = new Point(30, 54);

            txt = UI.Txt(false);
            txt.UseSystemPasswordChar = true;
            RoundedPanel field = UI.Field(txt, false, 40);
            field.Location = new Point(28, 86);
            field.Size = new Size(364, 40);

            err = UI.Lbl("", 9.5f, Color.FromArgb(235, 90, 90), false);
            err.Location = new Point(30, 134);

            content.Controls.Add(title);
            content.Controls.Add(sub);
            content.Controls.Add(field);
            content.Controls.Add(err);

            FlowLayoutPanel row = UI.ButtonRow();
            ModernButton ok = UI.Btn("Unlock", Theme.Accent, 110, 40);
            ModernButton cancel = UI.Btn("Cancel", Theme.Neutral, 100, 40);
            cancel.DialogResult = DialogResult.Cancel;
            row.Controls.Add(ok);
            row.Controls.Add(cancel);

            ok.Click += delegate
            {
                if (AccessConfig.Verify(txt.Text))
                {
                    DialogResult = DialogResult.OK;
                }
                else
                {
                    err.Text = "Wrong password. Try again.";
                    txt.Clear();
                    txt.Focus();
                }
            };

            Controls.Add(content);
            Controls.Add(row);
            AcceptButton = ok;
            CancelButton = cancel;
            Shown += delegate { txt.Focus(); };
        }
    }

    // ------------------------------------------------------------------
    //  Add / Edit dialog
    // ------------------------------------------------------------------
    class EditorForm : Form
    {
        TextBox txtName;
        TextBox txtCmd;
        string original;

        public string VersionName { get { return txtName.Text.Trim(); } }
        public string Command { get { return txtCmd.Text.TrimEnd(); } }

        public EditorForm(string title, string okText, string name, string cmd, string originalName)
        {
            original = originalName;
            UI.Dialog(this, title, 580, 490);

            Panel content = new Panel();
            content.Dock = DockStyle.Fill;
            content.BackColor = Theme.Bg;

            Label l1 = UI.Lbl("VERSION NAME", 9f, Theme.Muted, true);
            l1.Location = new Point(30, 24);
            txtName = UI.Txt(false);
            txtName.Text = name;
            RoundedPanel nameField = UI.Field(txtName, false, 40);
            nameField.Location = new Point(28, 48);
            nameField.Size = new Size(524, 40);

            Label l2 = UI.Lbl("LAUNCH COMMAND (saved into a .bat file)", 9f, Theme.Muted, true);
            l2.Location = new Point(30, 106);
            txtCmd = UI.Txt(true);
            txtCmd.Text = cmd;
            RoundedPanel cmdField = UI.Field(txtCmd, true, 230);
            cmdField.Location = new Point(28, 130);
            cmdField.Size = new Size(524, 230);

            content.Controls.Add(l1);
            content.Controls.Add(nameField);
            content.Controls.Add(l2);
            content.Controls.Add(cmdField);

            FlowLayoutPanel row = UI.ButtonRow();
            ModernButton ok = UI.Btn(okText, Theme.Accent, 110, 40);
            ModernButton cancel = UI.Btn("Cancel", Theme.Neutral, 100, 40);
            cancel.DialogResult = DialogResult.Cancel;
            row.Controls.Add(ok);
            row.Controls.Add(cancel);

            ok.Click += delegate
            {
                string n = VersionName;
                if (n.Length == 0) { Warn("Please enter a version name."); return; }
                if (n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    Warn("The name can't contain any of these characters:  \\ / : * ? \" < > |");
                    return;
                }
                if (Command.Length == 0) { Warn("Please enter the launch command."); return; }
                if (Store.Exists(n) &&
                    (original == null || !string.Equals(n, original, StringComparison.OrdinalIgnoreCase)))
                {
                    Warn("A version with that name already exists.");
                    return;
                }
                DialogResult = DialogResult.OK;
            };

            Controls.Add(content);
            Controls.Add(row);
            CancelButton = cancel;
        }

        void Warn(string msg)
        {
            MessageBox.Show(this, msg, "Minecraft Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ------------------------------------------------------------------
    //  Install dialog (Minecraft release version + loader + deps)
    // ------------------------------------------------------------------
    class VersionPickForm : Form
    {
        ComboBox cmb;
        public string SelectedVersion { get { return cmb.SelectedItem as string; } }

        public VersionPickForm(List<string> versions, string itemTitle)
        {
            UI.Dialog(this, "Which Version?", 480, 230);

            Panel content = new Panel();
            content.Dock = DockStyle.Fill;
            content.BackColor = Theme.Bg;

            Label l1 = UI.Lbl("Which Version?", 15f, Color.White, true);
            l1.Location = new Point(28, 24);
            Label l2 = UI.Lbl("Choose the Minecraft version to install \"" + itemTitle + "\" into.", 9.5f, Theme.Muted, false);
            l2.AutoSize = false;
            l2.AutoEllipsis = true;
            l2.Location = new Point(30, 56);
            l2.Size = new Size(420, 22);

            cmb = new ComboBox();
            UI.StyleCombo(cmb);
            cmb.Location = new Point(30, 92);
            cmb.Size = new Size(420, 30);
            foreach (string v in versions) cmb.Items.Add(v);
            if (cmb.Items.Count > 0) cmb.SelectedIndex = 0;

            content.Controls.Add(l1);
            content.Controls.Add(l2);
            content.Controls.Add(cmb);

            FlowLayoutPanel row = UI.ButtonRow();
            ModernButton ok = UI.Btn("Continue", Theme.Accent, 110, 40);
            ModernButton cancel = UI.Btn("Cancel", Theme.Neutral, 100, 40);
            ok.DialogResult = DialogResult.OK;
            cancel.DialogResult = DialogResult.Cancel;
            row.Controls.Add(ok);
            row.Controls.Add(cancel);

            Controls.Add(content);
            Controls.Add(row);
            AcceptButton = ok;
            CancelButton = cancel;
        }
    }

    class InstallModForm : Form
    {
        string versionName;
        Label lblVerCap, lblLoadCap;
        ModSearchItem mod;

        static int IndexOfCI(ComboBox c, string s)
        {
            for (int i = 0; i < c.Items.Count; i++)
                if (string.Equals(c.Items[i].ToString(), s, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }
        ComboBox cmbVersion;
        ComboBox cmbLoader;
        ListBox lstDeps;
        CheckBox chkInstallRequiredDeps;
        Label lblStatus;
        Label lblDestPath;
        PictureBox picIcon;
        ModernButton btnDownload;
        ModernProgress progressBar;

        List<Dictionary<string, object>> rawVersions = new List<Dictionary<string, object>>();
        ModVersionMatch currentMatch = null;
        bool loadingOptions = true;

        public InstallModForm(ModSearchItem item, string version)
        {
            mod = item;
            versionName = version;
            string targetFolder = VersionPaths.GetTargetFolder(versionName, item.ProjectType);
            UI.Dialog(this, "Install - " + item.Title + " (" + version + ")", 660, 650);

            Panel content = new Panel();
            content.Dock = DockStyle.Fill;
            content.BackColor = Theme.Bg;

            RoundedPanel headerCard = new RoundedPanel();
            headerCard.BackColor = Theme.Panel;
            headerCard.BorderColor = Theme.Border;
            headerCard.Location = new Point(28, 24);
            headerCard.Size = new Size(604, 88);

            picIcon = new PictureBox();
            picIcon.Size = new Size(56, 56);
            picIcon.Location = new Point(16, 16);
            picIcon.SizeMode = PictureBoxSizeMode.Normal;
            picIcon.BackColor = Theme.Panel;
            picIcon.Image = UI.CreatePlaceholder(item.Title, UI.S(56));
            if (!string.IsNullOrWhiteSpace(item.IconUrl))
                LoadDialogIconAsync(item.IconUrl);

            Label lblTitle = UI.Lbl(item.Title, 14.5f, Color.White, true, Theme.Panel);
            lblTitle.AutoSize = false;
            lblTitle.AutoEllipsis = true;
            lblTitle.Location = new Point(88, 14);
            lblTitle.Size = new Size(496, 30);

            string subText = "by " + (string.IsNullOrWhiteSpace(item.Author) ? "Unknown" : item.Author) +
                "  \u2022  " + (item.ProjectType ?? "mod").ToUpperInvariant();
            Label lblMeta = UI.Lbl(subText, 9.5f, Theme.Muted, false, Theme.Panel);
            lblMeta.Location = new Point(88, 50);

            headerCard.Controls.Add(picIcon);
            headerCard.Controls.Add(lblTitle);
            headerCard.Controls.Add(lblMeta);

            RoundedPanel optsCard = new RoundedPanel();
            optsCard.BackColor = Theme.Panel;
            optsCard.BorderColor = Theme.Border;
            optsCard.Location = new Point(28, 126);
            optsCard.Size = new Size(604, 100);

            Label lVer = UI.Lbl("MINECRAFT VERSION (RELEASES ONLY)", 8.5f, Theme.Muted, true, Theme.Panel);
            lVer.Location = new Point(18, 14);
            lblVerCap = lVer;
            cmbVersion = new ComboBox();
            UI.StyleCombo(cmbVersion);
            cmbVersion.Location = new Point(18, 42);
            cmbVersion.Size = new Size(266, 30);

            Label lLoad = UI.Lbl("MOD LOADER / PLATFORM", 8.5f, Theme.Muted, true, Theme.Panel);
            lLoad.Location = new Point(320, 14);
            lblLoadCap = lLoad;
            cmbLoader = new ComboBox();
            UI.StyleCombo(cmbLoader);
            cmbLoader.Location = new Point(320, 42);
            cmbLoader.Size = new Size(266, 30);

            optsCard.Controls.Add(lVer);
            optsCard.Controls.Add(cmbVersion);
            optsCard.Controls.Add(lLoad);
            optsCard.Controls.Add(cmbLoader);

            Label lDeps = UI.Lbl("DEPENDENCIES", 9f, Theme.Muted, true);
            lDeps.Location = new Point(30, 242);

            RoundedPanel depsCard = new RoundedPanel();
            depsCard.BackColor = Theme.Panel;
            depsCard.BorderColor = Theme.Border;
            depsCard.Padding = new Padding(10);
            depsCard.Location = new Point(28, 268);
            depsCard.Size = new Size(604, 120);

            lstDeps = new ListBox();
            lstDeps.BorderStyle = BorderStyle.None;
            lstDeps.BackColor = Theme.Panel;
            lstDeps.Dock = DockStyle.Fill;
            lstDeps.DrawMode = DrawMode.OwnerDrawFixed;
            lstDeps.ItemHeight = UI.S(24);
            lstDeps.IntegralHeight = false;
            Native.DarkScroll(lstDeps);
            lstDeps.DrawItem += delegate (object s, DrawItemEventArgs e)
            {
                if (e.Index < 0) return;
                using (SolidBrush b = new SolidBrush(Theme.Panel))
                    e.Graphics.FillRectangle(b, e.Bounds);
                string line = lstDeps.Items[e.Index].ToString();
                Color c = line.StartsWith("[REQUIRED]") ? Color.White : Theme.Muted;
                TextRenderer.DrawText(e.Graphics, line, lstDeps.Font,
                    new Rectangle(e.Bounds.X + 4, e.Bounds.Y, e.Bounds.Width - 6, e.Bounds.Height), c,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            };
            depsCard.Controls.Add(lstDeps);

            chkInstallRequiredDeps = new CheckBox();
            chkInstallRequiredDeps.Text = "Automatically install required dependencies";
            chkInstallRequiredDeps.Checked = true;
            chkInstallRequiredDeps.ForeColor = Color.White;
            chkInstallRequiredDeps.BackColor = Theme.Bg;
            chkInstallRequiredDeps.FlatStyle = FlatStyle.Flat;
            chkInstallRequiredDeps.FlatAppearance.BorderColor = Theme.Border;
            chkInstallRequiredDeps.FlatAppearance.CheckedBackColor = Theme.Accent;
            chkInstallRequiredDeps.Location = new Point(28, 400);
            chkInstallRequiredDeps.Size = new Size(604, 26);

            lblDestPath = UI.Lbl("Destination (" + versionName + "): " + targetFolder, 8.5f, Theme.Muted, false);
            lblDestPath.AutoSize = false;
            lblDestPath.AutoEllipsis = true;
            lblDestPath.Location = new Point(30, 434);
            lblDestPath.Size = new Size(602, 20);

            progressBar = new ModernProgress();
            progressBar.Location = new Point(28, 462);
            progressBar.Size = new Size(604, 8);

            lblStatus = UI.Lbl("Loading release versions from Modrinth...", 9.5f, Theme.Muted, false);
            lblStatus.AutoSize = false;
            lblStatus.AutoEllipsis = true;
            lblStatus.Location = new Point(30, 482);
            lblStatus.Size = new Size(602, 22);

            content.Controls.Add(headerCard);
            content.Controls.Add(optsCard);
            content.Controls.Add(lDeps);
            content.Controls.Add(depsCard);
            content.Controls.Add(chkInstallRequiredDeps);
            content.Controls.Add(lblDestPath);
            content.Controls.Add(progressBar);
            content.Controls.Add(lblStatus);

            FlowLayoutPanel row = UI.ButtonRow();
            btnDownload = UI.Btn("Install Now", Theme.Accent, 150, 42);
            btnDownload.Enabled = false;
            ModernButton btnClose = UI.Btn("Close", Theme.Neutral, 100, 42);
            btnClose.Click += delegate { Close(); };
            row.Controls.Add(btnDownload);
            row.Controls.Add(btnClose);

            cmbVersion.SelectedIndexChanged += async delegate { if (!loadingOptions) await RefreshMatchAsync(); };
            cmbLoader.SelectedIndexChanged += async delegate { if (!loadingOptions) await RefreshMatchAsync(); };
            btnDownload.Click += async delegate { await DownloadAsync(); };

            Controls.Add(content);
            Controls.Add(row);

            Shown += async delegate { await InitDataAsync(); };
        }

        async void LoadDialogIconAsync(string url)
        {
            Image img = await ModrinthApi.DownloadIconSafeAsync(url);
            if (img == null) return;
            if (picIcon.IsDisposed) { img.Dispose(); return; }
            Bitmap rounded = UI.RoundImage(img, UI.S(56));
            img.Dispose();
            Image old = picIcon.Image;
            picIcon.Image = rounded;
            if (old != null) old.Dispose();
        }

        async Task InitDataAsync()
        {
            try
            {
                rawVersions = await ModrinthApi.GetProjectVersionsRawAsync(mod.ProjectId);
                List<string> vers;
                List<string> loads;
                ModrinthApi.ExtractOptions(rawVersions, out vers, out loads);

                // detect Minecraft version + loader of the chosen launcher version
                List<string> cands;
                string detLoader;
                VersionDetector.Detect(versionName, out cands, out detLoader);
                string detVer = VersionDetector.PickBest(cands, vers);

                loadingOptions = true;
                cmbVersion.Items.Clear();
                foreach (string v in vers) cmbVersion.Items.Add(v);
                if (detVer != null)
                {
                    int vi = IndexOfCI(cmbVersion, detVer);
                    if (vi < 0) { cmbVersion.Items.Insert(0, detVer); vi = 0; }
                    cmbVersion.SelectedIndex = vi;
                    lblVerCap.Text = "MINECRAFT VERSION (AUTO-DETECTED)";
                }
                else if (cmbVersion.Items.Count > 0) cmbVersion.SelectedIndex = 0;

                cmbLoader.Items.Clear();
                foreach (string l in loads) cmbLoader.Items.Add(l);
                bool loaderMatters = mod.ProjectType == "mod" || mod.ProjectType == "modpack";
                if (loaderMatters && detLoader != null)
                {
                    int li = IndexOfCI(cmbLoader, detLoader);
                    if (li < 0) { cmbLoader.Items.Insert(0, detLoader); li = 0; }
                    cmbLoader.SelectedIndex = li;
                    lblLoadCap.Text = "MOD LOADER / PLATFORM (AUTO-DETECTED)";
                }
                else if (cmbLoader.Items.Count > 0) cmbLoader.SelectedIndex = 0;
                loadingOptions = false;

                await RefreshMatchAsync();
            }
            catch (Exception ex)
            {
                lblStatus.Text = "Failed to load versions: " + ex.Message;
            }
        }

        async Task RefreshMatchAsync()
        {
            btnDownload.Enabled = false;
            currentMatch = null;
            lstDeps.Items.Clear();

            string ver = cmbVersion.SelectedItem as string;
            string loader = cmbLoader.SelectedItem as string;
            if (string.IsNullOrEmpty(ver) || string.IsNullOrEmpty(loader))
            {
                lblStatus.Text = "No release Minecraft version available for this item.";
                return;
            }

            lblStatus.Text = "Checking compatibility and dependencies...";
            ModVersionMatch match = ModrinthApi.FindMatch(rawVersions, ver, loader);
            if (match == null || string.IsNullOrEmpty(match.DownloadUrl))
            {
                lblStatus.Text = "No file found for " + ver + " (" + loader + ").";
                return;
            }

            await ModrinthApi.ResolveDependenciesAsync(match, ver, loader);
            currentMatch = match;

            if (match.Dependencies.Count == 0)
            {
                lstDeps.Items.Add("No dependencies listed for this release.");
            }
            else
            {
                foreach (ModDepInfo dep in match.Dependencies)
                {
                    string dlFlag = !string.IsNullOrEmpty(dep.DownloadUrl) ? " [ready]" : "";
                    lstDeps.Items.Add("[" + dep.DependencyType.ToUpperInvariant() + "] " + dep.ResolvedName + dlFlag);
                }
            }

            lblStatus.Text = "Ready: " + match.FileName;
            btnDownload.Enabled = true;
        }

        async Task DownloadAsync()
        {
            if (currentMatch == null) return;
            btnDownload.Enabled = false;
            progressBar.Value = 15;
            lblStatus.Text = "Downloading " + currentMatch.FileName + "...";

            try
            {
                string destDir = VersionPaths.GetTargetFolder(versionName, mod.ProjectType);
                Directory.CreateDirectory(destDir);

                string mainDest = Path.Combine(destDir, currentMatch.FileName);
                await ModrinthApi.DownloadFileAsync(currentMatch.DownloadUrl, mainDest);
                progressBar.Value = 65;

                if (chkInstallRequiredDeps.Checked && currentMatch.Dependencies != null)
                {
                    foreach (ModDepInfo dep in currentMatch.Dependencies)
                    {
                        if (string.Equals(dep.DependencyType, "required", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrEmpty(dep.DownloadUrl) &&
                            !string.IsNullOrEmpty(dep.FileName))
                        {
                            lblStatus.Text = "Installing dependency: " + dep.ResolvedName + "...";
                            string depDest = Path.Combine(destDir, dep.FileName);
                            await ModrinthApi.DownloadFileAsync(dep.DownloadUrl, depDest);
                        }
                    }
                }

                progressBar.Value = 100;
                lblStatus.Text = "Installed to: " + destDir;
                MessageBox.Show(this, "Installed " + currentMatch.FileName + " into:\n" + destDir,
                    "Installed", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                progressBar.Value = 0;
                lblStatus.Text = "Download error: " + ex.Message;
                MessageBox.Show(this, "Couldn't download file:\n" + ex.Message,
                    "Download Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                btnDownload.Enabled = currentMatch != null;
            }
        }
    }

    // ------------------------------------------------------------------
    //  Launcher settings (persisted in AppData)
    // ------------------------------------------------------------------
    static class LauncherSettings
    {
        static readonly string SettingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FinnyLauncher");
        static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

        public static string OfflineUsername = "Player";
        public static string ModsDirectory = Fallback("mods");
        public static string ShadersDirectory = Fallback("shaderpacks");
        public static string ModpacksDirectory = Fallback("modpacks");
        public static string ResourcePacksDirectory = Fallback("resourcepacks");

        static string Fallback(string sub)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft", sub);
        }

        public static string GetDirectory(string projectType)
        {
            string pt = (projectType ?? "mod").ToLowerInvariant();
            string dir;
            string sub;
            if (pt == "resourcepack") { dir = ResourcePacksDirectory; sub = "resourcepacks"; }
            else if (pt == "shader") { dir = ShadersDirectory; sub = "shaderpacks"; }
            else if (pt == "modpack") { dir = ModpacksDirectory; sub = "modpacks"; }
            else { dir = ModsDirectory; sub = "mods"; }
            return string.IsNullOrWhiteSpace(dir) ? Fallback(sub) : dir;
        }

        static string ReadPath(Dictionary<string, object> data, string key, string current)
        {
            if (!data.ContainsKey(key) || data[key] == null) return current;
            string path = Convert.ToString(data[key]);
            if (string.IsNullOrWhiteSpace(path)) return current;
            try { return Path.GetFullPath(path); } catch { return current; }
        }

        public static void Load()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return;
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                Dictionary<string, object> data = serializer.Deserialize<Dictionary<string, object>>(
                    File.ReadAllText(SettingsPath, Encoding.UTF8));
                if (data == null) return;
                if (data.ContainsKey("offlineUsername") && data["offlineUsername"] != null)
                {
                    string u = Convert.ToString(data["offlineUsername"]).Trim();
                    if (!string.IsNullOrEmpty(u)) OfflineUsername = u;
                }
                ModsDirectory = ReadPath(data, "modsDirectory", ModsDirectory);
                ShadersDirectory = ReadPath(data, "shadersDirectory", ShadersDirectory);
                ModpacksDirectory = ReadPath(data, "modpacksDirectory", ModpacksDirectory);
                ResourcePacksDirectory = ReadPath(data, "resourcePacksDirectory", ResourcePacksDirectory);
            }
            catch { }
        }

        public static void SaveUsername(string username)
        {
            string clean = string.IsNullOrWhiteSpace(username) ? "Player" : username.Trim();
            OfflineUsername = clean;
            Save(ModsDirectory, ShadersDirectory, ModpacksDirectory, ResourcePacksDirectory);
        }

        public static bool Save(string mods, string shaders, string modpacks, string resourcePacks)
        {
            try
            {
                string m = Path.GetFullPath(mods);
                string s = Path.GetFullPath(shaders);
                string mp = Path.GetFullPath(modpacks);
                string rp = Path.GetFullPath(resourcePacks);

                Directory.CreateDirectory(SettingsDir);
                Dictionary<string, object> data = new Dictionary<string, object>();
                data["offlineUsername"] = OfflineUsername;
                data["modsDirectory"] = m;
                data["shadersDirectory"] = s;
                data["modpacksDirectory"] = mp;
                data["resourcePacksDirectory"] = rp;
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                File.WriteAllText(SettingsPath, serializer.Serialize(data), Encoding.UTF8);

                ModsDirectory = m;
                ShadersDirectory = s;
                ModpacksDirectory = mp;
                ResourcePacksDirectory = rp;
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Couldn't save launcher settings:\n" + ex.Message,
                    "Settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }
    }

    // ------------------------------------------------------------------
    //  Main window
    // ------------------------------------------------------------------
    class MainForm : Form
    {
        BufferedList list;
        Label lblName, lblHint, lblUuidPreview;
        TextBox txtUsername, txtCmd;
        Panel cmdHolder;
        ModernButton btnPlay, btnEdit, btnDelete, btnAdd;
        Panel playView;
        Control badge;

        Panel libraryView;
        TextBox txtSearch;
        Label lblLibraryHeader;
        Label lblLibraryFolderInfo;
        DarkFlow libraryFlow;
        Timer searchDebounceTimer;
        string activeProjectType = "mod";
        int searchGeneration = 0;

        // endless scrolling in Browse mode: more results load when you reach the bottom
        int libOffset = 0;
        int libTotal = 0;
        bool libHasMore = false;
        bool libLoadingMore = false;
        string libType = "mod";
        string libQuery = "";
        Label libFooter;
        DateTime libRetryAt = DateTime.MinValue;
        Timer scrollTimer;

        // "Browse" / "Installed" sub-tabs inside every library page
        bool installedMode = false;
        bool loadingLibVersions = false;
        ModernButton btnSubBrowse, btnSubInstalled;
        ComboBox cmbLibVersion;
        Panel verHost;

        ModernButton btnTabPlay, btnTabMods, btnTabPacks, btnTabModpacks, btnTabShaders;

        bool admin = AccessConfig.NormalUser || AccessConfig.StartInAdmin;
        bool isLaunching = false;
        bool rDown = false;
        bool fourDown = false;
        int hover = -1;

        ModernButton NavBtn(string text, int minWidth)
        {
            ModernButton b = UI.Btn(text, Theme.Accent, minWidth, 40);
            b.Margin = new Padding(5, 4, 5, 4);
            b.Ghost = true;
            return b;
        }

        public MainForm()
        {
            LauncherSettings.Load();
            Text = "Finny Launcher";
            Icon = DirtIcon.LoadFormIcon();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1120, 680);
            MinimumSize = new Size(1060, 620);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Bg;
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 10f);
            KeyPreview = true;

            // ---------- header ----------
            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = 76;
            header.Padding = new Padding(24, 14, 24, 14);
            header.BackColor = Theme.Panel;
            header.Paint += delegate (object s, PaintEventArgs e)
            {
                using (Brush b = new SolidBrush(Theme.Accent))
                    e.Graphics.FillRectangle(b, 0, header.Height - 3, header.Width, 3);
            };
            header.Resize += delegate { header.Invalidate(); };

            Label title = new Label();
            title.Text = "Finny Launcher";
            title.Font = new Font("Segoe UI Semibold", 15f);
            title.ForeColor = Color.White;
            title.AutoSize = false;
            title.Width = 190;
            title.Dock = DockStyle.Left;
            title.TextAlign = ContentAlignment.MiddleLeft;

            FlowLayoutPanel navTabs = new FlowLayoutPanel();
            navTabs.Dock = DockStyle.Fill;
            navTabs.FlowDirection = FlowDirection.LeftToRight;
            navTabs.WrapContents = false;
            navTabs.BackColor = Theme.Panel;
            navTabs.Padding = new Padding(0);

            btnTabPlay = NavBtn("Play", 72);
            btnTabPlay.Click += delegate { SwitchToPlayTab(); };

            btnTabMods = NavBtn("Mods", 72);
            btnTabMods.Click += async delegate { await SwitchToLibraryTab("mod", "Mods Library"); };

            btnTabPacks = NavBtn("Resource Packs", 110);
            btnTabPacks.Click += async delegate { await SwitchToLibraryTab("resourcepack", "Resource Packs Library"); };

            btnTabModpacks = NavBtn("Modpacks", 90);
            btnTabModpacks.Click += async delegate { await SwitchToLibraryTab("modpack", "Modpacks Library"); };

            btnTabShaders = NavBtn("Shaders", 80);
            btnTabShaders.Click += async delegate { await SwitchToLibraryTab("shader", "Shaders Library"); };

            navTabs.Controls.Add(btnTabPlay);
            navTabs.Controls.Add(btnTabMods);
            navTabs.Controls.Add(btnTabPacks);
            navTabs.Controls.Add(btnTabModpacks);
            navTabs.Controls.Add(btnTabShaders);

            Panel badgeHost = new Panel();
            badgeHost.Dock = DockStyle.Right;
            badgeHost.Width = 150;
            badgeHost.Padding = new Padding(8, 5, 0, 5);
            badgeHost.BackColor = Theme.Panel;
            PillLabel pill = new PillLabel();
            pill.Text = "ADMIN MODE";
            pill.Dock = DockStyle.Fill;
            badgeHost.Controls.Add(pill);
            badgeHost.Visible = false;
            badge = badgeHost;

            header.Controls.Add(navTabs);
            header.Controls.Add(badgeHost);
            header.Controls.Add(title);

            // ---------- Play view ----------
            playView = new Panel();
            playView.Dock = DockStyle.Fill;
            playView.BackColor = Theme.Bg;

            Panel left = new Panel();
            left.Dock = DockStyle.Left;
            left.Width = 330;
            left.BackColor = Theme.Panel;
            left.Padding = new Padding(22, 18, 14, 22);

            list = new BufferedList();
            list.Dock = DockStyle.Fill;
            list.BorderStyle = BorderStyle.None;
            list.BackColor = Theme.Panel;
            list.DrawMode = DrawMode.OwnerDrawFixed;
            list.ItemHeight = UI.S(48);
            list.IntegralHeight = false;
            list.DrawItem += DrawListItem;
            list.SelectedIndexChanged += delegate { UpdateRight(); };
            list.MouseMove += delegate (object s, MouseEventArgs e)
            {
                int idx = list.IndexFromPoint(e.Location);
                if (idx != hover) { hover = idx; list.Invalidate(); }
            };
            list.MouseLeave += delegate { hover = -1; list.Invalidate(); };

            Panel listHeader = new Panel();
            listHeader.Dock = DockStyle.Top;
            listHeader.Height = 52;
            listHeader.Padding = new Padding(0, 0, 0, 10);
            listHeader.BackColor = Theme.Panel;

            Label lblVersions = new Label();
            lblVersions.Text = "VERSIONS";
            lblVersions.Font = new Font("Segoe UI Semibold", 10f);
            lblVersions.ForeColor = Theme.Muted;
            lblVersions.Dock = DockStyle.Fill;
            lblVersions.TextAlign = ContentAlignment.MiddleLeft;

            btnAdd = UI.Btn("+", Theme.Accent, 46, 38);
            btnAdd.Font = new Font("Segoe UI", 16f, FontStyle.Bold);
            btnAdd.Dock = DockStyle.Right;
            btnAdd.Margin = new Padding(0);
            btnAdd.Visible = false;
            btnAdd.Click += delegate { AddVersion(); };

            listHeader.Controls.Add(lblVersions);
            listHeader.Controls.Add(btnAdd);

            left.Controls.Add(list);
            left.Controls.Add(listHeader);

            Panel content = new Panel();
            content.Dock = DockStyle.Fill;
            content.Padding = new Padding(30, 22, 30, 16);
            content.BackColor = Theme.Bg;

            RoundedPanel hero = new RoundedPanel();
            hero.Dock = DockStyle.Top;
            hero.Height = 140;
            hero.BackColor = Theme.Panel;
            hero.BorderColor = Theme.Border;
            hero.Padding = new Padding(26, 16, 26, 12);

            lblHint = new Label();
            lblHint.Font = new Font("Segoe UI", 10.5f);
            lblHint.ForeColor = Theme.Muted;
            lblHint.BackColor = Theme.Panel;
            lblHint.AutoSize = false;
            lblHint.Dock = DockStyle.Top;
            lblHint.Height = 36;

            lblName = new Label();
            lblName.Font = new Font("Segoe UI Semibold", 22f);
            lblName.ForeColor = Color.White;
            lblName.BackColor = Theme.Panel;
            lblName.AutoSize = false;
            lblName.AutoEllipsis = true;
            lblName.Dock = DockStyle.Top;
            lblName.Height = 52;

            Label small = UI.Lbl("SELECTED VERSION", 9f, Theme.Muted, true, Theme.Panel);
            small.AutoSize = false;
            small.Dock = DockStyle.Top;
            small.Height = 22;

            hero.Controls.Add(lblHint);
            hero.Controls.Add(lblName);
            hero.Controls.Add(small);

            // Offline player card
            RoundedPanel playerCard = new RoundedPanel();
            playerCard.Dock = DockStyle.Top;
            playerCard.Height = 104;
            playerCard.BackColor = Theme.Panel;
            playerCard.BorderColor = Theme.Border;
            playerCard.Padding = new Padding(22, 14, 22, 12);

            Label lblUserTitle = UI.Lbl("OFFLINE PLAYER USERNAME", 8.5f, Theme.Muted, true, Theme.Panel);
            lblUserTitle.Location = new Point(22, 14);

            txtUsername = UI.Txt(false);
            txtUsername.Text = LauncherSettings.OfflineUsername;
            Native.Cue(txtUsername, "Enter offline username...");
            RoundedPanel userField = UI.Field(txtUsername, false, 38);
            userField.Location = new Point(22, 36);
            userField.Size = new Size(320, 38);

            lblUuidPreview = UI.Lbl("Offline UUID: " + OfflineAccount.GetOfflineUuid(txtUsername.Text), 8.5f, Theme.Muted, false, Theme.Panel);
            lblUuidPreview.AutoSize = false;
            lblUuidPreview.AutoEllipsis = true;
            lblUuidPreview.Location = new Point(358, 45);
            lblUuidPreview.Size = new Size(360, 22);

            txtUsername.TextChanged += delegate
            {
                string clean = string.IsNullOrWhiteSpace(txtUsername.Text) ? "Player" : txtUsername.Text.Trim();
                lblUuidPreview.Text = "Offline UUID: " + OfflineAccount.GetOfflineUuid(clean);
                LauncherSettings.SaveUsername(clean);
                if (admin && list.SelectedItem is string)
                {
                    try
                    {
                        string raw = Store.ReadCommand(list.SelectedItem.ToString());
                        txtCmd.Text = OfflineAccount.ApplyPlayerToCommand(raw, clean);
                    }
                    catch { }
                }
            };

            playerCard.Controls.Add(lblUserTitle);
            playerCard.Controls.Add(userField);
            playerCard.Controls.Add(lblUuidPreview);

            Panel spacer1 = new Panel { Dock = DockStyle.Top, Height = 12, BackColor = Theme.Bg };
            Panel spacer2 = new Panel { Dock = DockStyle.Top, Height = 12, BackColor = Theme.Bg };

            cmdHolder = new Panel();
            cmdHolder.Dock = DockStyle.Fill;
            cmdHolder.Padding = new Padding(0, 0, 0, 10);
            cmdHolder.BackColor = Theme.Bg;
            cmdHolder.Visible = false;

            txtCmd = UI.Txt(true);
            txtCmd.ReadOnly = true;
            RoundedPanel cmdField = UI.Field(txtCmd, true, 90);
            cmdField.Dock = DockStyle.Fill;

            Label lblCmdTitle = new Label();
            lblCmdTitle.Text = "LAUNCH COMMAND WITH OFFLINE PLAYER (admin only)";
            lblCmdTitle.Font = new Font("Segoe UI Semibold", 9f);
            lblCmdTitle.ForeColor = Theme.Muted;
            lblCmdTitle.Dock = DockStyle.Top;
            lblCmdTitle.Height = 28;
            lblCmdTitle.TextAlign = ContentAlignment.MiddleLeft;

            cmdHolder.Controls.Add(cmdField);
            cmdHolder.Controls.Add(lblCmdTitle);

            FlowLayoutPanel flow = new FlowLayoutPanel();
            flow.Dock = DockStyle.Bottom;
            flow.Height = 74;
            flow.FlowDirection = FlowDirection.LeftToRight;
            flow.WrapContents = false;
            flow.Padding = new Padding(0, 4, 0, 0);
            flow.BackColor = Theme.Bg;

            btnPlay = UI.Btn("Play This Minecraft Version", Theme.Accent, 300, 54);
            btnPlay.Font = new Font("Segoe UI Semibold", 12f);
            btnPlay.Margin = new Padding(0, 6, 14, 6);
            btnPlay.Enabled = false;
            btnPlay.Click += async delegate { await PlaySelectedAsync(); };

            btnEdit = UI.Btn("Edit", Theme.Neutral, 100, 54);
            btnEdit.Margin = new Padding(0, 6, 14, 6);
            btnEdit.Visible = false;
            btnEdit.Click += delegate { EditSelected(); };

            btnDelete = UI.Btn("Delete", Theme.Danger, 100, 54);
            btnDelete.Margin = new Padding(0, 6, 0, 6);
            btnDelete.Visible = false;
            btnDelete.Click += delegate { DeleteSelected(); };

            flow.Controls.Add(btnPlay);
            flow.Controls.Add(btnEdit);
            flow.Controls.Add(btnDelete);

            content.Controls.Add(cmdHolder);
            content.Controls.Add(flow);
            content.Controls.Add(spacer2);
            content.Controls.Add(playerCard);
            content.Controls.Add(spacer1);
            content.Controls.Add(hero);

            playView.Controls.Add(content);
            playView.Controls.Add(left);

            // ---------- Shared Library view ----------
            libraryView = new Panel();
            libraryView.Dock = DockStyle.Fill;
            libraryView.BackColor = Theme.Bg;
            libraryView.Padding = new Padding(30, 22, 30, 20);
            libraryView.Visible = false;

            Panel libTopBar = new Panel();
            libTopBar.Dock = DockStyle.Top;
            libTopBar.Height = 190;
            libTopBar.Padding = new Padding(0, 0, 0, 14);
            libTopBar.BackColor = Theme.Bg;

            lblLibraryHeader = UI.Lbl("Mods Library", 17f, Color.White, true);
            lblLibraryHeader.AutoSize = false;
            lblLibraryHeader.Dock = DockStyle.Top;
            lblLibraryHeader.Height = 40;
            lblLibraryHeader.TextAlign = ContentAlignment.MiddleLeft;

            lblLibraryFolderInfo = UI.Lbl("Installs into the chosen version's own folder (found from its command line).", 9f, Theme.Muted, false);
            lblLibraryFolderInfo.AutoSize = false;
            lblLibraryFolderInfo.AutoEllipsis = true;
            lblLibraryFolderInfo.Dock = DockStyle.Top;
            lblLibraryFolderInfo.Height = 30;
            lblLibraryFolderInfo.TextAlign = ContentAlignment.MiddleLeft;

            txtSearch = UI.Txt(false);
            Native.Cue(txtSearch, "Search Modrinth...");
            RoundedPanel searchField = UI.Field(txtSearch, false, 44);
            searchField.Dock = DockStyle.Bottom;

            searchDebounceTimer = new Timer();
            searchDebounceTimer.Interval = 350;
            searchDebounceTimer.Tick += async delegate
            {
                searchDebounceTimer.Stop();
                await RefreshLibraryAsync();
            };

            txtSearch.TextChanged += delegate
            {
                searchDebounceTimer.Stop();
                searchDebounceTimer.Start();
            };

            scrollTimer = new Timer();
            scrollTimer.Interval = 250;
            scrollTimer.Tick += async delegate { await CheckLibraryScrollAsync(); };
            scrollTimer.Start();

            // ---- Browse / Installed sub-tabs + version picker ----
            btnSubBrowse = UI.Btn("Browse", Theme.Accent, 110, 38);
            btnSubBrowse.Margin = new Padding(0, 5, 10, 5);
            btnSubInstalled = UI.Btn("Installed", Theme.Accent, 110, 38);
            btnSubInstalled.Margin = new Padding(0, 5, 10, 5);
            btnSubInstalled.Ghost = true;
            btnSubBrowse.Click += async delegate { await SetInstalledMode(false); };
            btnSubInstalled.Click += async delegate { await SetInstalledMode(true); };

            FlowLayoutPanel subTabs = new FlowLayoutPanel();
            subTabs.Dock = DockStyle.Left;
            subTabs.AutoSize = true;
            subTabs.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            subTabs.WrapContents = false;
            subTabs.FlowDirection = FlowDirection.LeftToRight;
            subTabs.BackColor = Theme.Bg;
            subTabs.Padding = new Padding(0);
            subTabs.Controls.Add(btnSubBrowse);
            subTabs.Controls.Add(btnSubInstalled);

            verHost = new Panel();
            verHost.Dock = DockStyle.Right;
            verHost.Width = 340;
            verHost.BackColor = Theme.Bg;
            verHost.Visible = false;
            Label lblLibVer = UI.Lbl("VERSION", 8.5f, Theme.Muted, true);
            lblLibVer.Location = new Point(0, 17);
            cmbLibVersion = new ComboBox();
            UI.StyleCombo(cmbLibVersion);
            cmbLibVersion.Location = new Point(70, 11);
            cmbLibVersion.Size = new Size(270, 30);
            cmbLibVersion.SelectedIndexChanged += delegate
            {
                if (!loadingLibVersions && installedMode) RefreshInstalled();
            };
            verHost.Controls.Add(lblLibVer);
            verHost.Controls.Add(cmbLibVersion);

            Panel subRow = new Panel();
            subRow.Dock = DockStyle.Top;
            subRow.Height = 52;
            subRow.BackColor = Theme.Bg;
            subRow.Controls.Add(verHost);
            subRow.Controls.Add(subTabs);

            libTopBar.Controls.Add(searchField);
            libTopBar.Controls.Add(lblLibraryFolderInfo);
            libTopBar.Controls.Add(subRow);
            libTopBar.Controls.Add(lblLibraryHeader);

            libraryFlow = new DarkFlow();
            libraryFlow.Dock = DockStyle.Fill;
            libraryFlow.BackColor = Theme.Bg;
            libraryFlow.AutoScroll = true;
            libraryFlow.FlowDirection = FlowDirection.TopDown;
            libraryFlow.WrapContents = false;
            libraryFlow.Padding = new Padding(0, 0, 4, 0);
            libraryFlow.SizeChanged += delegate { ResizeCards(); };

            libraryView.Controls.Add(libraryFlow);
            libraryView.Controls.Add(libTopBar);

            Controls.Add(playView);
            Controls.Add(libraryView);
            Controls.Add(header);

            Deactivate += delegate { rDown = false; fourDown = false; };

            Shown += delegate
            {
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                if (Width > wa.Width || Height > wa.Height)
                {
                    Size = new Size(Math.Min(Width, wa.Width), Math.Min(Height, wa.Height));
                    Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + (wa.Height - Height) / 2);
                }
            };

            HighlightTab(btnTabPlay);
            LoadList(null);
            StartMinecraftDetection();
            UpdateRight();
        }

        void HighlightTab(ModernButton activeBtn)
        {
            ModernButton[] all = new ModernButton[] { btnTabPlay, btnTabMods, btnTabPacks, btnTabModpacks, btnTabShaders };
            foreach (ModernButton b in all)
                b.Ghost = (b != activeBtn);
        }

        void SwitchToPlayTab()
        {
            playView.Visible = true;
            libraryView.Visible = false;
            HighlightTab(btnTabPlay);
        }

        async Task SwitchToLibraryTab(string projectType, string heading)
        {
            activeProjectType = projectType;
            playView.Visible = false;
            libraryView.Visible = true;
            lblLibraryHeader.Text = heading;
            lblLibraryFolderInfo.Text = "Installs into the chosen version's own folder (found from its command line).";

            if (projectType == "mod") HighlightTab(btnTabMods);
            else if (projectType == "resourcepack") HighlightTab(btnTabPacks);
            else if (projectType == "modpack") HighlightTab(btnTabModpacks);
            else if (projectType == "shader") HighlightTab(btnTabShaders);

            if (installedMode) PopulateLibVersions();
            UpdateFolderInfo();
            await RefreshLibraryAsync();
        }

        // ---------- Browse / Installed ----------
        async Task SetInstalledMode(bool mode)
        {
            installedMode = mode;
            btnSubBrowse.Ghost = mode;
            btnSubInstalled.Ghost = !mode;
            verHost.Visible = mode;
            Native.Cue(txtSearch, mode ? "Filter installed..." : "Search Modrinth...");
            if (mode) PopulateLibVersions();
            UpdateFolderInfo();
            await RefreshLibraryAsync();
        }

        void PopulateLibVersions()
        {
            string keep = cmbLibVersion.SelectedItem as string;
            loadingLibVersions = true;
            cmbLibVersion.Items.Clear();
            try { foreach (string n in Store.Names()) cmbLibVersion.Items.Add(n); }
            catch { }
            int i = keep != null ? cmbLibVersion.Items.IndexOf(keep) : -1;
            if (i >= 0) cmbLibVersion.SelectedIndex = i;
            else if (cmbLibVersion.Items.Count > 0) cmbLibVersion.SelectedIndex = 0;
            loadingLibVersions = false;
        }

        void UpdateFolderInfo()
        {
            if (installedMode)
            {
                string v = cmbLibVersion.SelectedItem as string;
                lblLibraryFolderInfo.Text = v == null
                    ? "No Minecraft version selected."
                    : "Folder: " + VersionPaths.GetTargetFolder(v, activeProjectType);
            }
            else
            {
                lblLibraryFolderInfo.Text = "Installs into the chosen version's own folder (found from its command line).";
            }
        }

        async Task RefreshLibraryAsync()
        {
            if (installedMode)
            {
                RefreshInstalled();
                return;
            }
            await RunLibrarySearchAsync(activeProjectType, txtSearch.Text);
        }

        void RefreshInstalled()
        {
            searchGeneration++;   // cancels any Modrinth search still in flight
            libHasMore = false;
            libFooter = null;
            libraryFlow.Controls.Clear();

            string ver = cmbLibVersion.SelectedItem as string;
            if (ver == null)
            {
                Label none = UI.Lbl("No Minecraft versions yet. Ask an admin to add one.", 10.5f, Theme.Muted, false);
                none.Margin = new Padding(4, 10, 4, 10);
                libraryFlow.Controls.Add(none);
                UpdateFolderInfo();
                return;
            }

            string dir = VersionPaths.GetTargetFolder(ver, activeProjectType);
            List<InstalledEntry> entries;
            try { entries = InstalledScanner.Scan(dir, activeProjectType); }
            catch (Exception ex)
            {
                Label err = UI.Lbl("Couldn't read the folder: " + ex.Message, 10f, Color.FromArgb(235, 90, 90), false);
                err.Margin = new Padding(4, 10, 4, 10);
                libraryFlow.Controls.Add(err);
                return;
            }

            string filter = (txtSearch.Text ?? "").Trim();
            if (filter.Length > 0)
                entries = entries.Where(x => x.DisplayName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

            lblLibraryFolderInfo.Text = "Folder: " + dir + "   \u2022   " + entries.Count + " item(s)";

            if (entries.Count == 0)
            {
                string msg = filter.Length > 0
                    ? "No installed items match your filter."
                    : "Nothing installed in this version's " + VersionPaths.SubFolderFor(activeProjectType) + " folder yet.";
                Label empty = UI.Lbl(msg, 10.5f, Theme.Muted, false);
                empty.Margin = new Padding(4, 10, 4, 10);
                libraryFlow.Controls.Add(empty);
                return;
            }

            int w = CardWidth();
            libraryFlow.SuspendLayout();
            foreach (InstalledEntry entry in entries)
                libraryFlow.Controls.Add(BuildInstalledCard(entry, w));
            libraryFlow.ResumeLayout(true);
        }

        Control BuildInstalledCard(InstalledEntry entry, int width)
        {
            RoundedPanel card = new RoundedPanel();
            card.Size = new Size(width, UI.S(72));
            card.BackColor = Theme.Item;
            card.BorderColor = Theme.Border;
            card.Margin = new Padding(0, 0, 0, UI.S(10));

            ToggleSwitch sw = new ToggleSwitch();
            sw.Checked = entry.Enabled;
            sw.Location = new Point(width - sw.Width - UI.S(24), (card.Height - sw.Height) / 2);
            sw.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            Label lblState = new Label();
            lblState.Font = Fx.CardBody;
            lblState.BackColor = Theme.Item;
            lblState.AutoSize = false;
            lblState.TextAlign = ContentAlignment.MiddleRight;
            lblState.Size = new Size(UI.S(70), UI.S(24));
            lblState.Location = new Point(sw.Left - UI.S(8) - lblState.Width, (card.Height - lblState.Height) / 2);
            lblState.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            int nameWidth = Math.Max(UI.S(100), lblState.Left - UI.S(20) - UI.S(16));

            Label lblName = new Label();
            lblName.Font = Fx.CardTitle;
            lblName.BackColor = Theme.Item;
            lblName.AutoSize = false;
            lblName.AutoEllipsis = true;
            lblName.Location = new Point(UI.S(20), UI.S(11));
            lblName.Size = new Size(nameWidth, UI.S(26));
            lblName.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label lblSub = new Label();
            lblSub.Font = Fx.CardBody;
            lblSub.ForeColor = Theme.Muted;
            lblSub.BackColor = Theme.Item;
            lblSub.AutoSize = false;
            lblSub.AutoEllipsis = true;
            lblSub.Location = new Point(UI.S(20), UI.S(40));
            lblSub.Size = new Size(nameWidth, UI.S(22));
            lblSub.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lblName.Text = entry.DisplayName;
            lblSub.Text = entry.IsDir ? "Folder" : InstalledScanner.FormatSize(entry.Size);

            Action refreshLook = delegate
            {
                lblName.ForeColor = entry.Enabled ? Color.White : Theme.Muted;
                lblState.Text = entry.Enabled ? "Enabled" : "Disabled";
                lblState.ForeColor = entry.Enabled ? Theme.Accent : Theme.Muted;
            };
            refreshLook();

            sw.Toggled += delegate
            {
                try
                {
                    string np = InstalledScanner.SetEnabled(entry, sw.Checked);
                    entry.FullPath = np;
                    entry.Enabled = sw.Checked;
                }
                catch (Exception ex)
                {
                    sw.Checked = entry.Enabled;   // revert the switch
                    MessageBox.Show(this,
                        "Couldn't " + (entry.Enabled ? "disable" : "enable") + " \"" + entry.DisplayName + "\":\n" + ex.Message +
                        "\n\nIf Minecraft is running, close it and try again.",
                        "Installed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                refreshLook();
            };

            card.Controls.Add(lblName);
            card.Controls.Add(lblSub);
            card.Controls.Add(lblState);
            card.Controls.Add(sw);
            return card;
        }

        int CardWidth()
        {
            return Math.Max(UI.S(520),
                libraryFlow.ClientSize.Width - libraryFlow.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
        }

        void ResizeCards()
        {
            int w = CardWidth();
            foreach (Control c in libraryFlow.Controls)
            {
                if (c is RoundedPanel && c.Width != w) c.Width = w;
            }
        }

        async Task RunLibrarySearchAsync(string projectType, string query)
        {
            int myGen = ++searchGeneration;

            libHasMore = false;
            libFooter = null;
            libType = projectType;
            libQuery = query;
            libOffset = 0;
            libTotal = 0;

            libraryFlow.Controls.Clear();
            Label loading = UI.Lbl("Searching Modrinth...", 10.5f, Theme.Muted, false);
            loading.Margin = new Padding(4, 10, 4, 10);
            libraryFlow.Controls.Add(loading);

            try
            {
                ModSearchPage page = await ModrinthApi.SearchProjectsPageAsync(projectType, query, 0);
                if (myGen != searchGeneration) return;
                List<ModSearchItem> items = page.Items;

                libraryFlow.Controls.Clear();

                if (items.Count == 0)
                {
                    Label empty = UI.Lbl("No results found on Modrinth.", 10.5f, Theme.Muted, false);
                    empty.Margin = new Padding(4, 10, 4, 10);
                    libraryFlow.Controls.Add(empty);
                    return;
                }

                int cardWidth = CardWidth();
                libraryFlow.SuspendLayout();
                foreach (ModSearchItem item in items)
                {
                    libraryFlow.Controls.Add(BuildLibraryCard(item, cardWidth, myGen));
                }
                libraryFlow.ResumeLayout(true);

                libOffset = items.Count;
                libTotal = page.Total;
                libHasMore = libOffset < libTotal;
            }
            catch (Exception ex)
            {
                if (myGen != searchGeneration) return;
                libraryFlow.Controls.Clear();
                Label err = UI.Lbl("Error loading Modrinth: " + ex.Message, 10f, Color.FromArgb(235, 90, 90), false);
                err.Margin = new Padding(4, 10, 4, 10);
                libraryFlow.Controls.Add(err);
            }
        }

        async Task CheckLibraryScrollAsync()
        {
            if (installedMode || !libHasMore || libLoadingMore) return;
            if (IsDisposed || !Visible || !libraryView.Visible) return;
            if (DateTime.UtcNow < libRetryAt) return;

            int bottom = -libraryFlow.AutoScrollPosition.Y + libraryFlow.ClientSize.Height;
            if (bottom < libraryFlow.DisplayRectangle.Height - UI.S(600)) return;   // not near the end yet

            await LoadMoreLibraryAsync();
        }

        async Task LoadMoreLibraryAsync()
        {
            if (libLoadingMore || !libHasMore || installedMode) return;
            libLoadingMore = true;
            int myGen = searchGeneration;

            if (libFooter != null)
            {
                libraryFlow.Controls.Remove(libFooter);
                libFooter.Dispose();
                libFooter = null;
            }
            Label footer = UI.Lbl("Loading more...", 10f, Theme.Muted, false);
            footer.Margin = new Padding(4, 6, 4, 14);
            libFooter = footer;
            libraryFlow.Controls.Add(footer);

            try
            {
                ModSearchPage page = await ModrinthApi.SearchProjectsPageAsync(libType, libQuery, libOffset);
                if (myGen != searchGeneration) return;   // a new search replaced the list meanwhile

                libraryFlow.Controls.Remove(footer);
                footer.Dispose();
                libFooter = null;

                Point scrollPos = new Point(-libraryFlow.AutoScrollPosition.X, -libraryFlow.AutoScrollPosition.Y);
                int w = CardWidth();
                libraryFlow.SuspendLayout();
                foreach (ModSearchItem item in page.Items)
                    libraryFlow.Controls.Add(BuildLibraryCard(item, w, myGen));
                libraryFlow.ResumeLayout(true);
                libraryFlow.AutoScrollPosition = scrollPos;   // keep the view where it was

                libOffset += page.Items.Count;
                libTotal = page.Total;
                libHasMore = page.Items.Count > 0 && libOffset < libTotal;
            }
            catch (Exception ex)
            {
                if (myGen != searchGeneration) return;
                footer.Text = "Couldn't load more: " + ex.Message + "  (retrying shortly)";
                footer.ForeColor = Color.FromArgb(235, 90, 90);
                libRetryAt = DateTime.UtcNow.AddSeconds(5);
            }
            finally
            {
                libLoadingMore = false;
            }
        }

        Control BuildLibraryCard(ModSearchItem item, int width, int expectedGen)
        {
            RoundedPanel card = new RoundedPanel();
            card.Size = new Size(width, UI.S(104));
            card.BackColor = Theme.Item;
            card.BorderColor = Theme.Border;
            card.Margin = new Padding(0, 0, 0, UI.S(12));

            int picSize = UI.S(66);
            PictureBox pic = new PictureBox();
            pic.Size = new Size(picSize, picSize);
            pic.Location = new Point(UI.S(18), (card.Height - picSize) / 2);
            pic.SizeMode = PictureBoxSizeMode.Normal;
            pic.BackColor = Theme.Item;
            pic.Image = UI.CreatePlaceholder(item.Title, picSize);
            if (!string.IsNullOrWhiteSpace(item.IconUrl))
                LoadCardIconAsync(pic, item.IconUrl, expectedGen);

            ModernButton btnInstall = UI.Btn("Install", Theme.Accent, 100, 42);
            btnInstall.FitToText();
            btnInstall.Location = new Point(width - btnInstall.Width - UI.S(20), (card.Height - btnInstall.Height) / 2);
            btnInstall.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnInstall.Click += delegate
            {
                List<string> versions;
                try { versions = Store.Names(); }
                catch { versions = new List<string>(); }

                if (versions.Count == 0)
                {
                    MessageBox.Show(this, "There are no Minecraft versions yet.\nAsk an admin to add one first.",
                        "Which Version?", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                string chosen;
                using (VersionPickForm pick = new VersionPickForm(versions, item.Title))
                {
                    if (pick.ShowDialog(this) != DialogResult.OK) return;
                    chosen = pick.SelectedVersion;
                }
                if (string.IsNullOrEmpty(chosen)) return;

                using (InstallModForm dlg = new InstallModForm(item, chosen))
                {
                    dlg.ShowDialog(this);
                }
            };

            int textLeft = UI.S(18) + picSize + UI.S(16);
            int textWidth = width - textLeft - btnInstall.Width - UI.S(40);

            Label lblTitle = new Label();
            lblTitle.Text = item.Title;
            lblTitle.Font = Fx.CardTitle;
            lblTitle.ForeColor = Color.White;
            lblTitle.BackColor = Theme.Item;
            lblTitle.AutoSize = false;
            lblTitle.AutoEllipsis = true;
            lblTitle.Location = new Point(textLeft, UI.S(14));
            lblTitle.Size = new Size(textWidth, UI.S(28));
            lblTitle.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label lblDesc = new Label();
            lblDesc.Text = item.Description;
            lblDesc.Font = Fx.CardBody;
            lblDesc.ForeColor = Theme.Muted;
            lblDesc.BackColor = Theme.Item;
            lblDesc.AutoSize = false;
            lblDesc.AutoEllipsis = true;
            lblDesc.Location = new Point(textLeft, UI.S(44));
            lblDesc.Size = new Size(textWidth, UI.S(44));
            lblDesc.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            card.Controls.Add(pic);
            card.Controls.Add(lblTitle);
            card.Controls.Add(lblDesc);
            card.Controls.Add(btnInstall);
            return card;
        }

        async void LoadCardIconAsync(PictureBox pic, string iconUrl, int expectedGen)
        {
            Image img = await ModrinthApi.DownloadIconSafeAsync(iconUrl);
            if (img == null) return;

            if (pic.IsDisposed || expectedGen != searchGeneration)
            {
                img.Dispose();
                return;
            }

            Bitmap rounded = UI.RoundImage(img, pic.Width);
            img.Dispose();
            Image old = pic.Image;
            pic.Image = rounded;
            if (old != null) old.Dispose();
        }

        void DrawListItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            bool sel = (e.State & DrawItemState.Selected) != 0;

            using (Brush bg = new SolidBrush(Theme.Panel))
                e.Graphics.FillRectangle(bg, e.Bounds);

            Rectangle r = new Rectangle(e.Bounds.X + 2, e.Bounds.Y + 3, e.Bounds.Width - 6, e.Bounds.Height - 6);
            Color fill = sel ? Theme.Accent : (hover == e.Index ? Theme.ItemHover : Theme.Item);

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = UI.Round(r, UI.S(10)))
            using (Brush b = new SolidBrush(fill))
                e.Graphics.FillPath(b, p);

            Rectangle tr = new Rectangle(r.X + UI.S(16), r.Y, r.Width - UI.S(24), r.Height);
            TextRenderer.DrawText(e.Graphics, list.Items[e.Index].ToString(),
                Fx.ListItem, tr, Color.White,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }

        void LoadList(string select)
        {
            string keep = select;
            list.BeginUpdate();
            list.Items.Clear();
            try
            {
                foreach (string n in Store.Names()) list.Items.Add(n);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't read the versions folder:\n" + ex.Message,
                    "Minecraft Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            list.EndUpdate();
            if (keep != null)
            {
                int i = list.Items.IndexOf(keep);
                if (i >= 0) list.SelectedIndex = i;
            }
            UpdateRight();
        }

        void UpdateRight()
        {
            string n = list.SelectedItem as string;
            bool has = n != null;
            string username = string.IsNullOrWhiteSpace(txtUsername.Text) ? "Player" : txtUsername.Text.Trim();

            badge.Visible = admin && !AccessConfig.NormalUser;
            btnAdd.Visible = admin && !isLaunching;
            btnEdit.Visible = admin;
            btnDelete.Visible = admin;
            btnEdit.Enabled = has && !isLaunching;
            btnDelete.Enabled = has && !isLaunching;
            btnPlay.Enabled = has && !isLaunching;

            lblName.Text = has ? n : "No version selected";

            if (isLaunching)
            {
                lblHint.Text = "Minecraft is running as " + username + ". Window will reappear when closed.";
            }
            else if (has)
            {
                lblHint.Text = "Ready to launch as " + username + ".";
            }
            else if (list.Items.Count == 0)
            {
                lblHint.Text = admin ? "No versions yet. Press + to add one."
                                     : "No versions available yet. Ask an admin to add one.";
            }
            else
            {
                lblHint.Text = "Pick a version from the list on the left.";
            }

            cmdHolder.Visible = admin && has;
            if (admin && has)
            {
                try
                {
                    string raw = Store.ReadCommand(n);
                    txtCmd.Text = OfflineAccount.ApplyPlayerToCommand(raw, username);
                }
                catch { txtCmd.Text = ""; }
            }
        }

        // ---------- actions ----------
        async Task PlaySelectedAsync()
        {
            string n = list.SelectedItem as string;
            if (n == null || isLaunching) return;

            string username = string.IsNullOrWhiteSpace(txtUsername.Text) ? "Player" : txtUsername.Text.Trim();
            LauncherSettings.SaveUsername(username);

            string updatedCommand;
            try
            {
                string originalCmd = Store.ReadCommand(n);
                updatedCommand = OfflineAccount.ApplyPlayerToCommand(originalCmd, username);
                Store.Write(n, updatedCommand);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't update player username and UUID in the .bat file:\n" + ex.Message,
                    "Minecraft Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            isLaunching = true;
            UpdateRight();
            lblHint.Text = "Launching " + n + " as " + username + "...";

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "cmd.exe";
                psi.Arguments = "/c \"" + Store.PathOf(n) + "\"";
                psi.WorkingDirectory = Store.BaseDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;

                this.Hide();

                await Task.Run(delegate
                {
                    using (Process proc = Process.Start(psi))
                    {
                        if (proc != null)
                            proc.WaitForExit();
                    }
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't launch this version:\n" + ex.Message,
                    "Minecraft Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                isLaunching = false;
                if (!IsDisposed)
                {
                    this.Show();
                    this.BringToFront();
                    this.Activate();
                    UpdateRight();
                    lblHint.Text = "Minecraft closed. Ready to launch as " + username + ".";
                }
            }
        }

        void AddVersion()
        {
            if (!admin) return;
            using (EditorForm f = new EditorForm("Add Minecraft Version", "Add", "", "", null))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    Store.Write(f.VersionName, f.Command);
                    LoadList(f.VersionName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Couldn't save the version:\n" + ex.Message,
                        "Minecraft Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        void EditSelected()
        {
            if (!admin) return;
            string old = list.SelectedItem as string;
            if (old == null) return;

            string cmd = "";
            try { cmd = Store.ReadCommand(old); } catch { }

            using (EditorForm f = new EditorForm("Edit Minecraft Version", "Save", old, cmd, old))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    string nn = f.VersionName;
                    if (!string.Equals(nn, old, StringComparison.Ordinal))
                        File.Move(Store.PathOf(old), Store.PathOf(nn));
                    Store.Write(nn, f.Command);
                    LoadList(nn);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Couldn't save the changes:\n" + ex.Message,
                        "Minecraft Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    LoadList(old);
                }
            }
        }

        void DeleteSelected()
        {
            if (!admin) return;
            string n = list.SelectedItem as string;
            if (n == null) return;
            DialogResult r = MessageBox.Show(this,
                "Delete \"" + n + "\"?\nThis also deletes its .bat file.",
                "Delete version", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes) return;
            try
            {
                File.Delete(Store.PathOf(n));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't delete:\n" + ex.Message,
                    "Minecraft Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            LoadList(null);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.R) rDown = true;
            if (e.KeyCode == Keys.D4 || e.KeyCode == Keys.NumPad4) fourDown = true;

            if (e.Alt && rDown && fourDown)
            {
                rDown = false;
                fourDown = false;
                e.SuppressKeyPress = true;
                e.Handled = true;
                AdminGate();
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.R) rDown = false;
            if (e.KeyCode == Keys.D4 || e.KeyCode == Keys.NumPad4) fourDown = false;
            base.OnKeyUp(e);
        }

        // ---------- detect Minecraft started by another launcher (admin mode only) ----------
        Timer detectTimer;
        HashSet<int> seenMcPids = new HashSet<int>();
        bool detectBusy = false;

        void StartMinecraftDetection()
        {
            detectTimer = new Timer();
            detectTimer.Interval = 3000;
            detectTimer.Tick += async delegate { await DetectMinecraftTick(); };
            detectTimer.Start();
        }

        async Task DetectMinecraftTick()
        {
            if (detectBusy || IsDisposed) return;
            // not admin and not launching ourselves -> do nothing at all
            if (!admin && !isLaunching) return;

            detectBusy = true;
            try
            {
                List<McProc> found = await Task.Run(() => McDetector.Find());
                if (IsDisposed) return;

                // forget PIDs of processes that have exited
                seenMcPids.RemoveWhere(delegate (int pid) { return !found.Any(x => x.Pid == pid); });

                // Minecraft started by THIS launcher is never offered
                if (isLaunching)
                {
                    foreach (McProc f in found) seenMcPids.Add(f.Pid);
                    return;
                }

                if (!admin || !Visible) return;
                if (Application.OpenForms.Count > 1) return;   // another dialog is open, try again next tick

                foreach (McProc f in found)
                {
                    if (seenMcPids.Contains(f.Pid)) continue;
                    seenMcPids.Add(f.Pid);
                    OfferDetectedCommand(f);
                    break;
                }
            }
            catch { }
            finally { detectBusy = false; }
        }

        void OfferDetectedCommand(McProc p)
        {
            using (McDetectedForm d = new McDetectedForm())
            {
                if (d.ShowDialog(this) != DialogResult.Yes) return;
            }

            string cmd = McDetector.Sanitize(p.CommandLine);
            string name = McDetector.SuggestName(cmd);

            using (EditorForm f = new EditorForm("Add Minecraft Version", "Add", name, cmd, null))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    Store.Write(f.VersionName, f.Command);
                    LoadList(f.VersionName);
                    if (f.Command.Length > 8000)
                        MessageBox.Show(this,
                            "This command is longer than 8000 characters. Windows may refuse to run a .bat line this long.",
                            "Minecraft Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Couldn't save the version:\n" + ex.Message,
                        "Minecraft Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        void AdminGate()
        {
            if (AccessConfig.NormalUser) return;   // normal users have no admin mode and no password

            if (admin)
            {
                int choice;
                using (AdminMenuForm m = new AdminMenuForm())
                {
                    m.ShowDialog(this);
                    choice = m.Choice;
                }
                if (choice == AdminMenuForm.TurnOff)
                {
                    admin = false;
                    UpdateRight();
                }
                else if (choice == AdminMenuForm.ChangePw)
                {
                    using (PasswordSetupForm s = new PasswordSetupForm(true))
                    {
                        if (s.ShowDialog(this) == DialogResult.OK && AccessConfig.SetAdmin(s.NewPassword))
                            MessageBox.Show(this, "Password changed.", "Admin mode",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                }
                return;
            }

            using (PasswordForm pf = new PasswordForm())
            {
                if (pf.ShowDialog(this) == DialogResult.OK)
                {
                    admin = true;
                    UpdateRight();
                    MessageBox.Show(this, "Admin mode enabled.", "Admin mode",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
        }
    }
}
