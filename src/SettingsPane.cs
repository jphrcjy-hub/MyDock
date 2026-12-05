using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace MyDock
{
    // ---------------------------------------------------------------- 系统对话框深色标题栏
    internal static class SysDark
    {
        [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true)]
        private static extern int SetPreferredAppMode(int mode);
        [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#136")]
        private static extern void FlushMenuThemes();
        [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#133", SetLastError = true)]
        private static extern bool AllowDarkModeForWindow(IntPtr h, bool allow);
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumProc cb, IntPtr p);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr h);
        private delegate bool EnumProc(IntPtr h, IntPtr p);
        private static bool _on;

        // 2 = AllowDark：标题栏/系统对话框跟随系统主题（Win10 1903+ / Win11）
        public static void Enable()
        {
            if (_on) return;
            _on = true;
            try { SetPreferredAppMode(2); FlushMenuThemes(); }
            catch { }
        }

        private static void Paint(IntPtr h, bool dark)
        {
            try { AllowDarkModeForWindow(h, dark); } catch { }
            int v = dark ? 1 : 0;
            try { DwmSetWindowAttribute(h, 20, ref v, 4); } catch { }
            try { DwmSetWindowAttribute(h, 19, ref v, 4); } catch { }
        }

        // 把本进程里已经弹出的系统对话框挨个套上跟随系统的标题栏
        public static int Follow()
        {
            int n = 0;
            uint me = (uint)Process.GetCurrentProcess().Id;
            bool dark = !Theme.IsLight();
            try
            {
                EnumWindows(delegate(IntPtr h, IntPtr p)
                {
                    uint pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (pid != me || !IsWindowVisible(h)) return true;
                    System.Text.StringBuilder sb = new System.Text.StringBuilder(64);
                    GetClassName(h, sb, 64);
                    if (sb.ToString() == "#32770") { Paint(h, dark); n++; }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return n;
        }
    }

    // ---------------------------------------------------------------- 系统主题
    internal static class Theme
    {        // Windows 10/11：应用主题 0=深色 1=浅色
        public static bool IsLight()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("AppsUseLightTheme");
                        if (v != null) return Convert.ToInt32(v) != 0;
                    }
                }
            }
            catch { }
            return false;
        }
    }

    // ---------------------------------------------------------------- 配色
    internal static class Pal2
    {
        public static Color Bg, Card, CardBorder, Ink, Label, Muted, Input, InputBorder, Accent, AccentHover, Track, Btn, BtnHover, BtnBorder;

        public static void Load(bool light)
        {
            if (light)
            {
                Bg = Color.FromArgb(244, 245, 248);
                Card = Color.FromArgb(255, 255, 255);
                CardBorder = Color.FromArgb(226, 229, 235);
                Ink = Color.FromArgb(24, 28, 34);
                Label = Color.FromArgb(70, 78, 90);
                Muted = Color.FromArgb(138, 146, 158);
                Input = Color.FromArgb(252, 253, 254);
                InputBorder = Color.FromArgb(212, 217, 224);
                Accent = Color.FromArgb(45, 106, 235);
                AccentHover = Color.FromArgb(30, 92, 222);
                Track = Color.FromArgb(226, 230, 236);
                Btn = Color.FromArgb(246, 247, 249);
                BtnHover = Color.FromArgb(237, 239, 243);
                BtnBorder = Color.FromArgb(214, 219, 226);
            }
            else
            {
                Bg = Color.FromArgb(24, 26, 30);
                Card = Color.FromArgb(35, 37, 42);
                CardBorder = Color.FromArgb(51, 55, 62);
                Ink = Color.FromArgb(235, 238, 243);
                Label = Color.FromArgb(178, 185, 195);
                Muted = Color.FromArgb(120, 128, 140);
                Input = Color.FromArgb(28, 30, 35);
                InputBorder = Color.FromArgb(58, 62, 70);
                Accent = Color.FromArgb(74, 132, 246);
                AccentHover = Color.FromArgb(96, 148, 250);
                Track = Color.FromArgb(52, 56, 63);
                Btn = Color.FromArgb(44, 47, 53);
                BtnHover = Color.FromArgb(52, 56, 63);
                BtnBorder = Color.FromArgb(62, 67, 75);
            }
        }
    }

    // ---------------------------------------------------------------- 绘制小工具
    internal static class Ui
    {
        // 自绘控件用：取宿主底色，避免控件自己留出“异色块”
        public static Color Host(Control c)
        {
            Control p = c == null ? null : c.Parent;
            if (p != null && p.BackColor != Color.Transparent && p.BackColor.A >= 255) return p.BackColor;
            return Pal2.Card;
        }

        public static void Fill(Graphics g, Control c)
        {
            using (SolidBrush b = new SolidBrush(Host(c))) g.FillRectangle(b, 0, 0, c.Width, c.Height);
        }
    }

    // ---------------------------------------------------------------- 圆角卡片
    internal class Card : Panel
    {
        public Card()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            BackColor = Color.Transparent;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath p = Gfx.Round(r, 14))
            {
                using (SolidBrush b = new SolidBrush(Pal2.Card)) g.FillPath(b, p);
                using (Pen pen = new Pen(Pal2.CardBorder)) g.DrawPath(pen, p);
            }
        }
    }

    // ---------------------------------------------------------------- 自绘滑条
    internal class Slider : Control
    {
        public event EventHandler ValueChanged;
        private int _min, _max = 100, _val = 50;
        public int Step = 1;   // 值的最小步进（图标尺寸用 4px 一档）
        private bool _hot, _drag;
        private float _grow;   // 悬停/拖动时圆点的放大进度（0~1，做平滑过渡）
        private Timer _ani;

        private void EnsureAnim()
        {
            if (_ani != null) return;
            _ani = new Timer();
            _ani.Interval = 16;
            _ani.Tick += delegate
            {
                float target = (_hot || _drag) ? 1f : 0f;
                float d = target - _grow;
                if (Math.Abs(d) < 0.03f) { _grow = target; _ani.Stop(); }
                else _grow += d * 0.25f;
                Invalidate();
            };
            Disposed += delegate { if (_ani != null) { _ani.Stop(); _ani.Dispose(); } };
        }

        private void Animate()
        {
            EnsureAnim();
            if (!_ani.Enabled) _ani.Start();
        }

        public Slider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Height = 22;
            Cursor = Cursors.Hand;
        }

        public int Minimum { get { return _min; } set { _min = value; if (_val < _min) _val = _min; Invalidate(); } }
        public int Maximum { get { return _max; } set { _max = value; if (_val > _max) _val = _max; Invalidate(); } }

        public int Value
        {
            get { return _val; }
            set
            {
                int v = value;
                if (v < _min) v = _min;
                if (v > _max) v = _max;
                if (v == _val) return;
                _val = v;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Ui.Fill(g, this);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int d = 13 + (int)Math.Round(3 * _grow);   // 圆点 13→16
            int pad = d / 2 + 1;                        // 两端留出半径，圆点不再被切掉
            int th = 4;
            int ty = (Height - th) / 2;
            int tw = Width - 1 - pad * 2;
            if (tw < 2) tw = 2;

            bool off = !Enabled;
            Color trackC = off ? Blend(Pal2.Track, Pal2.Card, 0.55f) : Pal2.Track;
            Color accC = off ? Blend(Pal2.Accent, Pal2.Card, 0.55f) : Pal2.Accent;

            using (GraphicsPath p = Gfx.Round(new Rectangle(pad, ty, tw, th), th))
            using (SolidBrush b = new SolidBrush(trackC))
                g.FillPath(b, p);

            float k = _max > _min ? (_val - _min) / (float)(_max - _min) : 0f;
            int x = pad + (int)Math.Round(tw * k);
            if (x - pad > 1)
            {
                using (GraphicsPath p = Gfx.Round(new Rectangle(pad, ty, x - pad, th), th))
                using (SolidBrush b = new SolidBrush(accC))
                    g.FillPath(b, p);
            }

            int cx = x - d / 2;
            int cy = (Height - d) / 2;
            // 圆点投影，让它在浅色底上有层次
            using (GraphicsPath p = Gfx.Circle(new RectangleF(cx + 0.5f, cy + 1.5f, d, d)))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(28, Pal2.Ink.R, Pal2.Ink.G, Pal2.Ink.B)))
                g.FillPath(b, p);
            using (GraphicsPath p = Gfx.Circle(new RectangleF(cx, cy, d, d)))
            {
                using (SolidBrush b = new SolidBrush(off ? Blend(Color.White, Pal2.Card, 0.35f) : Color.White)) g.FillPath(b, p);
                using (Pen pen = new Pen(accC, _hot || _drag ? 1.8f : 1.5f)) g.DrawPath(pen, p);
            }
        }

        private static Color Blend(Color a, Color b, float k)
        {
            if (k < 0f) k = 0f;
            if (k > 1f) k = 1f;
            return Color.FromArgb(
                (int)Math.Round(a.R + (b.R - a.R) * k),
                (int)Math.Round(a.G + (b.G - a.G) * k),
                (int)Math.Round(a.B + (b.B - a.B) * k));
        }

        private void SetFromX(int x)
        {
            int d = 13 + (int)Math.Round(3 * _grow);
            int pad = d / 2 + 1;
            float k = (x - pad) / (float)Math.Max(1, Width - 1 - pad * 2);
            if (k < 0f) k = 0f;
            if (k > 1f) k = 1f;
            int v = _min + (int)Math.Round(k * (_max - _min));
            if (Step > 1)
            {
                v = _min + (int)Math.Round((v - _min) / (double)Step) * Step;
                if (v > _max) v = _max;
                if (v < _min) v = _min;
            }
            Value = v;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _drag = true;
            Capture = true;          // 拖出控件范围也要继续跟随，边拖边改
            Animate();
            SetFromX(e.X);
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_drag) SetFromX(e.X);
            if (!_hot) { _hot = true; Animate(); Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _drag = false;
            Capture = false;
            Animate();
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hot) { _hot = false; Animate(); Invalidate(); }
        }
    }

    // ---------------------------------------------------------------- 自绘按钮
    internal class FlatBtn : Control
    {
        public bool Accent;
        private bool _hot, _down;

        public FlatBtn()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Height = 32;
            Cursor = Cursors.Hand;
            Font = new Font("Microsoft YaHei UI", 9f);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Ui.Fill(g, this);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            Color fill = Accent
                ? (_down ? Pal2.Accent : (_hot ? Pal2.AccentHover : Pal2.Accent))
                : (_down ? Pal2.BtnHover : (_hot ? Pal2.BtnHover : Pal2.Btn));
            Color text = Accent ? Color.White : Pal2.Ink;
            using (GraphicsPath p = Gfx.Round(r, 8))
            {
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                if (!Accent)
                    using (Pen pen = new Pen(Pal2.BtnBorder)) g.DrawPath(pen, p);
            }
            Rectangle tr = new Rectangle(0, 0, Width, Height);
            TextRenderer.DrawText(g, Text, Font, tr, text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hot = false; _down = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _down = true; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _down = false; Invalidate(); }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); Invalidate(); }
    }

    // ---------------------------------------------------------------- 自绘勾选
    internal class FlatCheck : Control
    {
        private bool _checked;

        public event EventHandler CheckedChanged;

        public FlatCheck()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Height = 26;
            Cursor = Cursors.Hand;
            Font = new Font("Microsoft YaHei UI", 9f);
        }

        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked == value) return;
                _checked = value;
                Invalidate();
                if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Ui.Fill(g, this);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int box = 17;
            int by = (Height - box) / 2;
            Rectangle r = new Rectangle(1, by, box - 1, box - 1);
            using (GraphicsPath p = Gfx.Round(r, 5))
            {
                using (SolidBrush b = new SolidBrush(_checked ? Pal2.Accent : Pal2.Input)) g.FillPath(b, p);
                using (Pen pen = new Pen(_checked ? Pal2.Accent : Pal2.InputBorder)) g.DrawPath(pen, p);
                if (_checked)
                {
                    using (Pen pen = new Pen(Color.White, 1.8f))
                    {
                        g.DrawLine(pen, r.X + 4, r.Y + 8.5f, r.X + 7, r.Y + 12f);
                        g.DrawLine(pen, r.X + 7, r.Y + 12f, r.X + 12.5f, r.Y + 5.5f);
                    }
                }
            }
            TextRenderer.DrawText(g, Text, Font, new Rectangle(box + 6, 0, Width - box - 6, Height), Pal2.Ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            Checked = !Checked;
        }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
    }

    // ---------------------------------------------------------------- 自绘下拉框（无箭头、带边框）
    internal class Select : Control
    {
        private readonly List<string> _items = new List<string>();
        private int _sel = -1;
        private bool _hot;
        private SelectPopup _popup;

        public event EventHandler SelectedIndexChanged;

        public Select()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Height = 32;
            Cursor = Cursors.Hand;
            Font = new Font("Microsoft YaHei UI", 9.5f);
        }

        public List<string> Items { get { return _items; } }

        public int SelectedIndex
        {
            get { return _sel; }
            set
            {
                int v = value;
                if (v >= _items.Count) v = _items.Count - 1;
                if (v < -1) v = -1;
                if (v == _sel) return;
                _sel = v;
                Invalidate();
                if (SelectedIndexChanged != null) SelectedIndexChanged(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Ui.Fill(g, this);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath p = Gfx.Round(r, 8))
            {
                using (SolidBrush b = new SolidBrush(Pal2.Input)) g.FillPath(b, p);
                using (Pen pen = new Pen(_hot || (_popup != null && _popup.Visible) ? Pal2.Accent : Pal2.InputBorder))
                    g.DrawPath(pen, p);
            }
            string t = _sel >= 0 && _sel < _items.Count ? _items[_sel] : "";
            TextRenderer.DrawText(g, t, Font, new Rectangle(12, 0, Width - 20, Height), Pal2.Ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hot = false; Invalidate(); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_popup != null && _popup.Visible) { _popup.Close(); return; }
            _popup = new SelectPopup(this);
            _popup.Open();
        }
    }

    // 快捷键输入框：点一下进入“按下组合键”状态，按完就定型。
    // 存的是 "Ctrl+Alt+D" 这种字符串，DockApp 那边解析后用 RegisterHotKey 注册。
    internal class HotkeyBox : Control
    {
        private bool _hot;
        private bool _cap;
        private string _combo = "";

        public event EventHandler ComboChanged;

        public HotkeyBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Height = 30;
            Cursor = Cursors.Hand;
            TabStop = true;
            Font = new Font("Microsoft YaHei UI", 9.5f);
        }

        public string Combo
        {
            get { return _combo; }
            set { _combo = value == null ? "" : value.Trim(); Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Ui.Fill(g, this);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath p = Gfx.Round(r, 8))
            {
                using (SolidBrush b = new SolidBrush(Pal2.Input)) g.FillPath(b, p);
                using (Pen pen = new Pen(_cap || _hot ? Pal2.Accent : Pal2.InputBorder)) g.DrawPath(pen, p);
            }
            string t = _cap ? "按下组合键…" : (_combo.Length == 0 ? "未设置（点击设置）" : _combo);
            Color c = _cap ? Pal2.Accent : (_combo.Length == 0 ? Pal2.Muted : Pal2.Ink);
            TextRenderer.DrawText(g, t, Font, new Rectangle(12, 0, Width - 20, Height), c,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hot = false; Invalidate(); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_cap) return;
            _cap = true;
            Focus();
            Invalidate();
        }

        // 进入捕获后，所有按键先过这里，方向键/Tab/回车也不会被对话框导航吃掉
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (!_cap) return base.ProcessCmdKey(ref msg, keyData);

            Keys k = keyData & Keys.KeyCode;
            Keys m = keyData & Keys.Modifiers;

            if (k == Keys.Escape) { _cap = false; Invalidate(); return true; }
            if (k == Keys.Back || k == Keys.Delete) { SetCombo(""); _cap = false; return true; }

            // 只按了修饰键：继续等主键
            if (k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.Menu ||
                k == Keys.LWin || k == Keys.RWin || k == Keys.None) return true;

            bool fn = k >= Keys.F1 && k <= Keys.F24;
            if (m == Keys.None && !fn) { Invalidate(); return true; }   // 裸字母不收，免得误触打字

            string s = "";
            if ((m & Keys.Control) != 0) s += "Ctrl+";
            if ((m & Keys.Alt) != 0) s += "Alt+";
            if ((m & Keys.Shift) != 0) s += "Shift+";
            s += KeyName(k);
            SetCombo(s);
            _cap = false;
            return true;
        }

        private static string KeyName(Keys k)
        {
            if (k >= Keys.D0 && k <= Keys.D9) return ((char)('0' + (k - Keys.D0))).ToString();
            if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return "NumPad" + (k - Keys.NumPad0);
            if (k >= Keys.A && k <= Keys.Z) return k.ToString();
            switch (k)
            {
                case Keys.OemMinus: return "OemMinus";
                case Keys.Oemplus: return "Oemplus";
                case Keys.OemOpenBrackets: return "OemOpenBrackets";
                case Keys.OemCloseBrackets: return "OemCloseBrackets";
                case Keys.OemPipe: return "OemPipe";
                case Keys.OemSemicolon: return "OemSemicolon";
                case Keys.OemQuotes: return "OemQuotes";
                case Keys.Oemcomma: return "Oemcomma";
                case Keys.OemPeriod: return "OemPeriod";
                case Keys.OemQuestion: return "OemQuestion";
                case Keys.Oemtilde: return "Oemtilde";
                default: return k.ToString();
            }
        }

        private void SetCombo(string s)
        {
            _combo = s;
            Invalidate();
            if (ComboChanged != null) ComboChanged(this, EventArgs.Empty);
        }
    }

    internal class SelectPopup : Form
    {
        private readonly Select _owner;
        private int _hot = -1;
        private const int PAD = 6;
        private const int ROW = 30;

        public SelectPopup(Select owner)
        {
            _owner = owner;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Pal2.Input;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            KeyPreview = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath p = Gfx.Round(r, 10))
            {
                using (SolidBrush b = new SolidBrush(Pal2.Card)) g.FillPath(b, p);
                using (Pen pen = new Pen(Pal2.InputBorder)) g.DrawPath(pen, p);
            }
            for (int i = 0; i < _owner.Items.Count; i++)
            {
                Rectangle row = new Rectangle(PAD, PAD + i * ROW, Width - PAD * 2 - 1, ROW);
                bool sel = i == _owner.SelectedIndex;
                if (i == _hot || sel)
                {
                    Color c = Pal2.Accent;
                    using (GraphicsPath p = Gfx.Round(row, 7))
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(i == _hot ? 40 : 24, c.R, c.G, c.B)))
                        g.FillPath(b, p);
                }
                TextRenderer.DrawText(g, _owner.Items[i], _owner.Font,
                    new Rectangle(row.X + 12, row.Y, row.Width - 16, row.Height), Pal2.Ink,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
        }

        public void Open()
        {
            int w = _owner.Width;
            int h = PAD * 2 + _owner.Items.Count * ROW + 2;
            Point p = _owner.PointToScreen(new Point(0, _owner.Height + 5));
            Rectangle work = Screen.FromPoint(p).WorkingArea;
            if (p.Y + h > work.Bottom) p = _owner.PointToScreen(new Point(0, -h - 5));
            if (p.X + w > work.Right) p.X = work.Right - w;
            Bounds = new Rectangle(p.X, p.Y, w, h);
            // 以设置窗口为 owner：只在设置窗口之上，不跟着设置窗口一起“全程置顶”
            Form f = _owner.FindForm();
            if (f != null) Owner = f;
            Show();
            Activate();
            Invalidate();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Close();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = IndexAt(e.Location);
            if (idx != _hot) { _hot = idx; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hot = -1;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int idx = IndexAt(e.Location);
            if (idx >= 0) _owner.SelectedIndex = idx;
            Close();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Close();
        }

        private int IndexAt(Point p)
        {
            int i = (p.Y - PAD) / ROW;
            if (i < 0 || i >= _owner.Items.Count) return -1;
            if (p.X < PAD || p.X > Width - PAD) return -1;
            return i;
        }
    }

    // 图标清单：磁贴平铺（一行 6 个，自动换行，超过三行用滚轮翻行）
    // 双击磁贴 = 从快捷栏移除；双击空白 = 打开桌面图标文件夹
    internal class IconGrid : Control
    {
        private const int CellH = 34;     // 一格高（图标 22 + 上下呼吸）
        private const int Pad = 6;        // 四周留白
        private const int Cols = 6;       // 一行几个
        private const int IconPx = 22;    // 图标边长

        private readonly List<string> _paths = new List<string>();
        private readonly List<string> _names = new List<string>();
        private readonly List<Image> _imgs = new List<Image>();
        private readonly List<int> _sel = new List<int>();
        private int _anchor = -1;         // Shift 连选起点
        private int _top;                 // 顶部可见行
        private int _hot = -1;            // 鼠标悬停格
        private bool _plusHot;            // 空状态时鼠标停在大加号上
        private readonly Font _fntSmall;
        private Rectangle _plus = Rectangle.Empty;   // 空状态那个大加号的位置

        public delegate void GridIndexHandler(object sender, int index);

        public event EventHandler SelectionChanged;
        public event GridIndexHandler ItemActivated;   // 双击到某个磁贴
        public event EventHandler BlankActivated;      // 双击空白
        public event EventHandler EmptyClicked;        // 空状态点了加号

        public IconGrid()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.Selectable, true);
            DoubleBuffered = true;
            Font = new Font("Microsoft YaHei UI", 9f);
            _fntSmall = new Font("Microsoft YaHei UI", 9f);
            TabStop = true;
            AllowDrop = true;
        }

        public int Count { get { return _paths.Count; } }
        public List<int> SelectedIndices { get { return _sel; } }
        public int SelectedIndex { get { return _sel.Count == 0 ? -1 : _sel[_sel.Count - 1]; } }

        private int ColW { get { int w = (Width - Pad * 2) / Cols; return w < 60 ? 60 : w; } }
        private int RowsAll { get { return (_paths.Count + Cols - 1) / Cols; } }
        private int RowsVis { get { int n = (Height - Pad * 2) / CellH; return n < 1 ? 1 : n; } }

        // 换数据源：名字 + 图标一起重取，选择与滚动复位
        public void SetItems(List<string> paths)
        {
            for (int i = 0; i < _imgs.Count; i++)
                if (_imgs[i] != null) _imgs[i].Dispose();
            _imgs.Clear();
            _names.Clear();
            _paths.Clear();
            _sel.Clear();
            _anchor = -1;
            _top = 0;
            _hot = -1;
            foreach (string p in paths)
            {
                _paths.Add(p);
                string n = "";
                try { n = Path.GetFileNameWithoutExtension(p); } catch { }
                if (n == null || n.Length == 0)
                {
                    try { n = Path.GetFileName(p); } catch { }
                }
                if (n == null || n.Length == 0) n = p;
                _names.Add(n);
                _imgs.Add(LoadIcon(p));
            }
            Invalidate();
        }

        public void SelectOnly(int i)
        {
            _sel.Clear();
            if (i >= 0 && i < _paths.Count) { _sel.Add(i); _anchor = i; EnsureVisible(i); }
            Invalidate();
            OnSelChanged();
        }

        public void SelectAll()
        {
            _sel.Clear();
            for (int i = 0; i < _paths.Count; i++) _sel.Add(i);
            Invalidate();
            OnSelChanged();
        }

        public void ClearSelection()
        {
            if (_sel.Count == 0) return;
            _sel.Clear();
            Invalidate();
            OnSelChanged();
        }

        private void OnSelChanged()
        {
            if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
        }

        private void EnsureVisible(int i)
        {
            int row = i / Cols;
            if (row < _top) _top = row;
            else if (row >= _top + RowsVis) _top = row - RowsVis + 1;
            int max = RowsAll - RowsVis;
            if (max < 0) max = 0;
            if (_top > max) _top = max;
            if (_top < 0) _top = 0;
        }

        private static Image LoadIcon(string path)
        {
            try
            {
                using (Icon ico = Icon.ExtractAssociatedIcon(path))
                {
                    if (ico == null) return null;
                    using (Icon big = new Icon(ico, new Size(32, 32))) return big.ToBitmap();
                }
            }
            catch { return null; }
        }

        private static Rectangle Fit(Size s, Rectangle box)
        {
            if (s.Width <= 0 || s.Height <= 0) return box;
            float k = (float)box.Width / s.Width;
            float ky = (float)box.Height / s.Height;
            if (ky < k) k = ky;
            int w = (int)Math.Round(s.Width * k);
            int h = (int)Math.Round(s.Height * k);
            if (w < 1) w = 1;
            if (h < 1) h = 1;
            return new Rectangle(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h);
        }

        private int IndexAt(Point p)
        {
            if (_paths.Count == 0) return -1;
            int cw = ColW;
            if (p.X < Pad || p.X >= Pad + cw * Cols) return -1;
            int row = (p.Y - Pad) / CellH;
            if (row < 0 || row >= RowsVis) return -1;
            int i = (_top + row) * Cols + (p.X - Pad) / cw;
            if (i < 0 || i >= _paths.Count) return -1;
            return i;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Rectangle bg = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath sp = Gfx.Round(bg, 8))
            {
                using (SolidBrush b = new SolidBrush(Pal2.Input)) g.FillPath(b, sp);
                using (Pen pen = new Pen(Pal2.InputBorder)) g.DrawPath(pen, sp);
            }

            if (_paths.Count == 0)
            {
                // 空状态：像网页上传框，中间一个大加号 + 两行小字提示
                int cx = Width / 2;
                int cy = 42;
                _plus = new Rectangle(cx - 22, cy - 22, 44, 44);
                Color acc = Pal2.Accent;
                using (GraphicsPath p = Gfx.Round(_plus, 21))
                {
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(_plusHot ? 48 : 24, acc.R, acc.G, acc.B)))
                        g.FillPath(b, p);
                    using (Pen pen = new Pen(acc, 1.6f)) g.DrawPath(pen, p);
                }
                using (Pen pen = new Pen(acc, 2.2f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawLine(pen, cx - 9, cy, cx + 9, cy);
                    g.DrawLine(pen, cx, cy - 9, cx, cy + 9);
                }
                TextRenderer.DrawText(g, "点加号添加图标，或把文件、快捷方式直接拖进来", _fntSmall,
                    new Rectangle(0, cy + 26, Width, 18), Pal2.Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, "双击空白处 = 打开桌面图标文件夹", _fntSmall,
                    new Rectangle(0, cy + 44, Width, 18), Pal2.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPrefix);
                return;
            }
            _plus = Rectangle.Empty;
            if (_plusHot) { _plusHot = false; Cursor = Cursors.Default; }

            int cw = ColW;
            int bottom = Height - Pad + 2;
            for (int i = _top * Cols; i < _paths.Count; i++)
            {
                int row = i / Cols - _top;
                int y = Pad + row * CellH;
                if (y + CellH > bottom) break;
                Rectangle cell = new Rectangle(Pad + (i % Cols) * cw, y, cw - 4, CellH - 2);
                bool sel = _sel.Contains(i);
                if (sel || i == _hot)
                {
                    using (GraphicsPath p = Gfx.Round(cell, 7))
                    {
                        if (sel)
                        {
                            using (SolidBrush b = new SolidBrush(Color.FromArgb(38, Pal2.Accent.R, Pal2.Accent.G, Pal2.Accent.B)))
                                g.FillPath(b, p);
                            using (Pen pen = new Pen(Pal2.Accent)) g.DrawPath(pen, p);
                        }
                        else
                        {
                            using (SolidBrush b = new SolidBrush(Pal2.Track)) g.FillPath(b, p);
                        }
                    }
                }

                Rectangle ib = new Rectangle(cell.X + 6, cell.Y + (cell.Height - IconPx) / 2, IconPx, IconPx);
                Image img = i < _imgs.Count ? _imgs[i] : null;
                if (img != null)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(img, Fit(img.Size, ib));
                    g.InterpolationMode = InterpolationMode.Default;
                }
                else
                {
                    using (GraphicsPath p = Gfx.Round(ib, 5))
                    using (SolidBrush b = new SolidBrush(Pal2.Track)) g.FillPath(b, p);
                }

                int tx = ib.Right + 6;
                int tw = cell.Right - tx - 4;
                if (tw > 4)
                {
                    TextRenderer.DrawText(g, _names[i], Font,
                        new Rectangle(tx, cell.Y, tw, cell.Height), Pal2.Ink,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                }
            }

            // 超过三行时右边给一条细滚动提示
            if (RowsAll > RowsVis)
            {
                int h = Height - Pad * 2;
                int barH = h * RowsVis / RowsAll;
                if (barH < 18) barH = 18;
                int barY = Pad + (h - barH) * _top / Math.Max(1, RowsAll - RowsVis);
                Rectangle br = new Rectangle(Width - 5, barY, 3, barH);
                using (GraphicsPath p = Gfx.Round(br, 2))
                using (SolidBrush b = new SolidBrush(Pal2.Muted)) g.FillPath(b, p);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!Focused) Focus();
            // 空状态：点大加号 = 弹「添加桌面图标」
            if (_paths.Count == 0)
            {
                if (_plus.Contains(e.Location) && EmptyClicked != null) EmptyClicked(this, EventArgs.Empty);
                return;
            }
            int i = IndexAt(e.Location);
            bool ctrl = (ModifierKeys & Keys.Control) == Keys.Control;
            bool shift = (ModifierKeys & Keys.Shift) == Keys.Shift;
            if (i < 0)
            {
                if (!ctrl) ClearSelection();
                return;
            }
            if (ctrl)
            {
                if (_sel.Contains(i)) _sel.Remove(i);
                else { _sel.Add(i); _sel.Sort(); }
                _anchor = i;
            }
            else if (shift && _anchor >= 0)
            {
                _sel.Clear();
                int a = Math.Min(_anchor, i);
                int b = Math.Max(_anchor, i);
                for (int k = a; k <= b; k++) _sel.Add(k);
            }
            else
            {
                _sel.Clear();
                _sel.Add(i);
                _anchor = i;
            }
            Invalidate();
            OnSelChanged();
        }

        protected override void OnDoubleClick(EventArgs e)
        {
            base.OnDoubleClick(e);
            int i = IndexAt(PointToClient(Cursor.Position));
            if (i >= 0)
            {
                if (ItemActivated != null) ItemActivated(this, i);
            }
            else if (BlankActivated != null) BlankActivated(this, EventArgs.Empty);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool ph = _paths.Count == 0 && _plus.Contains(e.Location);
            if (ph != _plusHot)
            {
                _plusHot = ph;
                Cursor = ph ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
            if (_paths.Count == 0) return;
            int i = IndexAt(e.Location);
            if (i != _hot) { _hot = i; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_plusHot) { _plusHot = false; Cursor = Cursors.Default; Invalidate(); }
            if (_hot != -1) { _hot = -1; Invalidate(); }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int max = RowsAll - RowsVis;
            if (max <= 0) { base.OnMouseWheel(e); return; }
            int t = _top + (e.Delta > 0 ? -1 : 1);
            if (t < 0) t = 0;
            if (t > max) t = max;
            if (t != _top) { _top = t; Invalidate(); }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            int n = _paths.Count;
            if (n == 0) return;
            if (e.Control && e.KeyCode == Keys.A) { SelectAll(); e.Handled = true; return; }
            int cur = SelectedIndex;
            if (cur < 0) cur = 0;
            int nx = cur;
            if (e.KeyCode == Keys.Left) nx = cur - 1;
            else if (e.KeyCode == Keys.Right) nx = cur + 1;
            else if (e.KeyCode == Keys.Up) nx = cur - Cols;
            else if (e.KeyCode == Keys.Down) nx = cur + Cols;
            else if (e.KeyCode == Keys.Home) nx = 0;
            else if (e.KeyCode == Keys.End) nx = n - 1;
            else return;
            if (nx < 0) nx = 0;
            if (nx >= n) nx = n - 1;
            SelectOnly(nx);
            e.Handled = true;
        }
    }

    // ---------------------------------------------------------------- 设置窗口
    // 只列出“已经在快捷栏里”的图标；增删/改外观都会实时预览到快捷栏，
    // 点“确定”才落盘，点“取消”由 DockForm 还原成打开前的状态。
    internal class SettingsForm : Form
    {
        private readonly string _items;
        private readonly Slider _slSize;
        private readonly Select _cbBg;
        private readonly Slider _slBar;
        private readonly Slider _slGap;
        private readonly Func<int, int, int, int> _maxBar;   // (数量, 图标尺寸, 间距) -> 白条长度上限%
        private readonly Label _lblSizeVal;
        private readonly Label _lblBarVal;
        private readonly Label _lblGapVal;
        private readonly Slider _slAlpha;
        private readonly Label _lblAlphaVal;
        private readonly Slider _slHover;      // 悬停多久才呼出
        private readonly Label _lblHoverVal;
        private readonly Select _cbZ;          // 窗口层级
        private readonly HotkeyBox _hk;        // 全局快捷键
        private readonly Card _cardLook;
        private readonly Card _cardItems;
        private readonly Select _cbMon;
        private readonly List<string> _monKeys = new List<string>();
        private readonly Card _cardUpd;
        private readonly FlatBtn _btnCheck;
        private readonly FlatBtn _btnApply;
        private readonly Label _lblVer;
        private readonly Label _lblUpd;
        private readonly FlatCheck _ckUpd;
        private bool _busy;
        private RelInfo _rel;          // 最近一次检查到的版本
        public bool UpdatePending;     // 已下载并交给替换脚本，外层据此退出进程
        private readonly FlatCheck _ckAuto;
        private readonly FlatCheck _ckHide;      // 隐藏系统任务栏
        private readonly FlatCheck _ckNoHide;    // 取消自动隐藏（常驻显示）
        private readonly FlatCheck _ckMaxHk;     // 有窗口最大化/全屏时，只认热键
        private readonly Panel _pathBox;
        private readonly TextBox _tbDesktop;
        private readonly IconGrid _listItems;
        private readonly Label _lblListTip;   // 磁贴上方的说明，空状态时隐藏
        private bool _ready;      // 控件全部建好之后才允许重算白条上限
        private int _bgMode = 1;  // 跟随快捷栏的背景选择（黑/白/跟随系统），与透明度无关
        private System.Windows.Forms.Timer _dlgTimer;   // 系统对话框弹出期间，帮它把标题栏刷成跟随系统主题
        private readonly List<string> _paths = new List<string>();
        private string _desktop;
        private bool _init;
        private bool _hotPath;

        private static readonly int[] Sizes = new int[] { 32, 40, 48, 64 };
        private static readonly string[] SizeNames = new string[] { "小", "中", "大", "超大" };
        private static readonly string[] BgNames = new string[] { "黑色", "白色", "跟随系统" };

        public event EventHandler Changed;
        public event EventHandler ApplyNow;   // 点了「应用」：立刻保存生效，但不关窗

        public bool AutoStart { get { return _ckAuto != null && _ckAuto.Checked; } }
        public bool HideTaskbar { get { return _ckHide != null && _ckHide.Checked; } }
        public bool NoHide { get { return _ckNoHide != null && _ckNoHide.Checked; } }
        public bool MaxHotkey { get { return _ckMaxHk != null && _ckMaxHk.Checked; } }
        public bool AutoUpdate { get { return _ckUpd != null && _ckUpd.Checked; } }
        public int Gap { get { return _slGap == null ? 6 : _slGap.Value; } }
        public int BarPct { get { return _slBar == null ? 50 : _slBar.Value; } }
        public int AlphaPct { get { return _slAlpha == null ? 0 : _slAlpha.Value; } }

        // 悬停呼出延迟（毫秒）：停到白条上满这么久才展开图标排
        public int HoverMs { get { return _slHover == null ? 600 : _slHover.Value; } }

        // 窗口层级：auto / top / bottom
        public string ZMode
        {
            get
            {
                if (_cbZ == null) return "auto";
                int i = _cbZ.SelectedIndex;
                if (i == 1) return "top";
                if (i == 2) return "bottom";
                return "auto";
            }
        }

        // 全局快捷键：空字符串 = 不启用
        public string Hotkey { get { return _hk == null ? "" : _hk.Combo; } }

        public int IconSize
        {
            get
            {
                int v = _slSize == null ? 48 : _slSize.Value;
                if (v < 32) v = 32;
                if (v > 100) v = 100;
                return v;
            }
        }

        public int BgStyle
        {
            get
            {
                int i = _cbBg == null ? 0 : _cbBg.SelectedIndex;
                if (i < 0 || i > 3) i = 1;
                return i;
            }
        }

        public string DesktopDir { get { return _desktop; } }
        public List<string> ItemPaths { get { return _paths; } }

        // 显示器选择：auto / all / 具体的设备名
        public string Monitor
        {
            get
            {
                if (_cbMon == null) return "auto";
                int i = _cbMon.SelectedIndex;
                if (i <= 0) return "auto";
                if (i >= _monKeys.Count + 1) return "all";
                return _monKeys[i - 1];
            }
        }

        public SettingsForm(string desktopDir, string itemsDir, int iconSize, int bgMode, int barPct, int gap, List<string> itemPaths, bool autoStart, Func<int, int, int, int> maxBarPct, int alphaPct, bool hideTaskbar, bool noHide, string monitor, bool autoUpdate, RelInfo known, int hoverMs, string zMode, string hotkey, bool maxHotkey)
        {
            _desktop = desktopDir;
            _items = itemsDir;
            _maxBar = maxBarPct;
            _bgMode = (bgMode < 0 || bgMode > 2) ? 1 : bgMode;
            SysDark.Enable();

            Text = "快捷栏设置";
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(760, 1010);
            Font = new Font("Microsoft YaHei UI", 9f);
            // 不全程置顶：只在弹出时激活到最前，点到别的窗口就正常让位
            TopMost = false;
            DoubleBuffered = true;
            BackColor = Pal2.Bg;
            KeyPreview = true;
            Paint += PaintFrame;

            // 无边框窗口：标题栏区域可拖动，右上角自绘关闭键
            MouseDown += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left && e.Y < 62) DragWindow();
            };
            KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            };

            FlatBtn shut = new FlatBtn();
            shut.Text = "×";
            shut.Font = new Font("Microsoft YaHei UI", 12f);
            shut.Bounds = new Rectangle(716, 16, 30, 30);
            shut.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(shut);

            Label title = new Label();
            title.AutoSize = false;
            title.Bounds = new Rectangle(26, 16, 620, 26);
            title.Text = "快捷栏设置";
            title.Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
            title.Tag = "title";
            Controls.Add(title);

            Label sub = new Label();
            sub.AutoSize = false;
            sub.Bounds = new Rectangle(28, 44, 700, 20);
            sub.Text = "改动会实时预览到快捷栏；应用 = 先存下不关窗，确定 = 保存并关闭，取消 = 还原成打开时（或上次应用）的样子";
            sub.Tag = "muted";
            Controls.Add(sub);

            // ---------------------------------------------------------- 卡片一：外观
            // 两列固定网格：标签列 24~84，控件列 92 起；第二列 372 / 444。
            // 上下两行的标签、控件左边缘、控件宽度完全对齐。
            _cardLook = new Card();
            _cardLook.Bounds = new Rectangle(20, 72, 720, 202);
            Controls.Add(_cardLook);

            Label sizeLabel = MakeLabel("图标大小", 24, 17, 64);
            _cardLook.Controls.Add(sizeLabel);

            _slSize = new Slider();
            _slSize.Minimum = 32;      // 下限还是原来的「小」
            _slSize.Maximum = 100;
            _slSize.Step = 4;
            _slSize.Bounds = new Rectangle(92, 18, 196, 24);
            _slSize.Value = iconSize < 32 ? 32 : (iconSize > 100 ? 100 : iconSize);

            _lblSizeVal = new Label();
            _lblSizeVal.AutoSize = false;
            _lblSizeVal.Bounds = new Rectangle(296, 18, 56, 24);
            _lblSizeVal.Text = _slSize.Value + " px";
            _lblSizeVal.Tag = "muted";

            _slSize.ValueChanged += delegate
            {
                _lblSizeVal.Text = _slSize.Value + " px";
                RefreshBarLimit();
                RaiseChanged();
            };
            _cardLook.Controls.Add(_slSize);
            _cardLook.Controls.Add(_lblSizeVal);

            Label bgLabel = MakeLabel("背景", 372, 17, 64);
            _cardLook.Controls.Add(bgLabel);

            _cbBg = new Select();
            _cbBg.Bounds = new Rectangle(444, 12, 196, 32);
            foreach (string s in BgNames) _cbBg.Items.Add(s);
            _cbBg.SelectedIndex = (bgMode < 0 || bgMode > 2) ? 1 : bgMode;
            _cbBg.SelectedIndexChanged += delegate
            {
                _bgMode = BgStyle;
                ApplyTheme();          // 设置界面配色跟着快捷栏背景走
                RaiseChanged();
            };
            _cardLook.Controls.Add(_cbBg);

            Label barLabel = MakeLabel("白条长度", 24, 63, 64);
            _cardLook.Controls.Add(barLabel);

            _slBar = new Slider();
            _slBar.Minimum = 5;
            _slBar.Maximum = 100;
            _slBar.Bounds = new Rectangle(92, 64, 196, 24);
            _slBar.Value = Math.Max(5, Math.Min(100, barPct));
            _slBar.ValueChanged += delegate
            {
                _lblBarVal.Text = BarText() + "%";
                RaiseChanged();
            };
            _cardLook.Controls.Add(_slBar);

            _lblBarVal = new Label();
            _lblBarVal.AutoSize = false;
            _lblBarVal.Bounds = new Rectangle(296, 64, 56, 24);
            _lblBarVal.Text = BarText() + "%";
            _lblBarVal.Tag = "muted";
            _cardLook.Controls.Add(_lblBarVal);

            // 第三行（左侧）：图标间距
            Label gapLabel = MakeLabel("图标间距", 24, 109, 64);
            _cardLook.Controls.Add(gapLabel);

            _slGap = new Slider();
            _slGap.Minimum = 0;
            _slGap.Maximum = 24;
            _slGap.Bounds = new Rectangle(92, 110, 196, 24);
            _slGap.Value = Math.Max(0, Math.Min(24, gap));
            _slGap.ValueChanged += delegate
            {
                _lblGapVal.Text = _slGap.Value + " px";
                RefreshBarLimit();
                RaiseChanged();
            };
            _cardLook.Controls.Add(_slGap);

            _lblGapVal = new Label();
            _lblGapVal.AutoSize = false;
            _lblGapVal.Bounds = new Rectangle(296, 110, 60, 24);
            _lblGapVal.Text = _slGap.Value + " px";
            _lblGapVal.Tag = "muted";
            _cardLook.Controls.Add(_lblGapVal);

            // 第四行（左侧）：透明度。0 = 纯色实心，100 = 背景完全透明，一根滑条说清，不再另配勾选
            Label alphaLabel = MakeLabel("透明度", 24, 155, 64);
            _cardLook.Controls.Add(alphaLabel);

            _slAlpha = new Slider();
            _slAlpha.Minimum = 0;
            _slAlpha.Maximum = 100;
            _slAlpha.Step = 1;   // 透明度 1% 一档，拖起来更细腻
            _slAlpha.Bounds = new Rectangle(92, 156, 196, 24);
            _slAlpha.Value = alphaPct < 0 ? 0 : (alphaPct > 100 ? 100 : alphaPct);
            _slAlpha.ValueChanged += delegate
            {
                SyncAlphaUi();
                RaiseChanged();
            };
            _cardLook.Controls.Add(_slAlpha);

            _lblAlphaVal = new Label();
            _lblAlphaVal.AutoSize = false;
            _lblAlphaVal.Bounds = new Rectangle(296, 156, 56, 24);
            _lblAlphaVal.Tag = "muted";
            _cardLook.Controls.Add(_lblAlphaVal);
            SyncAlphaUi();
            Log.Write("settings open alpha=" + alphaPct + " slider=" + _slAlpha.Value + " bg=" + bgMode);

            // ---------------------------------------------------------- 卡片二：呼出与窗口
            Card cardPop = new Card();
            cardPop.Bounds = new Rectangle(20, 288, 720, 258);
            Controls.Add(cardPop);

            cardPop.Controls.Add(MakeLabel("悬停呼出", 24, 17, 64));

            _slHover = new Slider();
            _slHover.Minimum = 0;
            _slHover.Maximum = 2000;
            _slHover.Step = 100;
            _slHover.Bounds = new Rectangle(92, 18, 196, 24);
            _slHover.Value = Math.Max(0, Math.Min(2000, hoverMs));
            _lblHoverVal = new Label();
            _lblHoverVal.AutoSize = false;
            _lblHoverVal.Bounds = new Rectangle(296, 18, 76, 24);
            _lblHoverVal.Tag = "muted";
            _lblHoverVal.Text = HoverText();
            _slHover.ValueChanged += delegate
            {
                _lblHoverVal.Text = HoverText();
                RaiseChanged();
            };
            cardPop.Controls.Add(_slHover);
            cardPop.Controls.Add(_lblHoverVal);

            cardPop.Controls.Add(MakeLabel("窗口层级", 372, 17, 64));

            _cbZ = new Select();
            _cbZ.Bounds = new Rectangle(444, 12, 196, 32);
            _cbZ.Items.Add("活动置顶");
            _cbZ.Items.Add("始终置顶");
            _cbZ.Items.Add("置底（不挡窗口）");
            int zi = 0;
            if (string.Equals(zMode, "top", StringComparison.OrdinalIgnoreCase)) zi = 1;
            else if (string.Equals(zMode, "bottom", StringComparison.OrdinalIgnoreCase)) zi = 2;
            _cbZ.SelectedIndex = zi;
            _cbZ.SelectedIndexChanged += delegate { RaiseChanged(); };
            cardPop.Controls.Add(_cbZ);

            Label popHint = MakeLabel("活动置顶 = 呼出时浮到最前、收起后归到壁纸层；置底 = 任何窗口都在它前面", 92, 56, 600);
            popHint.Tag = "muted";
            cardPop.Controls.Add(popHint);

            // 全局快捷键：全屏 / 置底时鼠标贴边叫不出来，用热键直接把图标排拉出来
            cardPop.Controls.Add(MakeLabel("全局热键", 24, 158, 64));

            _hk = new HotkeyBox();
            _hk.Bounds = new Rectangle(92, 154, 196, 30);
            _hk.Combo = hotkey;
            _hk.ComboChanged += delegate { RaiseChanged(); };
            cardPop.Controls.Add(_hk);

            Label hkHint = MakeLabel("点击后按下组合键修改，Del 键 = 不启用", 300, 158, 380);
            hkHint.Tag = "muted";
            cardPop.Controls.Add(hkHint);

            Label hkHint2 = MakeLabel("全屏游戏或窗口挡住时，按一下就能把快捷栏直接叫到最前面", 92, 190, 600);
            hkHint2.Tag = "muted";
            cardPop.Controls.Add(hkHint2);

            // 严格模式：前台有任何最大化 / 全屏 / 全屏窗口化（无边框铺满）的窗口时，
            // 鼠标贴边连白条都不出，只能按热键——彻底告别“点窗口边缘把栏叫出来”
            _ckMaxHk = new FlatCheck();
            _ckMaxHk.Text = "窗口最大化 / 全屏时只用热键呼出（贴边不自动弹出）";
            _ckMaxHk.Bounds = new Rectangle(92, 216, 600, 28);
            _ckMaxHk.Checked = maxHotkey;
            _ckMaxHk.CheckedChanged += delegate { RaiseChanged(); };
            cardPop.Controls.Add(_ckMaxHk);

            // ---------------------------------------------------------- 显示器（并进同卡片）
            cardPop.Controls.Add(MakeLabel("显示器", 24, 92, 64));

            _cbMon = new Select();
            _cbMon.Bounds = new Rectangle(92, 88, 306, 32);

            // 编号规则和 DockApp.ScreenList() 保持一致：1 号是主显示器，其余按从左到右排
            Screen prim = Screen.PrimaryScreen;
            List<Screen> list = new List<Screen>();
            if (prim != null) list.Add(prim);
            List<Screen> rest = new List<Screen>();
            foreach (Screen s in Screen.AllScreens)
                if (prim == null || s.DeviceName != prim.DeviceName) rest.Add(s);
            rest.Sort(delegate(Screen a, Screen b)
            {
                if (a.Bounds.Left != b.Bounds.Left) return a.Bounds.Left - b.Bounds.Left;
                return a.Bounds.Top - b.Bounds.Top;
            });
            list.AddRange(rest);

            _cbMon.Items.Add("自动（跟随快捷栏所在屏）");
            int selIdx = 0;
            for (int i = 0; i < list.Count; i++)
            {
                Screen s = list[i];
                bool p = prim != null && s.DeviceName == prim.DeviceName;
                _monKeys.Add(s.DeviceName);
                _cbMon.Items.Add((i + 1) + " · " + (p ? "主显示器" : "扩展") + " · " + s.Bounds.Width + "×" + s.Bounds.Height);
                if (monitor != null && string.Equals(monitor, s.DeviceName, StringComparison.OrdinalIgnoreCase)) selIdx = i + 1;
            }
            _cbMon.Items.Add("全部显示器（整体居中）");
            if (monitor != null && string.Equals(monitor, "all", StringComparison.OrdinalIgnoreCase)) selIdx = list.Count + 1;
            _cbMon.SelectedIndex = selIdx < _cbMon.Items.Count ? selIdx : 0;
            _cbMon.SelectedIndexChanged += delegate { RaiseChanged(); };
            cardPop.Controls.Add(_cbMon);

            Label monHint = MakeLabel("选中某块屏 = 在该屏居中；「全部」= 多屏拼成一整块后整体居中", 92, 126, 600);
            monHint.Tag = "muted";
            cardPop.Controls.Add(monHint);

            // ---------------------------------------------------------- 卡片四：图标清单
            _cardItems = new Card();
            _cardItems.Bounds = new Rectangle(20, 560, 720, 266);
            Controls.Add(_cardItems);

            Label pathLabel = MakeLabel("桌面目录", 20, 22, 64);
            _cardItems.Controls.Add(pathLabel);

            _pathBox = new Panel();
            _pathBox.Bounds = new Rectangle(92, 17, 420, 32);
            _pathBox.Paint += PaintPathBox;
            _pathBox.MouseEnter += delegate { _hotPath = true; _pathBox.Invalidate(); };
            _pathBox.MouseLeave += delegate { _hotPath = false; _pathBox.Invalidate(); };
            _cardItems.Controls.Add(_pathBox);

            _tbDesktop = new TextBox();
            _tbDesktop.BorderStyle = BorderStyle.None;
            _tbDesktop.Bounds = new Rectangle(11, 8, 398, 18);
            _tbDesktop.Text = _desktop;
            _tbDesktop.Leave += delegate { ApplyDesktopText(); };
            _pathBox.Controls.Add(_tbDesktop);

            FlatBtn browse = new FlatBtn();
            browse.Text = "选择文件夹";
            browse.Bounds = new Rectangle(520, 17, 96, 32);
            browse.Click += delegate
            {
                using (FolderBrowserDialog d = new FolderBrowserDialog())
                {
                    d.Description = "选择桌面图标所在的文件夹";
                    string cur = _tbDesktop.Text.Trim();
                    d.SelectedPath = Directory.Exists(cur) ? cur : _desktop;
                    StartDialogTheme();
            DialogResult dr;
            try { dr = d.ShowDialog(this); }
            finally { StopDialogTheme(); }
            if (dr == DialogResult.OK)
                    {
                        _tbDesktop.Text = d.SelectedPath;
                        ApplyDesktopText();
                    }
                }
            };
            _cardItems.Controls.Add(browse);

            // 加图标只留一个入口：空状态的大加号 / 直接往磁贴区拖文件（不再单独放「添加桌面图标」按钮）
            // 有图标时显示在磁贴上方；空的时候收起来，让空状态的大加号自己说话
            _lblListTip = MakeLabel("快捷栏里的图标（双击图标 = 从快捷栏移除；双击空白 = 打开桌面图标文件夹；也可以把文件拖进来）", 20, 60, 690);
            _cardItems.Controls.Add(_lblListTip);

            // 平铺磁贴：一行 6 个、最多三行一口气看全，超出的用滚轮翻行
            _listItems = new IconGrid();
            _listItems.Bounds = new Rectangle(18, 86, 684, 124);
            _listItems.ItemActivated += delegate(object s, int idx)
            {
                _listItems.SelectOnly(idx);
                RemoveSelected();
            };
            // 双击空白 = 打开桌面图标文件夹（沿用文件夹的习惯）
            _listItems.BlankActivated += delegate { OpenDesktopFolder(); };
            _listItems.EmptyClicked += delegate { AddDesktopIcons(); };
            _listItems.KeyDown += delegate(object s, KeyEventArgs e2)
            {
                if (e2.KeyCode == Keys.Delete) { RemoveSelected(); e2.Handled = true; }
            };
            _listItems.DragEnter += delegate(object s, DragEventArgs e2)
            {
                if (e2.Data != null && e2.Data.GetDataPresent(DataFormats.FileDrop)) e2.Effect = DragDropEffects.Copy;
            };
            _listItems.DragDrop += delegate(object s, DragEventArgs e2)
            {
                if (e2.Data == null || !e2.Data.GetDataPresent(DataFormats.FileDrop)) return;
                string[] fs = (string[])e2.Data.GetData(DataFormats.FileDrop);
                if (fs != null) AddPaths(fs);
            };
            _cardItems.Controls.Add(_listItems);

            _listItems.MouseEnter += delegate { if (!_tbDesktop.Focused && !_listItems.Focused) _listItems.Focus(); };


            FlatBtn all = new FlatBtn();
            all.Text = "全选";
            all.Bounds = new Rectangle(18, 222, 88, 32);
            all.Click += delegate { SelectAll(); };
            _cardItems.Controls.Add(all);

            FlatBtn remove = new FlatBtn();
            remove.Text = "删除";
            remove.Bounds = new Rectangle(114, 222, 88, 32);
            remove.Click += delegate { RemoveSelected(); };
            _cardItems.Controls.Add(remove);

            FlatBtn up = new FlatBtn();
            up.Text = "上移";
            up.Bounds = new Rectangle(210, 222, 76, 32);
            up.Click += delegate { MoveSelected(-1); };
            _cardItems.Controls.Add(up);

            FlatBtn down = new FlatBtn();
            down.Text = "下移";
            down.Bounds = new Rectangle(294, 222, 76, 32);
            down.Click += delegate { MoveSelected(1); };
            _cardItems.Controls.Add(down);

            // ---------------------------------------------------------- 卡片四：版本与更新
            _cardUpd = new Card();
            _cardUpd.Bounds = new Rectangle(20, 840, 720, 104);
            Controls.Add(_cardUpd);

            _cardUpd.Controls.Add(MakeLabel("当前版本", 24, 16, 64));

            _lblVer = new Label();
            _lblVer.AutoSize = false;
            _lblVer.Bounds = new Rectangle(92, 16, 104, 22);
            _lblVer.TextAlign = ContentAlignment.MiddleLeft;
            _lblVer.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            _lblVer.Text = "v" + Upd.Ver;
            _cardUpd.Controls.Add(_lblVer);

            _lblUpd = new Label();
            _lblUpd.AutoSize = false;
            _lblUpd.Bounds = new Rectangle(206, 16, 372, 22);
            _lblUpd.TextAlign = ContentAlignment.MiddleLeft;
            _lblUpd.Text = "尚未检查更新（来源 GitHub Releases）";
            _lblUpd.Tag = "muted";
            _cardUpd.Controls.Add(_lblUpd);

            _btnCheck = new FlatBtn();
            _btnCheck.Text = "检查更新";
            _btnCheck.Bounds = new Rectangle(596, 12, 100, 32);
            _btnCheck.Click += delegate { BeginCheck(); };
            _cardUpd.Controls.Add(_btnCheck);

            _ckUpd = new FlatCheck();
            _ckUpd.Text = "启动时自动检查更新（只提示，不自动下载）";
            _ckUpd.Bounds = new Rectangle(24, 56, 380, 26);
            _ckUpd.Checked = autoUpdate;
            _cardUpd.Controls.Add(_ckUpd);

            _btnApply = new FlatBtn();
            _btnApply.Text = "立即更新";
            _btnApply.Accent = true;
            _btnApply.Bounds = new Rectangle(596, 52, 100, 32);
            _btnApply.Visible = false;
            _btnApply.Click += delegate { BeginApply(); };
            _cardUpd.Controls.Add(_btnApply);

            // 打开设置时如果启动检查已经发现新版，直接把结果摆出来，不用再点一次
            if (known != null)
            {
                _rel = known;
                if (!known.Ok && known.Error.Length > 0) _lblUpd.Text = "上次检查失败：" + known.Error;
                else if (known.Newer && known.Ver.Length > 0) ShowNewer(known);
                else if (known.Ok) _lblUpd.Text = "已是最新版本（v" + Upd.Ver + "）";
            }

            // ---------------------------------------------------------- 右列勾选（左列全是滑条，右列全是开关，一眼分得清）
            _ckAuto = new FlatCheck();
            _ckAuto.Text = "开机自动启动";
            _ckAuto.Bounds = new Rectangle(444, 60, 240, 28);
            _ckAuto.Checked = autoStart;
            _cardLook.Controls.Add(_ckAuto);

            // 隐藏系统任务栏：把屏幕底边整条让给快捷栏，并把工作区撑满
            _ckHide = new FlatCheck();
            _ckHide.Text = "隐藏系统任务栏";
            _ckHide.Bounds = new Rectangle(444, 106, 240, 28);
            _ckHide.Checked = hideTaskbar;
            _cardLook.Controls.Add(_ckHide);

            // 取消自动隐藏：快捷栏常驻，不再跟着鼠标滑进滑出
            _ckNoHide = new FlatCheck();
            _ckNoHide.Text = "取消自动隐藏（常驻）";
            _ckNoHide.Bounds = new Rectangle(444, 152, 240, 28);
            _ckNoHide.Checked = noHide;
            _cardLook.Controls.Add(_ckNoHide);

            // 应用：立即按当前设置保存并生效，窗口不关，方便边看快捷栏边调
            FlatBtn apply = new FlatBtn();
            apply.Text = "应用";
            apply.Bounds = new Rectangle(436, 960, 96, 34);
            apply.Click += delegate
            {
                if (ApplyNow != null) ApplyNow(this, EventArgs.Empty);
            };
            Controls.Add(apply);

            FlatBtn cancel = new FlatBtn();
            cancel.Text = "取消";
            cancel.Bounds = new Rectangle(540, 960, 96, 34);
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(cancel);

            FlatBtn ok = new FlatBtn();
            ok.Text = "确定";
            ok.Accent = true;
            ok.Bounds = new Rectangle(646, 960, 96, 34);
            ok.Click += delegate { DialogResult = DialogResult.OK; Close(); };
            Controls.Add(ok);

            foreach (string p in itemPaths)
            {
                if (File.Exists(p) || Directory.Exists(p)) _paths.Add(p);
            }
            RefreshList();
            _ready = true;
            RefreshBarLimit();
            _init = true;
            ApplyTheme();
            Activated += delegate { bool light = UiIsLight(); if (light != _light) { ApplyTheme(); } };
        }

        private bool _light = true;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ReleaseCapture();
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr h, int msg, int w, int l);

        private void DragWindow()
        {
            ReleaseCapture();
            SendMessage(Handle, 0x00A1 /*WM_NCLBUTTONDOWN*/, 0x0002 /*HTCAPTION*/, 0);
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr h);

        // 打开时先把自己顶到最前（用一下置顶再放开），之后按普通窗口走，被别的窗口盖住属正常
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try
            {
                TopMost = true;
                Activate();
                BringToFront();
                SetForegroundWindow(Handle);
            }
            catch { }
            Timer t = new Timer();
            t.Interval = 900;
            t.Tick += delegate
            {
                t.Stop();
                t.Dispose();
                try { if (!IsDisposed) TopMost = false; }
                catch { }
            };
            t.Start();
        }

        // Win11：让系统给窗口做圆角 + 投影；老系统上退化成"直角色块"，所以下面再补一层圆角区域兜底
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int pref = 2;                                  // DWMWCP_ROUND
                DwmSetWindowAttribute(Handle, 33, ref pref, 4);
                int dark = _light ? 0 : 1;
                DwmSetWindowAttribute(Handle, 20, ref dark, 4); // 标题栏/边框跟着界面深浅色
            }
            catch { }
        }

        private void PaintFrame(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Gfx.Round(new Rectangle(0, 0, Width - 1, Height - 1), 18))
            using (Pen pen = new Pen(Pal2.CardBorder))
                g.DrawPath(pen, p);
        }

        // ---------------------------------------------------------- 控件工厂
        private Label MakeLabel(string text, int x, int y, int w)
        {
            Label l = new Label();
            l.AutoSize = false;
            l.Bounds = new Rectangle(x, y, w, 22);
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.Text = text;
            l.Font = new Font("Microsoft YaHei UI", 9f);
            return l;
        }

        // ---------------------------------------------------------- 自绘：输入框
        private void PaintPathBox(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, _pathBox.Width - 1, _pathBox.Height - 1);
            using (GraphicsPath p = Gfx.Round(r, 7))
            {
                using (SolidBrush b = new SolidBrush(Pal2.Input)) g.FillPath(b, p);
                using (Pen pen = new Pen(_hotPath ? Pal2.Accent : Pal2.InputBorder)) g.DrawPath(pen, p);
            }
        }

        // ---------------------------------------------------------- 主题
        private void SyncAlphaUi()
        {
            if (_slAlpha == null || _lblAlphaVal == null) return;
            _lblAlphaVal.Text = _slAlpha.Value <= 0 ? "纯色" : _slAlpha.Value + "%";
            _lblAlphaVal.Invalidate();
            _slAlpha.Invalidate();
        }

        // 设置界面用哪套配色：黑色 → 深色，白色 → 浅色，跟随系统 → 看系统
        private bool UiIsLight()
        {
            if (_bgMode == 0) return false;
            if (_bgMode == 1) return true;
            if (_bgMode == 3) return true;      // macOS 主题是浅色奶白，设置界面跟着走浅色
            return Theme.IsLight();
        }

        private void ApplyTheme()
        {
            _light = UiIsLight();
            Pal2.Load(_light);

            BackColor = Pal2.Bg;
            ForeColor = Pal2.Ink;

            foreach (Control c in Controls)
            {
                if (c is Label)
                {
                    if (c.Tag is string && (string)c.Tag == "title") c.ForeColor = Pal2.Ink;
                    else c.ForeColor = (c.Tag is string && (string)c.Tag == "muted") ? Pal2.Muted : Pal2.Label;
                }
            }

            // 卡片里的控件
            foreach (Control c in new Control[] { _cardLook, _cardItems, _cardUpd })
            {
                if (c == null) continue;
                foreach (Control cc in c.Controls)
                {
                    if (cc is Label) cc.ForeColor = (cc.Tag is string && (string)cc.Tag == "muted") ? Pal2.Muted : Pal2.Label;
                }
                c.Invalidate();
            }

            if (_tbDesktop != null) { _tbDesktop.BackColor = Pal2.Input; _tbDesktop.ForeColor = Pal2.Ink; }
            if (_pathBox != null) _pathBox.Invalidate();
            if (_listItems != null) _listItems.Invalidate();

            foreach (Control c in Controls)
            {
                if (c is FlatBtn || c is Slider || c is FlatCheck || c is Select) c.Invalidate();
            }
            _cardLook.Invalidate(true);
            _cardItems.Invalidate(true);
            if (_cardUpd != null) _cardUpd.Invalidate(true);
            Invalidate(true);
        }

        // ---------------------------------------------------------- 检查更新
        private void State(string s)
        {
            try { if (!IsDisposed && _lblUpd != null) _lblUpd.Text = s; }
            catch { }
        }

        private void ShowNewer(RelInfo ri)
        {
            State("发现新版本 v" + ri.Ver + "（当前 v" + Upd.Ver + "）");
            if (_btnApply != null)
            {
                _btnApply.Text = "更新到 v" + ri.Ver;
                _btnApply.Visible = true;
                _btnApply.Invalidate();
            }
        }

        private void BeginCheck()
        {
            if (_busy) return;
            _busy = true;
            _btnCheck.Text = "检查中…";
            _btnCheck.Invalidate();
            State("正在检查更新…");
            if (_btnApply != null) _btnApply.Visible = false;
            System.Threading.Thread t = new System.Threading.Thread(delegate()
            {
                RelInfo ri = Upd.Check(10000);
                try { BeginInvoke((MethodInvoker)delegate { OnChecked(ri); }); }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void OnChecked(RelInfo ri)
        {
            _busy = false;
            _btnCheck.Text = "检查更新";
            _btnCheck.Invalidate();
            _rel = ri;
            if (!ri.Ok) { State("检查失败：" + ri.Error); Log.Write("update check 失败：" + ri.Error); return; }
            Log.Write("update check local=" + Upd.Ver + " remote=" + ri.Ver + " newer=" + ri.Newer);
            if (ri.Newer) ShowNewer(ri);
            else State("已是最新版本（v" + Upd.Ver + "）");
        }

        private void BeginApply()
        {
            if (_busy || _rel == null || !_rel.Newer) return;
            string q = "将下载 v" + _rel.Ver + "（" + Math.Max(1, _rel.Size / 1024) + " KB）并重启快捷栏，确定现在更新吗？";
            if (MessageBox.Show(this, q, "检查更新", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

            _busy = true;
            _btnCheck.Enabled = false;
            _btnCheck.Invalidate();
            _btnApply.Enabled = false;
            _btnApply.Text = "更新中…";
            _btnApply.Invalidate();

            string exe = Application.ExecutablePath;
            string newPath = exe + ".new";
            RelInfo rel = _rel;
            System.Threading.Thread t = new System.Threading.Thread(delegate()
            {
                string url = string.IsNullOrEmpty(rel.Url) ? rel.UrlApi : rel.Url;
                string err = Upd.Download(url, newPath, delegate(int p) { Post("正在下载 v" + rel.Ver + " … " + p + "%"); }, 20000);
                if (err != null) { PostFail("下载失败：" + err); return; }

                if (string.IsNullOrEmpty(rel.Sha256)) { PostFail("发布页没有 SHA256，出于安全已取消更新"); return; }
                string got = Upd.Sha(newPath);
                if (!string.Equals(got, rel.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(newPath); } catch { }
                    PostFail("校验失败：下载到的文件与发布页 SHA256 不一致");
                    return;
                }
                Post("校验通过，正在替换文件…");
                string aerr = Upd.Apply(exe, newPath);
                if (aerr != null) { PostFail("替换失败：" + aerr); return; }
                Post("更新就绪，快捷栏即将重启");
                try { BeginInvoke((MethodInvoker)delegate { UpdatePending = true; DialogResult = DialogResult.OK; Close(); }); }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void Post(string s)
        {
            try { BeginInvoke((MethodInvoker)delegate { State(s); }); }
            catch { }
        }

        private void PostFail(string s)
        {
            Log.Write("update 失败：" + s);
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    _busy = false;
                    _btnCheck.Enabled = true;
                    _btnCheck.Invalidate();
                    _btnApply.Enabled = true;
                    _btnApply.Text = "重试更新";
                    _btnApply.Invalidate();
                    State(s);
                });
            }
            catch { }
        }

        // ---------------------------------------------------------- 列表
        private void RaiseChanged()
        {
            if (!_init) return;
            if (Changed != null) Changed(this, EventArgs.Empty);
        }

        private void SelectAll()
        {
            if (_listItems.Count == 0) return;
            _listItems.SelectAll();
        }

        private void ApplyDesktopText()
        {
            if (_tbDesktop == null) return;
            string p = _tbDesktop.Text.Trim().Trim('"');
            if (p.Length == 0)
            {
                _tbDesktop.Text = _desktop;
                return;
            }
            if (!Directory.Exists(p))
            {
                MessageBox.Show(this, "目录不存在：\r\n" + p, "桌面目录",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _tbDesktop.Text = _desktop;
                return;
            }
            if (string.Equals(p, _desktop, StringComparison.OrdinalIgnoreCase)) return;
            _desktop = p;
            RaiseChanged();
        }

        // 系统对话框（选择文件夹 / 打开文件）是原生窗口，自己不会认系统的深色主题，
        // 这里在它弹出期间轮询，把标题栏刷成和系统一致
        private void StartDialogTheme()
        {
            if (_dlgTimer == null)
            {
                _dlgTimer = new System.Windows.Forms.Timer();
                _dlgTimer.Interval = 120;
                _dlgTimer.Tick += delegate { SysDark.Follow(); };
                FormClosed += delegate { if (_dlgTimer != null) { _dlgTimer.Stop(); _dlgTimer.Dispose(); } };
            }
            SysDark.Follow();
            _dlgTimer.Start();
        }

        private void StopDialogTheme()
        {
            if (_dlgTimer != null) _dlgTimer.Stop();
        }

        // 从桌面目录里挑图标（可多选）加进快捷栏
        private void AddDesktopIcons()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "从桌面选择要添加的图标（可多选）";
                d.Multiselect = true;
                d.CheckFileExists = true;
                d.Filter = "快捷方式|*.lnk;*.url|程序|*.exe|所有文件|*.*";
                string start = _tbDesktop.Text.Trim();
                if (Directory.Exists(start)) d.InitialDirectory = start;
                else if (Directory.Exists(_desktop)) d.InitialDirectory = _desktop;
                StartDialogTheme();
            DialogResult dr;
            try { dr = d.ShowDialog(this); }
            finally { StopDialogTheme(); }
            if (dr == DialogResult.OK) AddPaths(d.FileNames);
            }
        }

        private void AddPaths(IEnumerable<string> items)
        {
            bool any = false;
            foreach (string raw in items)
            {
                string p = raw;
                if (!File.Exists(p) && !Directory.Exists(p)) continue;
                bool dup = false;
                foreach (string e in _paths)
                {
                    if (string.Equals(e, p, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                }
                if (dup) continue;
                _paths.Add(p);
                any = true;
            }
            if (!any) return;
            RefreshList();
            _listItems.SelectOnly(_paths.Count - 1);
            RaiseChanged();
        }

        // 双击列表空白处，像打开文件夹一样打开桌面图标目录
        private void OpenDesktopFolder()
        {
            string p = (_tbDesktop != null) ? _tbDesktop.Text.Trim() : "";
            if (p.Length == 0 || !Directory.Exists(p)) p = _desktop;
            if (p.Length == 0 || !Directory.Exists(p)) return;
            try { System.Diagnostics.Process.Start("explorer.exe", "\"" + p + "\""); }
            catch { }
        }

        private void RemoveSelected()
        {
            if (_paths.Count == 0) return;
            List<int> del = new List<int>();
            foreach (int i in _listItems.SelectedIndices) if (i >= 0 && i < _paths.Count) del.Add(i);
            if (del.Count == 0) return;
            del.Sort();
            for (int i = del.Count - 1; i >= 0; i--) _paths.RemoveAt(del[i]);
            RefreshList();
            if (_paths.Count > 0)
                _listItems.SelectOnly(Math.Min(del[0], _paths.Count - 1));
            RaiseChanged();
        }

        private void MoveSelected(int delta)
        {
            int i = _listItems.SelectedIndex;
            int j = i + delta;
            if (i < 0 || j < 0 || j >= _paths.Count) return;
            string tmp = _paths[i];
            _paths[i] = _paths[j];
            _paths[j] = tmp;
            RefreshList();
            _listItems.SelectOnly(j);
            RaiseChanged();
        }

        private void RefreshList()
        {
            // 名字、图标都由磁贴自己取，这里只把路径丢过去
            _listItems.SetItems(_paths);
            // 空的时候收掉上方那行说明，提示交给空状态的大加号
            if (_lblListTip != null) _lblListTip.Visible = _paths.Count > 0;
        }

        // 白条长度上限跟着图标数量/尺寸/间距走：最多和图标那一排一样长
        // 白条长度：滑条上限随图标数变化，但显示的是「达到上限的百分比」，
        // 拉到最右永远显示 100%（= 正好到最外那颗图标的边缘）
        private int BarText()
        {
            if (_slBar == null) return 50;
            int mx = _slBar.Maximum <= 0 ? 100 : _slBar.Maximum;
            int v = _slBar.Value;
            int pc = (int)Math.Round(v * 100.0 / mx);
            if (pc < 1) pc = 1;
            if (pc > 100) pc = 100;
            return pc;
        }

        private void RefreshBarLimit()
        {
            if (_slBar == null || _maxBar == null || !_ready) return;
            int mx = _maxBar(_paths.Count, IconSize, Gap);
            if (mx < 5) mx = 5;
            if (mx > 100) mx = 100;
            _slBar.Maximum = mx;
            if (_slBar.Value > mx) _slBar.Value = mx;
            if (_lblBarVal != null) _lblBarVal.Text = BarText() + "%";
        }

        // 毫秒转成人看的秒数：0 = 立刻，其余保留一位小数
        private string HoverText()
        {
            if (_slHover == null) return "0.6 秒";
            int v = _slHover.Value;
            if (v <= 0) return "立刻";
            double sec = v / 1000.0;
            return sec.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " 秒";
        }
    }
}
