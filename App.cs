// The tray icon and the panel.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LoadTray
{
    /// <summary>One drawn line: Level 0 project, 1 worktree, 2 process group, 3 note.</summary>
    class Item
    {
        public int Level;
        public string Text = "", Extra = "";
        public double Cpu;
        public long Mem;
    }

    static class View
    {
        public static readonly int Threads = Environment.ProcessorCount;
        static readonly CultureInfo Ua = CultureInfo.GetCultureInfo("uk-UA");

        public static double Share(double cores) { return Math.Min(1, cores / Threads); }
        public static string Percent(double share)
        {
            double p = share * 100;
            return p < 0.05 ? "0%" : p.ToString(p < 9.95 ? "0.0" : "0", Ua) + "%";
        }
        public static string Size(long bytes)
        {
            double g = bytes / 1073741824.0;
            return g >= 0.095 ? g.ToString(g < 9.95 ? "0.0" : "0", Ua) + " ГБ" : (bytes >> 20) + " МБ";
        }

        static bool Notable(double cpu, long mem) { return Share(cpu) >= 0.01 || mem >= 300L << 20; }

        /// <summary>Projects with their work first, then the largest of the rest.</summary>
        public static List<Item> Build(Snapshot s)
        {
            var items = new List<Item>();
            var quiet = new List<string>();
            foreach (var p in s.Rows.Where(r => r.Project != "").GroupBy(r => r.Project, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => Share(g.Sum(r => r.Cpu)) + g.Sum(r => r.Mem) / (double)s.MemTotal))
            {
                if (!Notable(p.Sum(r => r.Cpu), p.Sum(r => r.Mem))) { quiet.Add(p.Key); continue; }
                items.Add(new Item { Text = p.Key, Cpu = p.Sum(r => r.Cpu), Mem = p.Sum(r => r.Mem) });
                foreach (var t in p.GroupBy(r => r.Tree).OrderByDescending(g => g.Sum(r => r.Cpu)))
                {
                    double cpu = t.Sum(r => r.Cpu); long mem = t.Sum(r => r.Mem);
                    if (t.Key != "")
                    {
                        if (!Notable(cpu, mem)) continue;
                        items.Add(new Item { Level = 1, Text = t.Key, Extra = Tasks(s, p.Key, t.Key), Cpu = cpu, Mem = mem });
                    }
                    items.AddRange(Lines(t, 4));
                }
            }
            if (items.Count == 0) items.Add(new Item { Level = 3, Text = "Проєкти зараз нічого не навантажують" });
            if (quiet.Count > 0) items.Add(new Item { Level = 3, Text = "Тихо: " + string.Join(", ", quiet) });
            var other = s.Rows.Where(r => r.Project == "").ToList();
            items.Add(new Item { Text = "Інше", Cpu = other.Sum(r => r.Cpu), Mem = other.Sum(r => r.Mem) });
            items.AddRange(Lines(other, 5));
            foreach (string note in new[] { s.WslNote, s.DockerNote })
                if (note != "") items.Add(new Item { Level = 3, Text = note });
            return items;
        }

        static string Tasks(Snapshot s, string project, string tree)
        {
            return string.Join(", ", s.Tasks.Where(t => t[0] == project && t[1] == tree).Select(t => t[2]).Distinct().Take(3));
        }

        /// <summary>Limits worth a line: those of a single model only once they are used.</summary>
        public static List<Limit> Shown(Snapshot s) { return s.Limits.Where(l => !l.Model || Used(l) >= 1).ToList(); }

        /// <summary>A window that has ended since the measurement starts again from nothing.</summary>
        public static double Used(Limit l) { return Over(l) ? 0 : l.Percent; }
        static bool Over(Limit l) { return l.Resets != DateTime.MinValue && l.Resets <= DateTime.UtcNow; }

        public static string Until(Limit l)
        {
            if (l.Resets == DateTime.MinValue) return "";
            var t = l.Resets - DateTime.UtcNow;
            if (t <= TimeSpan.Zero) return "вже скинувся";
            return t.TotalDays >= 1 ? (int)t.TotalDays + " д" + (t.Hours > 0 ? " " + t.Hours + " год" : "") : t.TotalHours >= 1 ? (int)t.TotalHours + " год " + t.Minutes + " хв" : Math.Max(1, t.Minutes) + " хв";
        }

        /// <summary>When the number was measured, if that is no longer recent.</summary>
        public static string Age(Limit l)
        {
            var age = DateTime.UtcNow - l.Measured;
            if (age.TotalMinutes < (l.Who == "Claude" ? 30 : 720)) return "";
            var at = l.Measured.ToLocalTime();
            return at.Date == DateTime.Today ? " (о " + at.ToString("H:mm") + ")" : " (" + at.ToString("dd.MM") + ")";
        }

        static IEnumerable<Item> Lines(IEnumerable<Row> rows, int most)
        {
            return rows.GroupBy(r => r.Label)
                .Select(g => new Item { Level = 2, Text = g.Key + (g.Sum(r => r.Count) > 1 ? " ×" + g.Sum(r => r.Count) : ""), Cpu = g.Sum(r => r.Cpu), Mem = g.Sum(r => r.Mem) })
                .Where(i => Notable(i.Cpu, i.Mem))
                .OrderByDescending(i => Share(i.Cpu) + i.Mem / 64e9).Take(most);
        }

        public static string Tip(Snapshot s)
        {
            var top = s.Rows.Where(r => r.Project != "").GroupBy(r => r.Project).OrderByDescending(g => g.Sum(r => r.Cpu)).FirstOrDefault();
            string text = "ПК " + Percent(s.Cpu) + ", " + Size(s.MemUsed);
            if (top != null && Share(top.Sum(r => r.Cpu)) >= 0.01)
                text += "\n" + (top.Key.Length > 14 ? top.Key.Substring(0, 13) + "…" : top.Key) + " " + Percent(Share(top.Sum(r => r.Cpu))) + ", " + Size(top.Sum(r => r.Mem));
            var most = s.Limits.Where(l => !l.Model).GroupBy(l => l.Who).Select(g => g.Key + " " + Math.Round(g.Max(l => Used(l))) + "%").ToArray();
            if (most.Length > 0) text += "\n" + string.Join(", ", most);
            return text.Length > 63 ? text.Substring(0, 62) + "…" : text; // 63 is the limit of NotifyIcon
        }

        public static string Dump(Snapshot s)
        {
            var b = new StringBuilder();
            b.AppendLine("PC " + Percent(s.Cpu) + "  " + Size(s.MemUsed) + " / " + Size(s.MemTotal));
            b.AppendLine("WSL2 " + Percent(Share(s.WslCpu)) + "  " + Size(s.WslUsed) + " + cache " + Size(s.WslCache));
            foreach (var l in s.Limits) b.AppendLine("limit " + l.Who + " " + l.Window + Age(l) + "  " + Used(l) + "%  " + Until(l));
            foreach (var i in Build(s))
                b.AppendLine(new string(' ', i.Level * 2) + i.Text + (i.Extra == "" ? "" : " [" + i.Extra + "]") + (i.Level == 3 ? "" : "  " + Percent(Share(i.Cpu)) + "  " + Size(i.Mem)));
            return b.ToString();
        }
    }

    class Panel : Form
    {
        static readonly Color Back = Color.FromArgb(32, 32, 36), Line = Color.FromArgb(54, 54, 60), Track = Color.FromArgb(58, 58, 65),
            Bright = Color.FromArgb(240, 240, 243), Soft = Color.FromArgb(200, 200, 206), Dim = Color.FromArgb(150, 150, 158);
        public static readonly Color Calm = Color.FromArgb(150, 150, 158), Green = Color.FromArgb(76, 195, 122),
            Amber = Color.FromArgb(240, 178, 62), Red = Color.FromArgb(238, 88, 88);

        Snapshot shot;
        List<Item> items = new List<Item>();
        List<Limit> limits = new List<Limit>();
        int scroll, full, rightEdge, floor;
        public DateTime HiddenAt = DateTime.MinValue;
        readonly float k;
        readonly Font normal, bold, small;

        public Panel()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false; TopMost = true; DoubleBuffered = true; KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Back;
            Text = "Навантаження";
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
            normal = new Font("Segoe UI", 13 * k, GraphicsUnit.Pixel);
            bold = new Font("Segoe UI Semibold", 13 * k, GraphicsUnit.Pixel);
            small = new Font("Segoe UI", 12 * k, GraphicsUnit.Pixel);
            Width = P(420);
            ChooseSpot();
            Deactivate += delegate { HidePanel(); };
            KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) HidePanel(); };
            MouseWheel += delegate(object s, MouseEventArgs e) { ScrollTo(scroll - e.Delta / 2); };
        }

        int P(double v) { return (int)Math.Round(v * k); }

        protected override CreateParams CreateParams
        {
            get { var c = base.CreateParams; c.ExStyle |= 0x80; c.ClassStyle |= 0x20000; return c; } // not in Alt+Tab; shadow
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2;
            try { Native.DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch (Exception) { }
        }

        void ScrollTo(int to)
        {
            scroll = Math.Max(0, Math.Min(to, full - Height));
            Invalidate();
        }

        public void HidePanel()
        {
            if (!Visible) return;
            HiddenAt = DateTime.UtcNow;
            Hide();
        }

        public void ShowPanel()
        {
            scroll = 0;
            ChooseSpot();
            Place();
            Show();
            Native.SetForegroundWindow(Handle);
        }

        public void Update(Snapshot s)
        {
            shot = s;
            items = View.Build(s);
            limits = View.Shown(s);
            Place();
            ScrollTo(scroll);
        }

        void Place()
        {
            full = P(116) + LimitsHeight() + items.Sum(i => RowHeight(i)) + P(10);
            int top = Screen.PrimaryScreen.WorkingArea.Top;
            int h = Math.Min(full, floor - top - P(24));
            Bounds = new Rectangle(rightEdge - Width - P(12), floor - h - P(12), Width, h);
        }

        /// <summary>Where the panel stands, chosen once each time it opens so that it does not jump later.</summary>
        void ChooseSpot()
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            rightEdge = area.Right;
            floor = area.Bottom;
            // A taskbar that hides itself is not taken out of the working area, so ask where it stands when shown.
            var bar = new Native.AppBar();
            bar.Size = Marshal.SizeOf(bar);
            if (Native.SHAppBarMessage(5, ref bar) != IntPtr.Zero)
            {
                if (bar.Edge == 3) floor = Math.Min(floor, bar.Top);
                if (bar.Edge == 2) rightEdge = Math.Min(rightEdge, bar.Left);
            }
            // Windows keeps the menu of hidden icons above every ordinary window: stand to the left of it.
            IntPtr menu = Native.FindWindow("TopLevelWindowForOverflowXamlIsland", null);
            Native.Rect r;
            if (menu != IntPtr.Zero && Native.IsWindowVisible(menu) && Native.GetWindowRect(menu, out r)
                && r.Left - Width - P(24) >= area.Left) rightEdge = Math.Min(rightEdge, r.Left);
        }

        int LimitsHeight() { return limits.Count == 0 ? 0 : P(38) + limits.Count * P(22); }

        int RowHeight(Item i) { return P(i.Level == 0 ? 32 : 22); }

        public static Color Heat(double share, double amber, double red) { return share >= red ? Red : share >= amber ? Amber : Green; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            if (shot == null)
            {
                Write(g, "Збираю дані…", normal, Soft, new Rectangle(P(16), 0, Width - P(32), Height), false);
                return;
            }
            g.TranslateTransform(0, -scroll);
            int left = P(16), right = Width - P(16), gap = P(20), half = (right - left - gap) / 2;
            double mem = shot.MemUsed / (double)Math.Max(1, shot.MemTotal);
            Meter(g, left, half, "CPU", View.Percent(shot.Cpu), shot.Cpu, Heat(shot.Cpu, .6, .85));
            Meter(g, left + half + gap, half, "RAM", View.Size(shot.MemUsed) + " із " + View.Size(shot.MemTotal), mem, Heat(mem, .85, .92));
            if (shot.WslSeen)
                Write(g, "WSL2: " + View.Percent(View.Share(shot.WslCpu)) + " CPU, " + View.Size(shot.WslUsed) + " зайнято + " + View.Size(shot.WslCache) + " кешу",
                    small, Dim, new Rectangle(left, P(62), right - left, P(22)), false);

            DrawLimits(g, left, right, P(90));

            int cpuRight = right - P(76), y = P(92) + LimitsHeight();
            Write(g, "CPU", small, Dim, new Rectangle(cpuRight - P(60), y, P(60), P(20)), true);
            Write(g, "RAM", small, Dim, new Rectangle(right - P(70), y, P(70), P(20)), true);
            Write(g, "% від усього ПК", small, Dim, new Rectangle(left, y, P(200), P(20)), false);
            y = P(116) + LimitsHeight();
            foreach (var i in items)
            {
                int h = RowHeight(i), top = y;
                if (i.Level == 0)
                {
                    using (var pen = new Pen(Line)) g.DrawLine(pen, left, y + P(3), right, y + P(3));
                    top += P(6); h -= P(6);
                }
                var font = i.Level == 0 ? bold : i.Level == 1 ? normal : small;
                var color = i.Level == 0 ? Bright : i.Level == 1 ? Soft : Dim;
                int x = left + (i.Level == 3 ? 0 : i.Level * P(12));
                int end = i.Level == 3 ? right : cpuRight - P(56);
                Write(g, i.Text, font, color, new Rectangle(x, top, end - x, h), false);
                if (i.Extra != "")
                {
                    int w = TextRenderer.MeasureText(g, i.Text, font, Size.Empty, TextFormatFlags.NoPadding).Width + P(8);
                    if (x + w < end) Write(g, i.Extra, small, Dim, new Rectangle(x + w, top, end - x - w, h), false);
                }
                if (i.Level != 3)
                {
                    double share = View.Share(i.Cpu);
                    Write(g, View.Percent(share), font, share >= .25 ? Amber : color, new Rectangle(cpuRight - P(60), top, P(60), h), true);
                    Write(g, View.Size(i.Mem), font, color, new Rectangle(right - P(74), top, P(74), h), true);
                }
                y += RowHeight(i);
            }
        }

        void DrawLimits(Graphics g, int left, int right, int y)
        {
            if (limits.Count == 0) return;
            using (var pen = new Pen(Line)) g.DrawLine(pen, left, y, right, y);
            y += P(6);
            Write(g, "Ліміти", bold, Bright, new Rectangle(left, y, P(150), P(22)), false);
            Write(g, "до скидання", small, Dim, new Rectangle(right - P(100), y, P(100), P(22)), true);
            y += P(24);
            foreach (var l in limits)
            {
                double share = View.Used(l) / 100;
                int name = TextRenderer.MeasureText(g, l.Who, normal, Size.Empty, TextFormatFlags.NoPadding).Width + P(6);
                Write(g, l.Who, normal, Soft, new Rectangle(left, y, name, P(22)), false);
                Write(g, l.Window + View.Age(l), small, Dim, new Rectangle(left + name, y, P(158) - name, P(22)), false);
                Bar(g, left + P(164), y + P(9), P(80), P(5), Track);
                Bar(g, left + P(164), y + P(9), Math.Max(P(5), (int)(P(80) * Math.Min(1, share))), P(5), Heat(share, .7, .9));
                Write(g, Math.Round(share * 100) + "%", normal, share >= .9 ? Red : share >= .7 ? Amber : Soft, new Rectangle(left + P(248), y, P(42), P(22)), true);
                Write(g, View.Until(l), small, Dim, new Rectangle(right - P(94), y, P(94), P(22)), true);
                y += P(22);
            }
        }

        void Meter(Graphics g, int x, int w, string name, string value, double share, Color color)
        {
            Write(g, name, small, Dim, new Rectangle(x, P(14), w, P(20)), false);
            Write(g, value, bold, Bright, new Rectangle(x + P(36), P(14), w - P(36), P(20)), true);
            Bar(g, x, P(42), w, P(6), Track);
            Bar(g, x, P(42), Math.Max(P(6), (int)(w * Math.Min(1, share))), P(6), color);
        }

        static void Bar(Graphics g, int x, int y, int w, int h, Color color)
        {
            using (var path = new GraphicsPath())
            using (var brush = new SolidBrush(color))
            {
                path.AddArc(x, y, h, h, 90, 180);
                path.AddArc(x + w - h, y, h, h, 270, 180);
                path.CloseFigure();
                g.FillPath(brush, path);
            }
        }

        static void Write(Graphics g, string text, Font font, Color color, Rectangle box, bool toRight)
        {
            TextRenderer.DrawText(g, text, font, box, color, Back, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsTranslateTransform
                | (toRight ? TextFormatFlags.Right : TextFormatFlags.Left));
        }
    }

    class Tray : ApplicationContext
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "LoadTray";
        const double Slow = 10, Fast = 2;

        readonly NotifyIcon icon = new NotifyIcon();
        readonly Panel panel = new Panel();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Thread worker;
        volatile bool open, stop;
        int shown = -1, level, waiting, waited;

        public Tray()
        {
            var handle = panel.Handle; // the worker needs it for BeginInvoke before the panel is first shown
            var menu = new ContextMenuStrip();
            menu.Items.Add("Показати", null, delegate { Open(); });
            var auto = new ToolStripMenuItem("Запускати разом із Windows");
            auto.Click += delegate
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                    if (auto.Checked) key.DeleteValue(RunName, false);
                    else key.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
            };
            menu.Opening += delegate
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                    auto.Checked = key != null && string.Equals(key.GetValue(RunName) as string, "\"" + Application.ExecutablePath + "\"", StringComparison.OrdinalIgnoreCase);
            };
            menu.Items.Add(auto);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Вийти", null, delegate { ExitThread(); });
            icon.ContextMenuStrip = menu;
            icon.Text = "Навантаження: збираю дані…";
            icon.MouseClick += delegate(object s, MouseEventArgs e)
            {
                // The click on the icon has already closed an open panel by taking the focus from it.
                if (e.Button == MouseButtons.Left && (DateTime.UtcNow - panel.HiddenAt).TotalMilliseconds > 300) Open();
            };
            panel.VisibleChanged += delegate { open = panel.Visible; if (open) wake.Set(); };
            Draw(0, 0);
            icon.Visible = true;
            worker = new Thread(Work) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
            worker.Start();
        }

        void Open() { if (!panel.Visible) panel.ShowPanel(); }

        void Work()
        {
            using (var sampler = new Sampler())
            {
                sampler.Sample(Fast);
                int early = 3; // the first samples come quickly, so that the panel is not empty after the start
                while (!stop)
                {
                    wake.WaitOne(TimeSpan.FromSeconds(open || early > 0 ? Fast : Slow));
                    if (stop) break;
                    if (early > 0) early--;
                    try
                    {
                        var s = sampler.Sample(open || early > 0 ? Fast : Slow);
                        panel.BeginInvoke((Action)delegate { Show(s); });
                    }
                    catch (Exception) { if (stop) break; }
                }
            }
        }

        void Show(Snapshot s)
        {
            panel.Update(s);
            icon.Text = View.Tip(s);
            double mem = s.MemUsed / (double)s.MemTotal;
            double work = View.Share(s.Rows.Where(r => r.Project != "").Sum(r => r.Cpu));
            int now = s.Cpu >= .85 || mem >= .92 ? 3 : s.Cpu >= .6 || mem >= .85 ? 2 : work >= .02 ? 1 : 0;
            // The colour changes only after the load has held for about 12 seconds.
            if (now == level) waited = 0;
            else if (now != waiting) { waiting = now; waited = Environment.TickCount; }
            else if (waited != 0 && Environment.TickCount - waited >= 9500) { level = now; waited = 0; }
            if (now == level) waiting = level;
            Draw(s.Cpu, level);
        }

        void Draw(double cpu, int colour)
        {
            int size = SystemInformation.SmallIconSize.Width, tall = size - 4;
            int fill = Math.Max(1, (int)Math.Round(tall * cpu));
            int id = fill * 10 + colour;
            if (id == shown) return;
            shown = id;
            using (var b = new Bitmap(size, size))
            {
                using (var g = Graphics.FromImage(b))
                using (var frame = new Pen(Panel.Calm))
                using (var brush = new SolidBrush(new[] { Panel.Calm, Panel.Green, Panel.Amber, Panel.Red }[colour]))
                {
                    int w = size / 2 + 2, x = (size - w) / 2;
                    g.DrawRectangle(frame, x, 0, w - 1, size - 1);
                    g.FillRectangle(brush, x + 2, size - 2 - fill, w - 4, fill);
                }
                IntPtr h = b.GetHicon();
                var old = icon.Icon;
                using (var borrowed = Icon.FromHandle(h)) icon.Icon = (Icon)borrowed.Clone();
                Native.DestroyIcon(h);
                if (old != null) old.Dispose();
            }
        }

        protected override void ExitThreadCore()
        {
            icon.Visible = false;
            stop = true;
            wake.Set();
            worker.Join(3000);
            base.ExitThreadCore();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length > 0 && args[0] == "--check") { Check(args.Length > 1 ? args[1] : null); return; }
            bool first;
            using (new Mutex(true, "LoadTray.SingleInstance", out first))
                if (first) Application.Run(new Tray());
        }

        /// <summary>--check [file.png]: prints a few samples as text and saves a picture of the panel.</summary>
        static void Check(string picture)
        {
            var o = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            using (var sampler = new Sampler())
            {
                Snapshot s = sampler.Sample(2);
                for (int i = 0; i < 5; i++)
                {
                    Thread.Sleep(2000);
                    s = sampler.Sample(2);
                }
                o.WriteLine(View.Dump(s));
                if (picture == null) return;
                using (var p = new Panel())
                {
                    p.Update(s);
                    using (var b = new Bitmap(p.Width, p.Height))
                    {
                        p.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height));
                        b.Save(picture);
                    }
                }
            }
        }
    }
}
