using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MyDock
{
    public enum DockEdge { None = 0, Left = 1, Top = 2, Right = 3, Bottom = 4 }

    internal static class Log
    {
        public static string FilePath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "dock.log");
        public static void Write(string s)
        {
            try { File.AppendAllText(FilePath, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + "\r\n"); }
            catch { }
        }
    }

    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("winmm.dll")]
        private static extern int timeBeginPeriod(int period);

        [DllImport("winmm.dll")]
        private static extern int timeEndPeriod(int period);

        [DllImport("winmm.dll")]
        internal static extern int timeSetEvent(int delay, int res, TimerProc proc, IntPtr user, int flags);

        [DllImport("winmm.dll")]
        internal static extern int timeKillEvent(int id);

        internal delegate void TimerProc(int id, int msg, IntPtr user, IntPtr p1, IntPtr p2);

        [STAThread]
        private static void Main()
        {
            // 启动痕迹：开机自启没起来时，靠这行判断是"没被调用"还是"起来了又退了"
            try { Log.Write("boot pid=" + Process.GetCurrentProcess().Id + " args=" + string.Join(" ", Environment.GetCommandLineArgs())); }
            catch { }

            // 命令行模式：只跑更新逻辑，不创建快捷栏窗口（便于排查、也便于脚本化更新）
            string[] argv = Environment.GetCommandLineArgs();
            if (Upd.HasArg(argv, "/update-check")) { Environment.ExitCode = Upd.CliCheck(); return; }
            if (Upd.HasArg(argv, "/update-apply"))
            {
                string url = null;
                for (int i = 0; i < argv.Length; i++)
                {
                    if (!string.Equals(argv[i], "/update-apply", StringComparison.OrdinalIgnoreCase)) continue;
                    if (i + 1 < argv.Length && !argv[i + 1].StartsWith("/")) url = argv[i + 1];
                    break;
                }
                Environment.ExitCode = Upd.CliApply(url);
                return;
            }

            bool created = false;
            Mutex mut = null;
            // Global\ 命名对象在受限令牌下可能创建失败（UnauthorizedAccessException），
            // 失败就退回 Local\，绝不因为互斥体异常导致整个程序起不来
            try { mut = new Mutex(true, "Global\\MyDock_SingleInstance_2026", out created); }
            catch
            {
                try { mut = new Mutex(true, "Local\\MyDock_SingleInstance_2026", out created); }
                catch { created = true; }
            }
            using (mut)
            {
                if (!created) { Log.Write("boot 已有实例在运行，本进程退出"); return; }
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Log.Write("THREAD EXC: " + e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
                {
                    Log.Write("UNHANDLED: " + e.ExceptionObject);
                    try { TaskbarCtl.Restore(); } catch { }     // 崩了也要把任务栏放回来
                };
                try { SetProcessDPIAware(); }
                catch { }
                // 把系统定时器精度提到 1ms，动画才能真正跑满帧
                try { timeBeginPeriod(1); }
                catch { }
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new DockForm());
                }
                finally
                {
                    try { timeEndPeriod(1); }
                    catch { }
                }
            }
        }
    }

    // ---------------------------------------------------------------- 画笔工具
    internal static class Gfx
    {
        public static GraphicsPath Circle(Rectangle r)
        {
            GraphicsPath p = new GraphicsPath();
            p.AddEllipse(r);
            return p;
        }

        public static GraphicsPath Circle(RectangleF r)
        {
            GraphicsPath p = new GraphicsPath();
            p.AddEllipse(r);
            return p;
        }

        public static GraphicsPath Round(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            if (radius <= 0 || r.Width <= radius * 2 || r.Height <= radius * 2)
            {
                p.AddRectangle(r);
                p.CloseFigure();
                return p;
            }
            int d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // 反锐化掩模：把「原图 - 原图的高斯模糊」按 amount 加回去。
        // 大图缩到小尺寸时双三次会把笔画边缘抹淡，缩得越多越该补一点锐度
        // （EPIC 那种白细字、Edge 那种渐变都是这么救回来的）。
        public static void Sharpen(Bitmap b, float amount)
        {
            if (b == null || amount <= 0.01f) return;
            int w = b.Width, h = b.Height;
            System.Drawing.Imaging.BitmapData bd = b.LockBits(new Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.ReadWrite,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            int stride = bd.Stride;
            byte[] buf = new byte[stride * h];
            System.Runtime.InteropServices.Marshal.Copy(bd.Scan0, buf, 0, buf.Length);

            // 3×3 高斯近似核，只算内部像素
            float[] k = { 1f, 2f, 1f, 2f, 4f, 2f, 1f, 2f, 1f };
            const float ks = 16f;

            for (int y = 1; y < h - 1; y++)
            {
                int row = y * stride;
                for (int x = 1; x < w - 1; x++)
                {
                    int i = row + x * 4;
                    if (buf[i + 3] < 6) continue;      // 全透明像素没必要锐化
                    int ki = 0;
                    for (int ch = 0; ch < 3; ch++)
                    {
                        float blur = 0f;
                        ki = 0;
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int r2 = (y + dy) * stride;
                            for (int dx = -1; dx <= 1; dx++)
                                blur += buf[r2 + (x + dx) * 4 + ch] * k[ki++];
                        }
                        blur /= ks;
                        float v = buf[i + ch] + amount * (buf[i + ch] - blur);
                        buf[i + ch] = (byte)(v < 0f ? 0 : (v > 255f ? 255 : v));
                    }
                }
            }
            System.Runtime.InteropServices.Marshal.Copy(buf, 0, bd.Scan0, buf.Length);
            b.UnlockBits(bd);
        }
    }

    // ---------------------------------------------------------------- 配色
    internal static class Pal
    {
        public static readonly Color Panel = Color.FromArgb(26, 28, 32);      // 面板底色（无背景模式时兼作透明键）
        public static readonly Color Bar = Color.FromArgb(238, 242, 246);     // 白条
    }

    // ---------------------------------------------------------------- 白色拖动手柄
    internal class HandleStrip : Control
    {
        public bool Plain;   // 无背景模式下用直角绘制，避免透明键边缘出现紫边
        public float Reveal = 1f;   // 0~1：胶囊从中间往两边长出来，进出不硬闪

        public HandleStrip()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Cursor = Cursors.SizeAll;
            BackColor = Pal.Panel;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int w = Math.Max(2, Width);
            int h = Math.Max(2, Height);

            // 无背景模式：先把控件底色铺满透明键颜色，再画胶囊，避免残留直角
            if (Plain)
            {
                using (SolidBrush bg = new SolidBrush(BackColor))
                    g.FillRectangle(bg, ClientRectangle);
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            // 按 Reveal 收缩胶囊长度，中心对齐，进出都像“长出来/缩回去”
            float rv = Reveal;
            if (rv < 0f) rv = 0f;
            if (rv > 1f) rv = 1f;
            if (rv <= 0.01f) return;

            Rectangle box = new Rectangle(0, 0, w, h);
            if (w >= h)
            {
                int cw = (int)Math.Round(w * rv);
                if (cw < h) cw = Math.Min(h, w);   // 再短就是个圆点，够用了
                box = new Rectangle((w - cw) / 2, 0, cw, h);
            }
            else
            {
                int ch = (int)Math.Round(h * rv);
                if (ch < w) ch = Math.Min(w, h);
                box = new Rectangle(0, (h - ch) / 2, w, ch);
            }

            int rad = Math.Min(box.Width, box.Height) / 2;      // 半圆端头 = 胶囊形，最圆滑
            if (rad < 1) rad = 1;

            GraphicsPath p = new GraphicsPath();
            p.AddArc(box.X, box.Y, rad * 2, rad * 2, 180, 90);
            p.AddArc(box.Right - rad * 2, box.Y, rad * 2, rad * 2, 270, 90);
            p.AddArc(box.Right - rad * 2, box.Bottom - rad * 2, rad * 2, rad * 2, 0, 90);
            p.AddArc(box.X, box.Bottom - rad * 2, rad * 2, rad * 2, 90, 90);
            p.CloseFigure();
            using (p)
            using (SolidBrush b = new SolidBrush(Pal.Bar))
                g.FillPath(b, p);
        }
    }

    // ---------------------------------------------------------------- 顶端“桌面文件夹”入口 / 底端“设置”入口
    internal class SpecialButton : Control
    {
        public Action Press;
        private readonly Image _img;
        private readonly bool _gear;
        private readonly Color _bg;
        private bool _hover;

        public SpecialButton(Image img, bool gear, Color bg, int size)
        {
            _img = img;
            _gear = gear;
            _bg = bg;
            BackColor = bg;
            Size = new Size(size, size);
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location))
            {
                if (Press != null) Press();
            }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            using (SolidBrush b = new SolidBrush(_bg))
                g.FillRectangle(b, ClientRectangle);

            if (_hover)
            {
                Rectangle hr = new Rectangle(0, 0, Width - 1, Height - 1);
                using (GraphicsPath p = Gfx.Round(hr, 9))
                {
                    using (SolidBrush hb = new SolidBrush(Color.FromArgb(64, 255, 255, 255)))
                        g.FillPath(hb, p);
                    using (Pen pen = new Pen(Color.FromArgb(120, 255, 255, 255)))
                        g.DrawPath(pen, p);
                }
            }

            if (_img != null)
            {
                Rectangle dr = ClientRectangle;
                dr.Inflate(-2, -2);
                int rad = (int)Math.Round(Math.Min(dr.Width, dr.Height) * 0.235);
                if (rad < 4) rad = 4;
                using (GraphicsPath p = Gfx.Round(dr, rad))
                {
                    GraphicsState st = g.Save();
                    g.SetClip(p, CombineMode.Replace);
                    g.DrawImage(_img, dr);
                    g.Restore(st);
                }
            }
            else if (_gear)
            {
                DrawGear(g);
            }
        }

        private void DrawGear(Graphics g)
        {
            Rectangle r = ClientRectangle;
            r.Inflate(-3, -3);
            float cx = r.X + r.Width / 2f;
            float cy = r.Y + r.Height / 2f;
            float outer = Math.Min(r.Width, r.Height) * 0.46f;
            float body = outer * 0.66f;

            Color c = _hover ? Color.FromArgb(255, 255, 255) : Color.FromArgb(206, 212, 220);
            using (SolidBrush br = new SolidBrush(c))
            {
                for (int i = 0; i < 8; i++)
                {
                    GraphicsState st = g.Save();
                    g.TranslateTransform(cx, cy);
                    g.RotateTransform(i * 45f);
                    g.FillRectangle(br, -outer * 0.11f, -outer, outer * 0.22f, outer - body * 0.85f);
                    g.Restore(st);
                }
                g.FillEllipse(br, cx - body, cy - body, body * 2, body * 2);

                GraphicsPath ring = new GraphicsPath();
                ring.AddEllipse(cx - body, cy - body, body * 2, body * 2);
                using (Pen pen = new Pen(c, 1.2f)) g.DrawPath(pen, ring);
                ring.Dispose();
            }
            using (SolidBrush hole = new SolidBrush(_bg))
                g.FillEllipse(hole, cx - body * 0.42f, cy - body * 0.42f, body * 0.84f, body * 0.84f);
        }
    }

    // ---------------------------------------------------------------- 单个快捷方式（纯数据 + 自绘）
    // ---------------------------------------------------------------- 拖动浮影
    // 主面板只有“图标总宽 + 一点余量”这么大，图标一旦被拖出窗口就会被裁掉。
    // 所以拖动时另开一块跟随鼠标的分层小窗：鼠标穿透、不抢焦点，松手立刻消失，
    // 图标回到白条里它该在的格子。
    internal class DragGhost : Form
    {
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLEND { public byte Op, Flags, Alpha, Format; }

        [DllImport("user32.dll")]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref Point pos, ref Size size,
            IntPtr hdcSrc, ref Point src, int key, ref BLEND blend, int flags);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);

        private Bitmap _buf;
        private bool _shown;

        public DragGhost()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            SetStyle(ControlStyles.UserPaint | ControlStyles.Opaque, true);
            Bounds = new Rectangle(-2400, -2400, 1, 1);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080;   // TOOLWINDOW
                cp.ExStyle |= 0x08000000;   // NOACTIVATE
                cp.ExStyle |= 0x00080000;   // LAYERED
                cp.ExStyle |= 0x00000020;   // TRANSPARENT：鼠标事件全部穿透
                return cp;
            }
        }

        public void ShowAt(Bitmap disc, int size, Point center)
        {
            if (disc == null) return;

            int s = (int)Math.Round(size * 1.14f);
            int pad = 14;
            int c = s + pad * 2;
            if (_buf == null || _buf.Width != c)
            {
                if (_buf != null) _buf.Dispose();
                _buf = new Bitmap(c, c, PixelFormat.Format32bppPArgb);
            }

            using (Graphics g = Graphics.FromImage(_buf))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;

                int x = (c - s) / 2, y = (c - s) / 2 - 3;

                // 落地影子（两层，外浅内深），拖动时看起来是“拿起来”的
                using (SolidBrush b = new SolidBrush(Color.FromArgb(30, 0, 0, 0)))
                    g.FillEllipse(b, x + 1, y + s - 12, s - 2, 16);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(48, 0, 0, 0)))
                    g.FillEllipse(b, x + 5, y + s - 10, s - 10, 11);

                InterpolationMode im = g.InterpolationMode;
                g.DrawImage(disc, new Rectangle(x, y, s, s));
                g.InterpolationMode = im;
            }

            IntPtr h = Handle;   // 强制建句柄（不显示就不会闪一下）
            if (!_shown) { _shown = true; Show(); }
            Push(h, new Point(center.X - c / 2, center.Y - c / 2));
        }

        public void HideGhost()
        {
            if (!_shown) return;
            Push(Handle, new Point(-2400, -2400));
        }

        private void Push(IntPtr hwnd, Point pos)
        {
            if (_buf == null) return;
            IntPtr scr = GetDC(IntPtr.Zero);
            IntPtr mem = CreateCompatibleDC(scr);
            IntPtr hb = _buf.GetHbitmap(Color.FromArgb(0, 0, 0, 0));
            IntPtr old = SelectObject(mem, hb);

            Size size = new Size(_buf.Width, _buf.Height);
            Point src = new Point(0, 0);
            BLEND bl = new BLEND();
            bl.Op = 0;
            bl.Flags = 0;
            bl.Alpha = 255;
            bl.Format = 1;
            UpdateLayeredWindow(hwnd, scr, ref pos, ref size, mem, ref src, 0, ref bl, 2);

            SelectObject(mem, old);
            DeleteObject(hb);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, scr);
        }
    }

    internal class DockItem
    {
        public readonly string TargetPath;
        public Rectangle R;          // 在面板里的位置
        public bool Hover;
        public float H;              // 悬停放大进度：0 常态 / 1 放大到位
        public float HTarget;        // 放大动画目标
        public float HFrom;          // 本段动画起点
        public int HStart;           // 本段动画起始时刻（ms）

        // 换位动画：别的图标让出位置时，不是“瞬移”到新槽位，而是从旧位置滑过去。
        // SX/SY 是还差多少没走完的位移（px），画的时候直接叠在 R 上；_mvX0/_mvY0 是本段起点。
        public float SX, SY;
        private float _mvX0, _mvY0;
        private int _mvStart;
        private const int MOVE_MS = 170;

        // 松手落位：图标从浮影换回面板里那颗，带一点“收进去”的缩放，避免硬切
        private float _popK = 1f;
        private float _popFrom = 1f;
        private int _popStart;
        private const int POP_MS = 200;

        private readonly Bitmap _disc;
        private Bitmap _refl;        // macOS 模板：图标（含浅色外壳）的倒影，已垂直翻转 + 压扁 + alpha 渐变

        private readonly bool _sharedDisc;   // 圆盘来自缓存时不能在 Dispose 里释放

        public DockItem(string path, Image img, int size)
            : this(path, img, size, false, null) { }

        public DockItem(string path, Image img, int size, bool mac)
            : this(path, img, size, mac, null) { }

        public DockItem(string path, Image img, int size, bool mac, Bitmap prebaked)
        {
            TargetPath = path;
            if (prebaked != null)
            {
                _disc = prebaked;
                _sharedDisc = true;
            }
            else
            {
                // 圆盘按「悬停放大后的最大尺寸 × 1.5」烘焙：常显是降采样，比升采样实；
                // 悬停放大到 1.28 倍也还接近 1:1，不会一放大就发虚
                int bake = BakeSize(size);
                _disc = mac ? MakeMacTile(img, bake) : MakeDisc(img, TintOf(img), bake);
            }
            if (mac && _disc != null) _refl = MakeReflection(_disc);
        }

        // 倒影：与图标 1:1 的完整镜像（不压扁），只让顶部 REFLECT_H 那一截可见、并线性淡到全透明
        public const float REFLECT_H = 0.40f;

        public bool Hit(Point p) { return R.Contains(p); }

        public Bitmap Disc { get { return _disc; } }

        // ------------------------------------------------------------ macOS 图标：浅色圆角外壳 + 内嵌图标
        internal static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            GraphicsPath p = new GraphicsPath();
            float lim = Math.Min(r.Width, r.Height) / 2f;
            if (rad < 0f) rad = 0f;
            if (rad > lim) rad = lim;
            float d = rad * 2f;
            if (d <= 0.01f) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180f, 90f);
            p.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            p.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
            p.CloseFigure();
            return p;
        }

        internal static Bitmap MakeMacTile(Image src, int size)
        {
            if (src == null || size <= 0) return null;
            Bitmap bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;

                    // 外壳：米白圆角方片，圆角约为边长的 22%（macOS squircle 观感）
                    using (GraphicsPath shell = RoundRect(new RectangleF(0.5f, 0.5f, size - 1f, size - 1f), size * 0.225f))
                    {
                        using (SolidBrush sb = new SolidBrush(Color.FromArgb(236, 249, 247, 244)))
                            g.FillPath(sb, shell);
                    }

                    // 图标本体缩进一圈，再按同样的圆角裁进去
                    float pad = size * 0.078f;
                    RectangleF inner = new RectangleF(pad, pad, size - pad * 2f, size - pad * 2f);
                    GraphicsState st = g.Save();
                    using (GraphicsPath clip = RoundRect(inner, inner.Width * 0.19f))
                    {
                        g.SetClip(clip, CombineMode.Replace);
                        g.DrawImage(src, inner);
                    }
                    g.Restore(st);
                }
            }
            catch { }
            return bmp;
        }

        // 倒影：原尺寸垂直翻转（1:1，不压缩），只在顶部一截做 alpha 淡出，其余全透明
        private static Bitmap MakeReflection(Bitmap tile)
        {
            if (tile == null) return null;
            int w = tile.Width, h = tile.Height;
            int vis = Math.Max(2, (int)Math.Round(h * REFLECT_H));
            Bitmap refl = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                using (Graphics g = Graphics.FromImage(refl))
                {
                    g.Clear(Color.Transparent);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.TranslateTransform(0f, h);
                    g.ScaleTransform(1f, -1f);
                    g.DrawImage(tile, 0f, 0f, w, h);
                }

                System.Drawing.Imaging.BitmapData bd = refl.LockBits(new Rectangle(0, 0, w, h),
                    System.Drawing.Imaging.ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                int bytes = Math.Abs(bd.Stride) * h;
                byte[] buf = new byte[bytes];
                System.Runtime.InteropServices.Marshal.Copy(bd.Scan0, buf, 0, bytes);
                for (int y = 0; y < h; y++)
                {
                    // 贴图标那侧（y=0）最实，到 vis 处刚好归零；再往下整片抹掉
                    float f;
                    if (y < vis) f = 0.44f * (1f - y / (float)vis);
                    else f = 0f;
                    int row = y * bd.Stride;
                    for (int x = 0; x < w; x++)
                    {
                        int i = row + x * 4 + 3;         // BGRA 的 A
                        buf[i] = (byte)(buf[i] * f);
                    }
                }
                System.Runtime.InteropServices.Marshal.Copy(buf, 0, bd.Scan0, bytes);
                refl.UnlockBits(bd);
            }
            catch { }
            return refl;
        }

        // 取图标自身的平均色，作为圆形底盘的颜色（透明底图标也不会露出方角）
        // 用 LockBits 整块读，不再逐像素 GetPixel —— 图标一多，GetPixel 就是最大的耗时点
        internal static Color TintOf(Image img)
        {
            if (img == null) return Pal.Panel;
            Color avg = Pal.Panel;
            try
            {
                using (Bitmap bmp = new Bitmap(img))
                {
                    Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
                    System.Drawing.Imaging.BitmapData bd = bmp.LockBits(rect,
                        System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try
                    {
                        int stride = bd.Stride, w = bmp.Width, h = bmp.Height;
                        byte[] buf = new byte[stride * h];
                        System.Runtime.InteropServices.Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                        int step = w > 96 ? 2 : 1;
                        long r = 0, g = 0, b = 0, n = 0;
                        for (int y = 0; y < h; y += step)
                        {
                            int row = y * stride;
                            for (int x = 0; x < w; x += step)
                            {
                                int i = row + x * 4;
                                byte a = buf[i + 3];
                                if (a < 210) continue;            // BGRA
                                b += buf[i]; g += buf[i + 1]; r += buf[i + 2]; n++;
                            }
                        }
                        if (n > 0)
                            avg = Color.FromArgb((int)(r / n), (int)(g / n), (int)(b / n));

                        // 底色优先取四个角：圆盘边缘那半圈是“底色和 tint 混合”出来的，
                        // 用全图平均色（豆包这种头像占大半的会算出灰）会在圆边上留一圈脏灰；
                        // 取角上的底色，边缘就直接融进图标自己的底色里
                        int blk = w / 8; if (blk < 6) blk = 6;
                        long cr = 0, cg = 0, cb = 0; int cn = 0;
                        int[] xs2 = { 0, w - blk };
                        int[] ys2 = { 0, h - blk };
                        foreach (int y0 in ys2)
                            foreach (int x0 in xs2)
                                for (int y = y0; y < y0 + blk; y++)
                                {
                                    int row2 = y * stride;
                                    for (int x = x0; x < x0 + blk; x++)
                                    {
                                        int i2 = row2 + x * 4;
                                        if (buf[i2 + 3] < 210) continue;
                                        cb += buf[i2]; cg += buf[i2 + 1]; cr += buf[i2 + 2]; cn++;
                                    }
                                }
                        if (cn >= blk * blk * 3)
                            avg = Color.FromArgb((int)(cr / cn), (int)(cg / cn), (int)(cb / cn));
                    }
                    finally { bmp.UnlockBits(bd); }
                }
            }
            catch { }
            return avg;
        }

        // 烘一张真正带 alpha 的圆盘。
        // 以前是「先把图放大 4 倍、再把整张图缩回来」求抗锯齿边缘，这一放一缩等于给图标过了一遍模糊滤镜：
        // 扁平色的图标看不出来，EPIC 那种带细字的、Edge 那种细腻渐变的就直接糊了。
        // 现在只做一次源图 → 成品尺寸的重采样，圆边的半透明覆盖度按像素解析算（每像素 4×4 子样），
        // 边缘照样平滑，图标细节一点不丢。
        internal static Bitmap MakeDisc(Image src, Color tint, int size)
        {
            if (src == null || size <= 0) return null;

            Bitmap art = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(art))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.DrawImage(src, new Rectangle(0, 0, size, size));
            }

            // 大图缩小会削弱对比：按比例补一点锐度，缩得越狠补得越多
            float ratio = (float)Math.Max(src.Width, src.Height) / size;
            if (ratio >= 1.5f) Gfx.Sharpen(art, ratio >= 3f ? 0.8f : 0.55f);

            Bitmap disc = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            System.Drawing.Imaging.BitmapData bdA = art.LockBits(new Rectangle(0, 0, size, size),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            System.Drawing.Imaging.BitmapData bdD = disc.LockBits(new Rectangle(0, 0, size, size),
                System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                int aStride = bdA.Stride, dStride = bdD.Stride;
                byte[] abuf = new byte[aStride * size];
                System.Runtime.InteropServices.Marshal.Copy(bdA.Scan0, abuf, 0, abuf.Length);
                byte[] dbuf = new byte[dStride * size];

                float cx = size / 2f, cy = size / 2f;
                float rOut = size / 2f - 0.5f;
                float r2 = rOut * rOut;
                const int SUB = 4;

                for (int y = 0; y < size; y++)
                {
                    int arow = y * aStride, drow = y * dStride;
                    for (int x = 0; x < size; x++)
                    {
                        int hits = 0;
                        for (int sy = 0; sy < SUB; sy++)
                        {
                            float py = y + (sy + 0.5f) / SUB - cy;
                            float py2 = py * py;
                            for (int sx = 0; sx < SUB; sx++)
                            {
                                float px = x + (sx + 0.5f) / SUB - cx;
                                if (px * px + py2 <= r2) hits++;
                            }
                        }

                        int di = drow + x * 4;
                        if (hits == 0)
                        {
                            dbuf[di] = dbuf[di + 1] = dbuf[di + 2] = dbuf[di + 3] = 0;
                            continue;
                        }

                        int ai = arow + x * 4;
                        int artA = abuf[ai + 3];
                        float k = artA / 255f;
                        // 先铺图标主色，再把图标本身叠上去：颜色 = tint*(1-a) + 图标色*a
                        dbuf[di] = (byte)Math.Round(tint.B * (1f - k) + abuf[ai] * k);
                        dbuf[di + 1] = (byte)Math.Round(tint.G * (1f - k) + abuf[ai + 1] * k);
                        dbuf[di + 2] = (byte)Math.Round(tint.R * (1f - k) + abuf[ai + 2] * k);
                        dbuf[di + 3] = (byte)Math.Round(255f * hits / (SUB * SUB));
                    }
                }
                System.Runtime.InteropServices.Marshal.Copy(dbuf, 0, bdD.Scan0, dbuf.Length);
            }
            finally
            {
                art.UnlockBits(bdA);
                disc.UnlockBits(bdD);
            }
            art.Dispose();
            return disc;
        }
        // 悬停放大倍数：0.28 相当于图标长到 82px 左右（半径各涨约 9px），
        // 竖向 9 颗时首尾正好还能塞进面板（面板上下各留 10px 边距）
        public const float HOVER_ZOOM = 0.28f;

        // 圆盘烘焙尺寸：图标尺寸 × 放大上限 × 1.5。48px 图标烘到 96，
        // 常显时是 96→48 的降采样（边缘更实），悬停放大约 62px 时也还是降采样，不发虚。
        public static int BakeSize(int iconSize)
        {
            int bake = (int)Math.Ceiling(iconSize * (1f + HOVER_ZOOM * 1.08f) * 1.5f);
            if (bake < iconSize * 2) bake = iconSize * 2;
            return bake;
        }

        // k = 本帧的缩放倍数（1 为常态，由悬停进度驱动）；shift = 沿栏方向的位移（邻居被“推开”的涟漪）
        public void Paint(Graphics g, int size, float alpha, float k, float shift, bool vert, bool mac)
        {
            if (_disc == null || alpha <= 0.01f) return;
            float a = alpha > 1f ? 1f : alpha;
            if (k < 0.5f) k = 0.5f;
            float d = size * k * _popK;
            float dx = R.X + (size - d) * 0.5f + (vert ? 0f : shift) + SX;
            float dy = R.Y + (size - d) * 0.5f + (vert ? shift : 0f) + SY;

            // macOS 模板：倒影先画，1:1 完整镜像，超出可见高度的那部分本来就是透明的
            if (mac && _refl != null)
            {
                int iw = (int)Math.Round(d);
                int ih = iw;
                if (iw > 0)
                {
                    using (ImageAttributes ia2 = new ImageAttributes())
                    {
                        ColorMatrix cm2 = new ColorMatrix();
                        cm2.Matrix33 = a;
                        ia2.SetColorMatrix(cm2, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                        g.DrawImage(_refl, new Rectangle((int)Math.Round(dx), (int)Math.Round(dy + d + 1f), iw, ih),
                                    0f, 0f, (float)_refl.Width, (float)_refl.Height, GraphicsUnit.Pixel, ia2);
                    }
                }
            }

            using (ImageAttributes ia = new ImageAttributes())
            {
                ColorMatrix cm = new ColorMatrix();
                if (a < 0.999f) cm.Matrix33 = a;
                ia.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);

                // 关键：用浮点缩放矩阵来画，缩放全程连续亚像素变化。
                // 之前按 Math.Round 取整尺寸，放大过程会一像素一像素地跳，那就是“抖动”的来源。
                GraphicsState st = g.Save();
                // 圆盘是按住 96 烘的、常显要缩到 48：这里必须是高质量重采样，
                // 否则双线性一缩，边缘会糊成一片
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TranslateTransform(dx, dy);
                float sc = d / _disc.Width;
                g.ScaleTransform(sc, sc);
                g.DrawImage(_disc, new Rectangle(0, 0, _disc.Width, _disc.Height),
                            0, 0, _disc.Width, _disc.Height, GraphicsUnit.Pixel, ia);
                g.Restore(st);
            }
        }

        // 换位：把「刚才还在旧槽位」这件事记下来，这一帧先按旧位置画，然后逐帧滑到新位置
        public void ShiftFrom(int dx, int dy)
        {
            if (dx == 0 && dy == 0) return;
            // 动画途中又被插了一次队（拖动很快时很常见）：从“当前画到的位置”续上新目标，
            // 而不是从旧起点重来，否则会看到图标往回弹一下
            _mvX0 = SX + dx;
            _mvY0 = SY + dy;
            // 立刻把位移落到 SX/SY 上：换位是 LayoutRects 当场改掉 R 的，
            // 如果只记 _mvX0 等下一帧 AnimStep 再算，中间这一帧会先按新槽位画出来（闪一下），
            // 再弹回旧位置开始滑 —— 就是“先跳到目标再回去做动画”的观感
            SX = _mvX0;
            SY = _mvY0;
            _mvStart = Environment.TickCount;
        }

        public void Pop()
        {
            _popFrom = 1.16f;
            _popK = _popFrom;
            _popStart = Environment.TickCount;
        }

        private static float OutCubic(float t)
        {
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;
            float u = 1f - t;
            return 1f - u * u * u;
        }

        // 推进本颗图标自己的两个小动画，返回“这一帧还需要重画吗”
        public bool AnimStep()
        {
            bool live = false;

            if (_mvStart != 0 || SX != 0f || SY != 0f)
            {
                int el = Environment.TickCount - _mvStart;
                if (el >= MOVE_MS) { SX = SY = 0f; _mvStart = 0; }
                else if (el >= 0)
                {
                    float e = OutCubic(el / (float)MOVE_MS);
                    SX = _mvX0 * (1f - e);
                    SY = _mvY0 * (1f - e);
                    live = true;
                }
            }

            if (_popStart != 0)
            {
                int el2 = Environment.TickCount - _popStart;
                if (el2 >= POP_MS) { _popK = 1f; _popStart = 0; }
                else if (el2 >= 0)
                {
                    float e2 = OutCubic(el2 / (float)POP_MS);
                    _popK = _popFrom + (1f - _popFrom) * e2;
                    live = true;
                }
                else live = true;
            }

            return live;
        }

        public void Dispose()
        {
            if (!_sharedDisc && _disc != null) _disc.Dispose();   // 缓存的圆盘是公用的，交给缓存自己管
            if (_refl != null) _refl.Dispose();
        }

        public void Launch()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(TargetPath);
                psi.UseShellExecute = true;
                string dir = Path.GetDirectoryName(TargetPath);
                if (dir != null && Directory.Exists(dir)) psi.WorkingDirectory = dir;
                Process.Start(psi);
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- 悬停名字小气泡
    internal class NameChip : Form
    {
        private const int MARGIN = 10;   // 阴影留白
        private const int PADX = 11;
        private const int PADY = 6;
        private string _txt = "";
        private Bitmap _buf;
        private Font _font = new Font("Microsoft YaHei UI", 9f);

        public NameChip()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            // 不自己置顶：靠 Owner 关系跟着 Dock 的 z 序走，Dock 被窗口盖住时它也该被盖住
            TopMost = false;
            DoubleBuffered = false;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080;   // WS_EX_TOOLWINDOW
                cp.ExStyle |= 0x08000000;   // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00080000;   // WS_EX_LAYERED
                return cp;
            }
        }

        protected override void OnPaint(PaintEventArgs e) { }
        protected override void OnPaintBackground(PaintEventArgs e) { }

        public void SetText(string text)
        {
            _txt = text == null ? "" : text;
            int tw, th;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                StringFormat sf = new StringFormat(StringFormatFlags.NoWrap | StringFormatFlags.NoClip);
                SizeF s = g.MeasureString(_txt, _font, new PointF(0, 0), sf);
                sf.Dispose();
                tw = (int)Math.Ceiling(s.Width);
                th = (int)Math.Ceiling(s.Height);
            }
            int bw = tw + PADX * 2;
            if (bw < 30) bw = 30;
            int bh = th + PADY * 2;
            Size sz = new Size(bw + MARGIN * 2, bh + MARGIN * 2);
            if (Size != sz)
            {
                Size = sz;
                if (_buf != null) { _buf.Dispose(); _buf = null; }
            }
        }

        public void ShowNoActivate()
        {
            Visible = true;
            Render();
        }

        public void HideChip()
        {
            Visible = false;
        }

        // 以前这里会把气泡顶到所有窗口之上，导致 Dock 被别的窗口盖住时名字还飘在人家窗口上。
        // 现在气泡是 Dock 的 owned window，z 序天生跟着 Dock，这里不再需要任何置顶动作。
        private void RaiseTopMost() { }

        // 小圆角气泡：柔阴影 + 细描边 + 跟随系统深浅色，和右键菜单同一套语言
        private void Render()
        {
            if (!IsHandleCreated || Width <= 0 || Height <= 0) return;
            try
            {
                bool light = Theme.IsLight();
                if (_buf == null || _buf.Width != Width || _buf.Height != Height)
                {
                    if (_buf != null) _buf.Dispose();
                    _buf = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                }

                Graphics g = Graphics.FromImage(_buf);
                try
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                    Rectangle body = new Rectangle(MARGIN, MARGIN, Width - MARGIN * 2 - 1, Height - MARGIN * 2 - 1);
                    int rad = Math.Min(9, body.Height / 2);

                    for (int i = 6; i >= 1; i--)
                    {
                        Rectangle sh = body;
                        sh.Inflate(i, i);
                        sh.Offset(0, 1);
                        using (GraphicsPath p = Gfx.Round(sh, rad + i))
                        using (SolidBrush b = new SolidBrush(Color.FromArgb(light ? 14 : 22, 0, 0, 0)))
                            g.FillPath(b, p);
                    }

                    using (GraphicsPath p = Gfx.Round(body, rad))
                    {
                        Color fill = light ? Color.FromArgb(248, 252, 253, 255) : Color.FromArgb(240, 30, 32, 37);
                        Color rgb = light ? Color.FromArgb(252, 253, 255) : Color.FromArgb(30, 32, 37);
                        using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                        // 文字画在不透明底上再裁进圆角，避免分层画布上写 GDI 字出彩边
                        g.SetClip(p);
                        using (SolidBrush b2 = new SolidBrush(rgb)) g.FillPath(b2, p);
                        Color ink = light ? Color.FromArgb(32, 34, 38) : Color.FromArgb(238, 240, 245);
                        StringFormat sf = new StringFormat();
                        sf.Alignment = StringAlignment.Center;
                        sf.LineAlignment = StringAlignment.Center;
                        sf.FormatFlags = StringFormatFlags.NoWrap;
                        sf.Trimming = StringTrimming.EllipsisCharacter;
                        g.DrawString(_txt, _font, new SolidBrush(ink), body, sf);
                        sf.Dispose();
                        g.ResetClip();
                        using (Pen pen = new Pen(light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(30, 255, 255, 255)))
                            g.DrawPath(pen, p);
                    }
                }
                finally { g.Dispose(); }

                PushLayered();
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLEND { public byte Op, Flags, Alpha, Format; }

        [DllImport("user32.dll")]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref Point pos, ref Size size,
            IntPtr hdcSrc, ref Point src, int key, ref BLEND blend, int flags);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

        private void PushLayered()
        {
            if (_buf == null) return;
            IntPtr scr = GetDC(IntPtr.Zero);
            IntPtr mem = CreateCompatibleDC(scr);
            IntPtr hb = _buf.GetHbitmap(Color.FromArgb(0, 0, 0, 0));
            IntPtr old = SelectObject(mem, hb);

            Point pos = new Point(Left, Top);
            Size size = new Size(_buf.Width, _buf.Height);
            Point src = new Point(0, 0);
            BLEND bl = new BLEND();
            bl.Op = 0; bl.Flags = 0; bl.Alpha = 255; bl.Format = 1;
            UpdateLayeredWindow(Handle, scr, ref pos, ref size, mem, ref src, 0, ref bl, 2);

            SelectObject(mem, old);
            DeleteObject(hb);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, scr);
        }
    }

    // ---------------------------------------------------------------- 主体
    // ---------------------------------------------------------------- 系统任务栏开关
    // 把 Shell_TrayWnd 整条搬出屏幕外，并把可用工作区扩到全屏：这样贴底边的 Dock 才能
    // 真正落到屏幕最底，最大化窗口也不会在底部空出一条任务栏的高度。
    // 需要看托盘/输入法时由 Dock 临时召回（DockForm.OnTick 里的右下角热区）。
    internal static class TaskbarCtl
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumProc cb, IntPtr p);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr h, StringBuilder sb, int n);

        [StructLayout(LayoutKind.Sequential)]
        private struct APPBARDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uCallbackMessage;
            public uint uEdge;
            public RECT rc;
            public IntPtr lParam;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint SHAppBarMessage(uint msg, ref APPBARDATA data);

        private delegate bool EnumProc(IntPtr h, IntPtr p);

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        private const uint ABM_GETSTATE = 0x0004;
        private const uint ABM_SETSTATE = 0x000A;
        private const uint ABS_AUTOHIDE = 0x1;

        private static readonly List<IntPtr> _bar = new List<IntPtr>();
        private static readonly List<Rectangle> _rect = new List<Rectangle>();
        private static uint _appState = uint.MaxValue;   // 隐藏前任务栏的真实 AppBar 状态
        private static bool _appSaved;
        private static bool _hidden;
        private static int _graceUntil;

        public static bool Hidden { get { return _hidden; } }

        private static string StateFile
        {
            get
            {
                string dir = ".";
                try { dir = System.IO.Path.GetDirectoryName(Application.ExecutablePath); } catch { }
                return System.IO.Path.Combine(dir, "tbar_orig.txt");
            }
        }

        private static APPBARDATA Make(IntPtr h)
        {
            APPBARDATA d = new APPBARDATA();
            d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
            d.hWnd = h;
            return d;
        }

        private static uint GetState()
        {
            try
            {
                IntPtr h = FindWindow("Shell_TrayWnd", null);
                if (h == IntPtr.Zero) return uint.MaxValue;
                APPBARDATA d = Make(h);
                return SHAppBarMessage(ABM_GETSTATE, ref d);
            }
            catch { return uint.MaxValue; }
        }

        private static void SetState(uint s)
        {
            try
            {
                IntPtr h = FindWindow("Shell_TrayWnd", null);
                if (h == IntPtr.Zero) return;
                APPBARDATA d = Make(h);
                d.lParam = (IntPtr)(int)s;
                SHAppBarMessage(ABM_SETSTATE, ref d);
            }
            catch { }
        }

        private static void SaveState(uint s)
        {
            try { System.IO.File.WriteAllText(StateFile, s.ToString()); } catch { }
        }

        private static void DeleteState()
        {
            try { if (System.IO.File.Exists(StateFile)) System.IO.File.Delete(StateFile); } catch { }
        }

        // 上次被强杀留下的「自动隐藏 + 工作区全屏」善后：把 AppBar 状态改回原样
        public static void RepairLeftover()
        {
            try
            {
                string f = StateFile;
                if (!System.IO.File.Exists(f)) return;
                uint s;
                if (!uint.TryParse(System.IO.File.ReadAllText(f).Trim(), out s)) { DeleteState(); return; }
                SetState(s);
                _appState = s;
                _appSaved = false;
                IntPtr h = FindWindow("Shell_TrayWnd", null);
                if (h != IntPtr.Zero) ShowWindow(h, 5);
                DeleteState();
                Log.Write("taskbar leftover repaired appstate=" + s);
            }
            catch { }
        }

        // 找主任务栏和所有副屏任务栏，记下它们原来的位置
        public static bool Capture()
        {
            _bar.Clear(); _rect.Clear();
            IntPtr main = FindWindow("Shell_TrayWnd", null);
            if (main != IntPtr.Zero) Add(main);
            try
            {
                EnumWindows(delegate(IntPtr h, IntPtr p)
                {
                    StringBuilder sb = new StringBuilder(256);
                    GetClassName(h, sb, 256);
                    if (sb.ToString() == "Shell_SecondaryTrayWnd") Add(h);
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return _bar.Count > 0;
        }

        private static void Add(IntPtr h)
        {
            RECT r = new RECT();
            if (!GetWindowRect(h, out r)) return;
            int w = r.Right - r.Left, ch = r.Bottom - r.Top;
            if (w < 16 || ch < 8) return;          // 空壳/隐藏的任务栏不要
            _bar.Add(h);
            _rect.Add(new Rectangle(r.Left, r.Top, w, ch));
        }

        // 隐藏：光把窗口藏起来不够 —— 任务栏的 AppBar 仍然登记在屏幕底部，
        // 最大化窗口底下会空出一条。必须让它进入「自动隐藏」态，AppBar 才会把空间让出来，
        // 工作区才真的铺满全屏；然后再 SW_HIDE，让它连鼠标触边都不冒头。
        public static bool Hide()
        {
            try
            {
                // 已经在藏着的状态下再「藏」一次：只补一刀，别走 RepairLeftover ——
                // 那条路会把 AppBar 状态先还原、把任务栏弹出来闪一下，再抓句柄重藏。
                if (_hidden) { EnsureHidden(); return true; }

                RepairLeftover();            // 先清上次遗留，别把 auto-hide 误记成「原值」
                if (!Capture()) return false;

                if (!_appSaved)
                {
                    uint s = GetState();
                    if (s != uint.MaxValue)
                    {
                        _appState = s;
                        _appSaved = true;
                        SaveState(s);
                    }
                }
                if (_appSaved) SetState(_appState | ABS_AUTOHIDE);

                for (int i = 0; i < _bar.Count; i++)
                {
                    if (!IsWindow(_bar[i])) continue;
                    ShowWindow(_bar[i], 0);      // SW_HIDE
                }
                _hidden = true;
                _graceUntil = Environment.TickCount + 1500;
                Log.Write("taskbar hidden bars=" + _bar.Count + " appstate=" + _appState);
                return true;
            }
            catch (Exception ex) { Log.Write("taskbar hide err: " + ex.Message); return false; }
        }

        // 召回：临时露一下。保持「自动隐藏」态，所以不会动工作区（后台窗口不会抽一下），
        // 鼠标离开底边系统自己就缩回去。
        public static void Show()
        {
            try
            {
                for (int i = 0; i < _bar.Count && i < _rect.Count; i++)
                {
                    if (!IsWindow(_bar[i])) continue;
                    Rectangle r = _rect[i];
                    SetWindowPos(_bar[i], IntPtr.Zero, r.Left, r.Top, r.Width, r.Height,
                        SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                    ShowWindow(_bar[i], 5);      // SW_SHOW
                }
                _graceUntil = Environment.TickCount + 2000;
                Log.Write("taskbar shown");
            }
            catch { }
        }

        public static void Grace(int ms) { _graceUntil = Environment.TickCount + ms; }

        // 彻底还原：AppBar 状态改回原来的（工作区回到 1392），任务栏重新显示
        public static void Restore()
        {
            try
            {
                if (!_hidden && !_appSaved) return;
                if (_bar.Count == 0) Capture();          // 句柄丢了（explorer 重启过）就重新抓一遍
                for (int i = 0; i < _bar.Count && i < _rect.Count; i++)
                {
                    if (!IsWindow(_bar[i])) continue;
                    Rectangle r = _rect[i];
                    SetWindowPos(_bar[i], IntPtr.Zero, r.Left, r.Top, r.Width, r.Height,
                        SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                    ShowWindow(_bar[i], 5);
                }
                if (_appSaved)
                {
                    SetState(_appState);
                    _appSaved = false;
                    DeleteState();
                }
                else
                {
                    // 没记到原值（GetState 曾失败）：只把「自动隐藏」这一位摘掉，其余状态不动
                    uint cur = GetState();
                    if (cur != uint.MaxValue && (cur & ABS_AUTOHIDE) != 0) SetState(cur & ~ABS_AUTOHIDE);
                }
                _hidden = false;
                _graceUntil = 0;
                Log.Write("taskbar restored appstate=" + _appState);
            }
            catch { }
        }

        // 任务栏自己又冒出来了（子系统会周期性重绘），或者 explorer 重启过句柄失效
        public static void EnsureHidden()
        {
            if (!_hidden) return;
            if (Environment.TickCount < _graceUntil) return;   // 召回窗口内别把它打回去
            bool alive = false;
            for (int i = 0; i < _bar.Count; i++)
            {
                if (!IsWindow(_bar[i])) continue;
                alive = true;
                if (IsWindowVisible(_bar[i]))
                {
                    ShowWindow(_bar[i], 0);
                    Log.Write("taskbar re-hidden");
                }
            }
            if (!alive)
            {
                _hidden = false;
                Hide();      // 抓一遍新的句柄再藏
            }
        }

    }

    // ---------------------------------------------------------------- 启动台（Win 键替代品）
    // 任务栏藏起来之后系统开始菜单就弹不出来了，单按 Win 键改成弹这一层应用网格。
    internal class Launchpad : Form
    {
        private class App
        {
            public string Name;
            public string Path;
            public Image Icon;
            public Rectangle R;
        }

        private const int CELL_W = 104;
        private const int CELL_H = 106;
        private const int ICON_SZ = 48;
        private const int TOP = 128;
        private const int MARGIN_X = 60;

        private readonly List<App> _all = new List<App>();
        private readonly List<App> _list = new List<App>();
        private readonly Font _font = new Font("Microsoft YaHei UI", 9f);
        private readonly Font _titleFont = new Font("Microsoft YaHei UI", 26f, FontStyle.Bold);
        private readonly Font _hintFont = new Font("Microsoft YaHei UI", 10f);
        private string _buf = "";
        private int _sel = -1;
        private bool _loaded;
        private int _cols = 8;

        public Launchpad()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;
            BackColor = Color.FromArgb(20, 22, 26);
            Opacity = 0.93;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            MouseClick += delegate(object s, MouseEventArgs e) { HitTest(e.Location); };
            KeyDown += OnKeyDown;
            KeyPress += OnKeyPress;
        }

        public void Toggle()
        {
            if (Visible) HideMe();
            else OpenMe();
        }

        public void OpenMe()
        {
            Rectangle b = Screen.PrimaryScreen.Bounds;
            Bounds = b;
            _buf = "";
            _sel = -1;
            if (!_loaded) LoadApps();
            ApplyFilter();
            Visible = true;
            try { Activate(); } catch { }
            Invalidate();
            Log.Write("launchpad open apps=" + _all.Count);
        }

        public void HideMe()
        {
            if (!Visible) return;
            Visible = false;
            _buf = "";
            _sel = -1;
        }

        private void LoadApps()
        {
            _loaded = true;
            try
            {
                List<string> files = new List<string>();
                string[] roots = new string[]
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
                };
                foreach (string root in roots)
                {
                    if (string.IsNullOrEmpty(root)) continue;
                    string dir = Path.Combine(root, "Programs");
                    if (!Directory.Exists(dir)) continue;
                    try { files.AddRange(Directory.GetFiles(dir, "*.lnk", SearchOption.AllDirectories)); }
                    catch { }
                }
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string f in files)
                {
                    string nm = Path.GetFileNameWithoutExtension(f);
                    if (string.IsNullOrEmpty(nm)) continue;
                    if (nm.IndexOf("卸载", StringComparison.Ordinal) >= 0) continue;
                    if (nm.IndexOf("uninstall", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (!seen.Add(nm)) continue;
                    Image ic = null;
                    try { ic = IconLoader.Load(f, ICON_SZ); }
                    catch { }
                    App a = new App();
                    a.Name = nm; a.Path = f; a.Icon = ic;
                    _all.Add(a);
                }
                _all.Sort(delegate(App a, App b)
                {
                    return string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
                });
            }
            catch (Exception ex) { Log.Write("launchpad load err: " + ex.Message); }
        }

        private void ApplyFilter()
        {
            _list.Clear();
            string q = _buf.Trim();
            foreach (App a in _all)
            {
                if (q.Length == 0) { _list.Add(a); continue; }
                try
                {
                    if (a.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0) _list.Add(a);
                }
                catch { }
            }
            if (_sel >= _list.Count) _sel = _list.Count - 1;
            LayoutGrid();
        }

        private void LayoutGrid()
        {
            _cols = Math.Max(1, (Width - MARGIN_X * 2) / CELL_W);
            int rows = Math.Max(1, (Height - TOP - 40) / CELL_H);
            int cap = _cols * rows;
            for (int i = 0; i < _list.Count && i < cap; i++)
            {
                int c = i % _cols, r = i / _cols;
                int total = Math.Min(_list.Count, cap);
                int rowCount = Math.Min(_cols, total - r * _cols);
                int rowW = rowCount * CELL_W;
                int x0 = (Width - rowW) / 2;
                _list[i].R = new Rectangle(x0 + c * CELL_W, TOP + r * CELL_H, CELL_W, CELL_H);
            }
        }

        private void HitTest(Point p)
        {
            for (int i = 0; i < _list.Count; i++)
            {
                if (_list[i].R.Contains(p))
                {
                    Launch(_list[i]);
                    return;
                }
            }
            HideMe();      // 点空白就收
        }

        private void Launch(App a)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(a.Path);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch (Exception ex) { Log.Write("launchpad launch err: " + ex.Message); }
            HideMe();
        }

        private void MoveSel(int d)
        {
            if (_list.Count == 0) return;
            if (_sel < 0) { _sel = 0; Invalidate(); return; }
            int t = _sel + d;
            if (t < 0) t = 0;
            if (t >= _list.Count) t = _list.Count - 1;
            _sel = t;
            Invalidate();
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                if (_buf.Length > 0) { _buf = ""; _sel = -1; ApplyFilter(); Invalidate(); }
                else HideMe();
                return;
            }
            if (e.KeyCode == Keys.Back)
            {
                if (_buf.Length > 0) { _buf = _buf.Substring(0, _buf.Length - 1); ApplyFilter(); Invalidate(); }
                return;
            }
            if (e.KeyCode == Keys.Enter)
            {
                if (_sel >= 0 && _sel < _list.Count) Launch(_list[_sel]);
                return;
            }
            if (e.KeyCode == Keys.Left) { MoveSel(-1); return; }
            if (e.KeyCode == Keys.Right) { MoveSel(1); return; }
            if (e.KeyCode == Keys.Up) { MoveSel(-_cols); return; }
            if (e.KeyCode == Keys.Down) { MoveSel(_cols); return; }
        }

        private void OnKeyPress(object sender, KeyPressEventArgs e)
        {
            if (e.KeyChar < ' ') return;
            _buf += e.KeyChar;
            ApplyFilter();
            Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            try
            {
                g.Clear(Color.FromArgb(20, 22, 26));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                // 标题
                TextRenderer.DrawText(g, "启动台", _titleFont, new Point(MARGIN_X, 44),
                    Color.FromArgb(240, 244, 248), TextFormatFlags.NoPrefix);

                // 搜索串 / 提示
                string hint = _buf.Length > 0 ? "筛选：" + _buf : "开始输入可筛选 · Esc 关闭 · Enter 打开";
                TextRenderer.DrawText(g, hint, _hintFont, new Point(MARGIN_X + 130, 62),
                    Color.FromArgb(150, 200, 210, 220), TextFormatFlags.NoPrefix);

                int cap = Math.Max(1, (Width - MARGIN_X * 2) / CELL_W) * Math.Max(1, (Height - TOP - 40) / CELL_H);
                int shown = Math.Min(_list.Count, cap);
                int total = _list.Count;

                for (int i = 0; i < shown; i++)
                {
                    App a = _list[i];
                    Rectangle r = a.R;
                    if (r.Width <= 0) continue;

                    if (i == _sel)
                    {
                        Rectangle hl = new Rectangle(r.X + 6, r.Y + 2, CELL_W - 12, CELL_H - 8);
                        using (GraphicsPath p = Gfx.Round(hl, 12))
                        using (SolidBrush b = new SolidBrush(Color.FromArgb(56, 255, 255, 255)))
                            g.FillPath(b, p);
                    }

                    int ix = r.X + (CELL_W - ICON_SZ) / 2;
                    if (a.Icon != null) g.DrawImage(a.Icon, ix, r.Y + 8, ICON_SZ, ICON_SZ);

                    string t = a.Name;
                    if (t.Length > 9) t = t.Substring(0, 8) + "…";
                    TextRenderer.DrawText(g, t, _font,
                        new Rectangle(r.X + 2, r.Y + ICON_SZ + 14, CELL_W - 4, 20),
                        Color.FromArgb(225, 235, 240), TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
                }

                if (total > shown)
                {
                    string more = "还有 " + (total - shown) + " 项没显示，输入名字可缩小范围";
                    TextRenderer.DrawText(g, more, _hintFont,
                        new Point(MARGIN_X, Height - 34), Color.FromArgb(140, 190, 200, 210),
                        TextFormatFlags.NoPrefix);
                }
            }
            finally { }
        }
    }

    internal class DockForm : Form
    {
        private const int HANDLE_T = 10;   // 白条宽度（比原来粗一点，更好抓）
        private const int GAP_OUT = 14;    // 白条到屏幕边、以及白条到底卡的空隙（两处一样宽）
        private const int CARD_PAD = 10;   // 底卡在图标外侧留的边
        private int _gap = 6;              // 图标间距（设置里可调 0~24）
        private int _gapEff = 6;           // 实际排版用的间距：图标太多、面板塞不下时自动收窄
        private const int PAD = 10;        // 两端留白
        private const int MIN_LEN = 150;   // 最小长度
        private const int SNAP_DIST = 36;  // 靠近边缘多少像素以内才吸附
        private const int CENTER_SNAP_DIST = 110; // 离边的中点这么近就吸到正中
        private const float PUSH_PX = 5f;  // 悬停时邻居沿栏方向被推开的最大像素（macOS Dock 式的“让位”）

        private int _iconSize = 40;        // 图标尺寸（设置里可调：小/中/大/超大）
        private int _bgStyle = 1;          // 背景色：0=黑 1=白 2=跟随系统（都靠 alpha 做玻璃/透明）
        private int _barPct = 25;          // 白条长度：占面板长度的百分比
        private int _alphaPct = 30;        // 背景「透明度」：0=纯色实心，30=毛玻璃（默认），100=完全不显示背景
        private bool _macStyle;            // macOS 样式模板：无深色底卡，浅色毛玻璃 + 圆角外壳图标 + 倒影
        private Bitmap _glass;             // 毛玻璃底：从屏幕抓到的下层画面，缩小再放大得到的模糊版
        private long _glassAt;             // 上次抓毛玻璃的时刻（ms）
        private Size _glassSize;           // 抓取时的面板尺寸（变了要重抓）
        private Color _tintColor = Pal.Panel;

        private static readonly Color PanelColor = Pal.Panel;
        private static readonly Color BorderColor = Color.FromArgb(70, 255, 255, 255);
        private static readonly int[] IconSizes = new int[] { 32, 40, 48, 64 };
        private static readonly string[] IconSizeLabels = new string[] { "小", "中", "大", "超大" };

        private DockEdge _edge = DockEdge.Right;   // 吸附边 / 悬浮时的朝向
        private bool _floating;                    // 自由悬浮在屏幕任意位置
        private int _floatX, _floatY;
        private double _ratio = 0.5;
        private float _t = 0f;
        private float _targetT;              // 动画目标（0 收起 / 1 展开）
        private int _animStartMs;            // 本段动画的起始时刻
        private float _animFrom;             // 本段动画的起始进度
        private bool _wantShow;
        private bool _dragging;
        private bool _menuOpen;
        private bool _dragOver;
        private int _leaveMs;
        private int _hoverMs = 500;      // 白条出来后还要再停多少毫秒才展开（设置里可调，0 = 立刻）
        private int _hoverAcc;           // 这次已经在白条上停了多久
        private string _zMode = "auto";  // 窗口层级：auto=呼出置顶/收起归壁纸层，top=始终置顶，bottom=常驻普通窗口之下
        private string _hotkey = "Ctrl+Alt+D";  // 全局快捷键：全屏/置底时也能把快捷栏叫出来（空 = 不启用）
        private bool _hkOk;              // RegisterHotKey 是否注册成功（失败就退回轮询）
        private uint _hkMods, _hkVk;     // 当前热键的修饰键位与主键
        private bool _pinned;            // 热键叫出来的展开状态：鼠标离开一会儿才收
        private int _pinLeave;           // 已离开面板多久
        private bool _coverMax;          // 前台是一个铺满/最大化的窗口：这时候贴边只先出白条，防误触
        private int _stillMs;            // 光标已经静止多久：铺满窗口时要「停住不动」才算数
        private Point _lastPt;
        private const int COVER_HOLD = 260;   // 铺满窗口时：先在边上静止这么久才给白条

        // 白条有自己的一套显示/隐藏动画，和图标面板互不干扰
        private float _tb = 1f;
        private float _barTarget;
        private int _barAnimStartMs;
        private float _barAnimFrom;
        private bool _wantBar;
        private int _barLeaveMs;
        private int _statLast, _statN, _statSum;   // 动画帧间隔统计
        private double _statWorkSum; private int _statWorkN;
        private System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private DateTime _graceUntil = DateTime.MinValue;
        private bool _fsLoose = true;   // true=任何铺满屏幕的窗口（含最大化）都不呼出；false=只拦独占全屏
        private bool _wasWant = true;
        private bool _wasBar = true;
        private bool _needLower;
        private int _forceUntil;      // Ctrl+Alt+D 强制呼出的有效期
        private bool _fkDown;
        private Point _dragOffset;
        private bool _gateLogged;     // 「超出贴栏范围不换位」这句话只在每次拖出时记一行，避免刷日志

        // 连续放大（macOS Dock 手感）：_mag 是总强度 0~1，_magCoord 是光标在沿栏方向的坐标
        private float _mag;
        private float _magTarget;
        private float _magFrom;
        private int _magStart;
        private int _magCoord;
        private bool _locked;   // 锁定吸附位置：白条不能再拖动换边，图标仍可拖动排序

        private System.Windows.Forms.Timer _tick;
        private Thread _animThread;
        private volatile bool _animRun;
        private volatile bool _mmPending;
        private int _prevTickMs;
        private const int FRAME_MS = 10;                 // 动画帧间隔（≈100fps）
        private Rectangle _barRect;                     // 白条所在区域（自绘 + 右键命中）
        private int _barClickTick;                      // 上一次点白条的时刻，用来判定双击
        private bool _barPending;                       // 白条按下但还没开始拖（区分双击和拖动）
        private Point _barDownAt;
        private int _waCheckAt;                         // 上次检查工作区的时刻
        private Rectangle _bgRect;                      // 背景底卡：只包住图标那一排，白条在它外面
        private Bitmap _buf;                            // 分层窗口的离屏画布
        private Bitmap _gloss;                          // 底卡顶部高光（带抖动，消除灰度阶梯）
        private long _glossKey;
        private bool _passR;                            // 右键穿透到桌面中
        private int _passUntil;
        private System.Windows.Forms.Timer _passTimer;  // 穿透样式恢复（不能依赖帧循环）
        private string _desktopDir;
        private bool _fsLock;              // 全屏时锁定，不响应呼出
        private int _lastFsCheck;
        private string _itemsSig;          // items 目录指纹，外部增删时自动刷新
        private int _lastSigCheck;
        private System.Windows.Forms.Timer _pvTimer;   // 设置窗口实时预览的节流器
        private int _pvSize, _pvBg, _pvBar, _pvGap, _pvAlpha;
        private string _pvMonitor;
        private List<string> _pvPaths;
        private bool _pvOn;
        private readonly List<DockItem> _items = new List<DockItem>();
        private readonly ToolTip _tip = new ToolTip();
        private int _tipIdx = -1;
        private DockMenu _menu;

        private string _rootDir;
        private string _itemsDir;
        private string _iniPath;
        private Rectangle _workArea;
        private bool _autoUpdate = true;       // 启动时静默检查一次更新（默认开，只提示不下载）
        private RelInfo _updInfo;              // 最近一次检查结果，供设置窗和菜单用
        private string _monitor = "auto";      // 显示器：auto=跟随快捷栏所在屏，\\.\DISPLAYn=指定某块屏，all=所有屏拼成一整块后整体居中

        // 图标拖动排序状态
        private DockItem _pressItem;
        private bool _itemDrag;
        private DragGhost _ghost;
        private Point _pressPoint;
        private Point _grab;

        public DockForm()
        {
            _rootDir = Path.GetDirectoryName(Application.ExecutablePath);
            _itemsDir = Path.Combine(_rootDir, "items");
            _iniPath = Path.Combine(_rootDir, "dock.ini");
            _desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            if (string.IsNullOrEmpty(_desktopDir))
                _desktopDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            // 不置顶：只压在桌面/壁纸之上，普通窗口永远盖在它前面
            TopMost = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = PanelColor;
            Text = "MyDock";
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;

            AllowDrop = true;
            DragEnter += OnDockDragEnter;
            DragLeave += OnDockDragLeave;
            DragDrop += OnDockDragDrop;

            MouseDown += OnBarDown;
            MouseMove += OnBarMove;
            MouseUp += OnBarUp;

            BuildMenu();
            LoadSettings();
            ApplyHotkey();          // ini 读完了才知道用户设的是哪个快捷键
            if (!_hideTaskbar) TaskbarCtl.RepairLeftover();   // 上次被强杀留下的 auto-hide 善后
            NormalizeMonitor();
            UpdateWorkArea();
            ApplyLook();

            Reload();

            _t = 1f;
            _tb = 1f;
            _wantShow = true;
            _wantBar = true;
            _graceUntil = DateTime.Now.AddMilliseconds(2600);
            if (_hideTaskbar) TaskbarCtl.Hide();
            if (_clockOn) { _batteryLog = FindBatteryLog(); RefreshClock(); }
            UpdateWorkArea();
            ApplyPosition();

            // 启动后静默查一次更新：只写日志，发现新版时菜单里会出现入口，绝不阻塞启动
            if (_autoUpdate)
            {
                Thread th = new Thread(delegate()
                {
                    try
                    {
                        RelInfo ri = Upd.Check(8000);
                        _updInfo = ri;
                        if (!ri.Ok) Log.Write("update check 失败：" + ri.Error);
                        else Log.Write("update check local=" + Upd.Ver + " remote=" + ri.Ver + " newer=" + ri.Newer);
                    }
                    catch (Exception ex) { Log.Write("update check 异常：" + ex.Message); }
                });
                th.IsBackground = true;
                th.Start();
            }

            // 调试用：带 --settings 启动就直接打开设置窗口，方便截图验收
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--settings") > 0)
            {
                System.Windows.Forms.Timer t0 = new System.Windows.Forms.Timer();
                t0.Interval = 900;
                t0.Tick += delegate { t0.Stop(); t0.Dispose(); ShowSettings(); };
                t0.Start();
            }

            _tick = new System.Windows.Forms.Timer();
            _tick.Interval = FRAME_MS;
            _tick.Tick += OnTick;

            // 右键穿透只持续 260ms，必须有独立定时器负责恢复样式：
            // 帧循环只在动画期间投帧，靠它会永久卡在“鼠标透明”状态。
            _passTimer = new System.Windows.Forms.Timer();
            _passTimer.Interval = 30;
            _passTimer.Tick += delegate
            {
                if (!_passR) { _passTimer.Stop(); return; }
                if ((Environment.TickCount - _passUntil) >= 0)
                {
                    _passR = false;
                    ApplyPassStyle(false);
                    _passTimer.Stop();
                }
            };

            // WinForms 的 Timer 底层是 WM_TIMER，Windows 会把它的节拍并到 15.6ms，
            // 8ms 的设实际只能跑到 ~64fps，动画就一顿一顿；这台机器上多媒体定时器也不可用。
            // 所以用一条后台线程按 FRAME_MS 往窗口投消息，稳定跑到 ~150fps。
            _animRun = true;
            _animThread = new Thread(AnimLoop);
            _animThread.IsBackground = true;
            _animThread.Priority = ThreadPriority.AboveNormal;
            _animThread.Start();

            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        }

        private void AnimLoop()
        {
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            long next = 0;
            while (_animRun)
            {
                next += FRAME_MS;
                long now = sw.ElapsedMilliseconds;
                long wait = next - now;
                if (wait > 0) { try { Thread.Sleep((int)wait); } catch { } }
                else next = now;              // 落后太多就重新对齐，不追帧

                if (_mmPending) continue;     // 上一帧还没画完，跳过这帧
                _mmPending = true;
                try { PostMessage(Handle, WM_APP_TICK, IntPtr.Zero, IntPtr.Zero); }
                catch { _mmPending = false; }
            }
        }

        // ------------------------------------------------------------ 窗口样式
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW 不在 Alt+Tab 出现
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE 不抢焦点
                // WS_EX_LAYERED：整窗自己画成一张 32 位带 alpha 的图交给系统合成，
                // 图标边缘是真正的半透明（没有黑边/锯齿），淡入淡出也不会露杂色
                cp.ExStyle |= 0x00080000;
                return cp;
            }
        }

        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 0x0003;
        private const int WM_APP_TICK = 0x0400 + 11;

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr w, IntPtr l);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        // ---- z 序：按 EnumWindows 的 z 序（从最上层往下）找桌面/壁纸层
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr param);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr param);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        // ---- 分层窗口合成
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLEND { public byte Op, Flags, Alpha, Format; }

        [DllImport("user32.dll")]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref Point pos, ref Size size,
            IntPtr hdcSrc, ref Point src, int key, ref BLEND blend, int flags);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);

        // ---- 右键穿透
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr h, int idx);
        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr h, int idx, int val);
        [DllImport("user32.dll")]
        private static extern void mouse_event(uint flags, int dx, int dy, uint data, IntPtr extra);
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;

        private void AssertTopMost()
        {
            // 菜单/设置开着的时候不再动自己，否则会把它们盖住
            if (_menu != null && _menu.Visible) return;
            try
            {
                // 「始终置顶」：不找壁纸层，直接钉在最上层
                if (_zMode == "top")
                {
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    return;
                }

                // z 序：找到最上层的那块桌面/壁纸层（Progman / WorkerW），把自己插在它上面。
                // 这样快捷栏只浮在壁纸之上，任何普通窗口都在它前面——不会挡住别人的窗口。
                IntPtr anchor = IntPtr.Zero;
                EnumWindows(delegate(IntPtr h, IntPtr p)
                {
                    if (h == Handle || !IsWindowVisible(h)) return true;
                    if (WindowClass(h) == "Progman" || WindowClass(h) == "WorkerW")
                    {
                        anchor = h;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);

                if (anchor != IntPtr.Zero)
                    SetWindowPos(Handle, anchor, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            catch { }
        }

        /// <summary>升起时置顶：像 macOS Dock 一样浮在所有窗口之上，否则贴到屏幕底会被最大化窗口盖住。</summary>
        private void RaiseForShow()
        {
            if (_menu != null && _menu.Visible) return;
            try
            {
                // 「置底」：呼出也不抢到前面，始终待在普通窗口后面
                if (_zMode == "bottom")
                {
                    SetWindowPos(Handle, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    AssertTopMost();
                    return;
                }
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            catch { }
        }

        /// <summary>收起后降回壁纸层：不挡住任何窗口。「始终置顶」时不降。</summary>
        private void LowerWhenHidden()
        {
            if (_menu != null && _menu.Visible) return;
            try
            {
                if (_zMode == "top") { AssertTopMost(); return; }
                SetWindowPos(Handle, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                AssertTopMost();
            }
            catch { }
        }

        private static string WindowClass(IntPtr h)
        {
            StringBuilder sb = new StringBuilder(256);
            try { GetClassName(h, sb, sb.Capacity); }
            catch { }
            return sb.ToString();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_APP_TICK)
            {
                _mmPending = false;
                long w0 = _clock.ElapsedTicks;
                OnTick(null, EventArgs.Empty);
                _statWorkSum += (_clock.ElapsedTicks - w0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _statWorkN++;
                return;
            }
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID)
            {
                SummonByHotkey();
                return;
            }
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref m);
        }

        // ------------------------------------------------------------ 绘制（分层窗口，自己合成一张 ARGB 图）
        protected override void OnPaint(PaintEventArgs e)
        {
            // 分层窗口的画面全靠 UpdateLayeredWindow，这里不用画
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
        }

        // 生成一张带 Bayer 抖动的高光图：8bit alpha 渐变在深色半透明底上会出现“阶梯”，
        // 用有序抖动把每一级 alpha 打散，肉眼看就是连续过渡
        private Bitmap Gloss(int w, int h, int hi, bool horiz)
        {
            if (w < 1 || h < 1 || w > 4000 || h > 4000) return null;
            long key = ((long)w << 40) | ((long)h << 20) | ((long)hi << 2) | (horiz ? 1L : 0L);
            if (_gloss != null && _glossKey == key) return _gloss;
            if (_gloss != null) { _gloss.Dispose(); _gloss = null; }
            Bitmap b = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            System.Drawing.Imaging.BitmapData bd = b.LockBits(new Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            int stride = bd.Stride;
            byte[] px = new byte[stride * h];
            int[,] bay = new int[,] { { 0, 8, 2, 10 }, { 12, 4, 14, 6 }, { 3, 11, 1, 9 }, { 15, 7, 13, 5 } };
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    float t = horiz ? (w <= 1 ? 0f : x / (float)(w - 1)) : (h <= 1 ? 0f : y / (float)(h - 1));
                    double a = hi * (1.0 - t);
                    int ai = (int)a;
                    double frac = a - ai;
                    if (frac * 16.0 > bay[y & 3, x & 3]) ai++;
                    if (ai < 0) ai = 0;
                    if (ai > 255) ai = 255;
                    int o = row + x * 4;
                    px[o] = 255;
                    px[o + 1] = 255;
                    px[o + 2] = 255;
                    px[o + 3] = (byte)ai;
                }
            }
            System.Runtime.InteropServices.Marshal.Copy(px, 0, bd.Scan0, px.Length);
            b.UnlockBits(bd);
            _gloss = b;
            _glossKey = key;
            return b;
        }

        // ------------------------------------------------------------ 毛玻璃底：抓屏 + 缩小放大近似高斯模糊
        // 分层窗口（UpdateLayeredWindow）不支持 DWM 的 blur-behind，所以只能自己“拍”一张下层画面做模糊。
        // 只在 Dock 完全收起（整窗几乎全透明、GDI 截屏能透过它看到真实桌面）时抓，避免拍到自己的图标。
        private void RefreshGlass()
        {
            Rectangle br = _bgRect;
            if (br.Width < 8 || br.Height < 8) return;
            Rectangle scr = new Rectangle(Left + br.X, Top + br.Y, br.Width, br.Height);
            Rectangle sb = Screen.FromRectangle(scr).Bounds;
            Rectangle clip = Rectangle.Intersect(scr, sb);
            if (clip.Width < 8 || clip.Height < 8) return;
            int offX = clip.X - scr.X, offY = clip.Y - scr.Y;
            try
            {
                Bitmap shot = new Bitmap(clip.Width, clip.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(shot))
                    g.CopyFromScreen(clip.X, clip.Y, 0, 0, clip.Size, CopyPixelOperation.SourceCopy);

                // 缩到 1/16 再双三次放大回去，就是一片柔和的色块（近似高斯模糊）
                int sw = Math.Max(2, clip.Width / 16), sh = Math.Max(2, clip.Height / 16);
                Bitmap small = new Bitmap(sw, sh, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(shot, new Rectangle(0, 0, sw, sh), 0, 0, shot.Width, shot.Height, GraphicsUnit.Pixel);
                }
                shot.Dispose();

                Bitmap big = new Bitmap(clip.Width, clip.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(big))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.DrawImage(small, new Rectangle(0, 0, clip.Width, clip.Height), 0, 0, sw, sh, GraphicsUnit.Pixel);
                }
                small.Dispose();

                if (_glass != null) _glass.Dispose();
                _glass = new Bitmap(br.Width, br.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(_glass))
                    g.DrawImage(big, offX, offY);
                big.Dispose();
                _glassSize = new Size(br.Width, br.Height);
                _glassAt = Environment.TickCount;
            }
            catch { }
        }

        private void Render()
        {
            if (!IsHandleCreated || Width <= 0 || Height <= 0) return;
            try
            {
                if (_buf == null || _buf.Width != Width || _buf.Height != Height)
                {
                    if (_buf != null) _buf.Dispose();
                    _buf = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                }

                Graphics g = Graphics.FromImage(_buf);
                try
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;

                    float aPanel = Ease(_t);
                    float aBar = Ease(_tb);

                    // 面板底（无背景模式不画）：只包住图标那一排，白条独立待在它外面
                    if (aPanel > 0.01f && (_alphaPct < 100 || _macStyle))
                    {
                        Rectangle r = _bgRect;
                        if (r.Width < 4 || r.Height < 4) r = new Rectangle(0, 0, Width - 1, Height - 1);

                        if (_macStyle)
                        {
                            // ---- macOS 模板：浅色毛玻璃底板（模糊抓屏 + 半透明白 + 顶部高光 + 细白边）
                            int rad2 = Math.Min(IsVertical(_edge) ? 22 : 22, Math.Min(r.Width, r.Height) / 2);
                            using (GraphicsPath p = Gfx.Round(r, rad2))
                            {
                                Bitmap gl2 = _glass;
                                if (gl2 != null && gl2.Width > 2 && gl2.Height > 2)
                                {
                                    g.SetClip(p);
                                    using (ImageAttributes ia = new ImageAttributes())
                                    {
                                        ColorMatrix cmx = new ColorMatrix();
                                        cmx.Matrix33 = aPanel;
                                        ia.SetColorMatrix(cmx, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                                        g.DrawImage(gl2, new Rectangle(r.X, r.Y, r.Width, r.Height),
                                                    0, 0, gl2.Width, gl2.Height, GraphicsUnit.Pixel, ia);
                                    }
                                    g.ResetClip();
                                }

                                // 奶白叠加：mac 的底板是“很实的磨砂白”。设置里的透明度滑块范围是 50~100，
                                // 这里映射成 92%（最实）→ 52%（最透），拖起来每一档都看得出来
                                int ap = _alphaPct;
                                if (ap < 0) ap = 0;
                                if (ap > 100) ap = 100;
                                float op = 0.92f - (ap - 50) / 50f * 0.40f;
                                if (op > 0.94f) op = 0.94f;
                                if (op < 0.50f) op = 0.50f;
                                int wat = (int)Math.Round(aPanel * 255.0 * op);
                                if (wat < 0) wat = 0;
                                if (wat > 255) wat = 255;
                                using (SolidBrush b = new SolidBrush(Color.FromArgb(wat, 255, 254, 252)))
                                    g.FillPath(b, p);

                                int hi2 = (int)Math.Round(aPanel * 46);
                                if (hi2 > 0)
                                {
                                    Bitmap gl = Gloss(Math.Max(1, r.Width), Math.Max(1, r.Height), hi2, IsVertical(_edge));
                                    if (gl != null)
                                    {
                                        g.SetClip(p);
                                        g.DrawImageUnscaled(gl, r.X, r.Y);
                                        g.ResetClip();
                                    }
                                }

                                int ba2 = (int)Math.Round(aPanel * 120);
                                if (ba2 > 0)
                                {
                                    using (Pen pen = new Pen(Color.FromArgb(ba2, 255, 255, 255)))
                                        g.DrawPath(pen, p);
                                }
                            }
                        }
                        else
                        using (GraphicsPath p = Gfx.Round(r, 13))
                        {
                            {
                                // 背景色 + 透明度（只作用在底卡上；半透明时带一点顶部高光，像玻璃）
                                int alpha = (int)Math.Round(aPanel * (100 - _alphaPct) * 255.0 / 100.0);
                                if (alpha < 0) alpha = 0;
                                if (alpha > 255) alpha = 255;
                                Color pc = PanelFill();
                                using (SolidBrush b = new SolidBrush(Color.FromArgb(alpha, pc.R, pc.G, pc.B)))
                                    g.FillPath(b, p);

                                // 玻璃高光只属于“半透明”状态：0% 纯色时完全没有渐变，
                                // 越透明高光越强，到 100%（不显示背景）自然收掉
                                int hi = 0;
                                if (_alphaPct > 0)
                                {
                                    int k = Math.Min(_alphaPct, 45) * 100 / 45;   // 45% 及以上满强度
                                    hi = (int)Math.Round(aPanel * (100 - _alphaPct) * 62.0 / 100.0 * k / 100.0);
                                    if (_bgStyle == 0) hi = (int)Math.Round(hi * 0.45);   // 深色底上白高光要更克制
                                }
                                if (hi > 0)
                                {
                                    Bitmap gl = Gloss(Math.Max(1, r.Width), Math.Max(1, r.Height), hi, IsVertical(_edge));
                                    if (gl != null)
                                    {
                                        g.SetClip(p);
                                        g.DrawImageUnscaled(gl, r.X, r.Y);
                                        g.ResetClip();
                                    }
                                }

                                // 描边：纯色状态不要白边，深色底更淡，避免出现“灰白轮廓”
                                float bf = _bgStyle == 0 ? 0.10f : 0.26f;
                                int ba = (int)(alpha * bf * (0.35f + 0.65f * Math.Min(_alphaPct, 100) / 100f));
                                if (ba > 0)
                                {
                                    using (Pen pen = new Pen(Color.FromArgb(ba, 255, 255, 255)))
                                        g.DrawPath(pen, p);
                                }
                            }
                        }
                    }

                    // 白条（胶囊）
                    if (aBar > 0.01f && _barRect.Width > 0 && _barRect.Height > 0)
                    {
                        Rectangle box = _barRect;
                        int rad = Math.Min(box.Width, box.Height) / 2;
                        if (rad < 1) rad = 1;
                        using (GraphicsPath p = new GraphicsPath())
                        {
                            p.AddArc(box.X, box.Y, rad * 2, rad * 2, 180, 90);
                            p.AddArc(box.Right - rad * 2, box.Y, rad * 2, rad * 2, 270, 90);
                            p.AddArc(box.Right - rad * 2, box.Bottom - rad * 2, rad * 2, rad * 2, 0, 90);
                            p.AddArc(box.X, box.Bottom - rad * 2, rad * 2, rad * 2, 90, 90);
                            p.CloseFigure();
                            using (SolidBrush b = new SolidBrush(Color.FromArgb((int)Math.Round(aBar * 255), Pal.Bar)))
                                g.FillPath(b, p);
                        }
                    }

                    // 图标：macOS Dock 式的连续放大。光标换算成“第几颗”的浮点坐标，
                    // 每颗的放大/推开量都是光标位置的距离函数——所以从一颗滑到下一颗是
                    // 连续过渡的，不会像逐颗切换那样一顿一顿。
                    if (aPanel > 0.01f && _items.Count > 0)
                    {
                        bool vert = IsVertical(_edge);
                        int n = _items.Count;
                        float[] ks = new float[n];
                        float[] sh = new float[n];
                        float[] ord = new float[n];
                        const float ZOOM = DockItem.HOVER_ZOOM;

                        int step = _iconSize + _gapEff;
                        if (step < 1) step = 1;
                        Rectangle r0 = _items[0].R;
                        int baseC = vert ? (r0.Y + r0.Height / 2) : (r0.X + r0.Width / 2);
                        float cc = (_magCoord - baseC) / (float)step;   // 0 = 第一颗中心

                        for (int i = 0; i < n; i++)
                        {
                            float d = i - cc;
                            float ad = Math.Abs(d);
                            float w = (float)Math.Exp(-(ad * ad) / 0.85f);   // 高斯的“圆顶”，连续无跳变
                            ks[i] = 1f + ZOOM * _mag * w;

                            // 推开量：正侧往正方向推、负侧往负方向推，离得越近推得越多
                            float push = (float)Math.Exp(-((ad - 1f) * (ad - 1f)) / 1.0f);
                            sh[i] = PUSH_PX * _mag * push * (d > 0f ? 1f : -1f);
                            ord[i] = ks[i];
                        }

                        // 大的后画（压在邻居之上）
                        for (int pass = 0; pass < 2; pass++)
                        {
                            for (int i = 0; i < n; i++)
                            {
                                // 正在拖的那颗不在这里画：它由 DragGhost 跟着鼠标显示
                                if (_itemDrag && _pressItem != null && _items[i] == _pressItem) continue;
                                bool big = ord[i] > 1.08f;
                                if ((pass == 0) == big) continue;
                                _items[i].Paint(g, _iconSize, aPanel, ks[i], sh[i], vert, _macStyle);
                            }
                        }
                    }

                    // 右侧时间 + 外设电量
                    if (ClockVisible() && _clockRect.Width > 0)
                        DrawClock(g, aPanel);
                }
                finally { g.Dispose(); }

                PushLayered();
            }
            catch (Exception ex) { Log.Write("render err: " + ex.GetType().Name + " " + ex.Message); }
        }

        private void PushLayered()
        {
            if (_buf == null) return;
            IntPtr scr = GetDC(IntPtr.Zero);
            IntPtr mem = CreateCompatibleDC(scr);
            IntPtr hb = _buf.GetHbitmap(Color.FromArgb(0, 0, 0, 0));
            IntPtr old = SelectObject(mem, hb);

            Point pos = new Point(Left, Top);
            Size size = new Size(_buf.Width, _buf.Height);
            Point src = new Point(0, 0);
            BLEND bl = new BLEND();
            bl.Op = 0;      // AC_SRC_OVER
            bl.Flags = 0;
            bl.Alpha = 255; // 整体不透明度交给渲染里的「背景透明度」，这里保持 1.0
            bl.Format = 1;  // AC_SRC_ALPHA：像素自带 alpha
            UpdateLayeredWindow(Handle, scr, ref pos, ref size, mem, ref src, 0, ref bl, 2);

            SelectObject(mem, old);
            DeleteObject(hb);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, scr);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width <= 0 || Height <= 0) return;
            Render();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Log.Write("shown size=" + Size + " loc=" + Location + " free=" + _floating + " edge=" + _edge);
            SyncAutoStartPath();
            // MyDock.exe /settings —— 直接弹设置窗口（方便调试和单独调参数）
            try
            {
                foreach (string a in Environment.GetCommandLineArgs())
                {
                    if (string.Equals(a, "/settings", StringComparison.OrdinalIgnoreCase))
                    {
                        System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                        t.Interval = 200;
                        t.Tick += delegate { t.Stop(); t.Dispose(); ShowSettings(); };
                        t.Start();
                        break;
                    }
                }
            }
            catch { }
        }

        // ------------------------------------------------------------ 菜单
        private void BuildMenu()
        {
            // 菜单是自绘的分层窗口（DockForm 是 NoActivate 的，系统菜单点不动）
            _menu = new DockMenu();
            _menu.Dismissed += delegate
            {
                _menuOpen = false;
                _leaveMs = 0;
                _barLeaveMs = 0;
                _wantBar = true;
            };
        }

        private List<DockMenu.Entry> MenuEntries()
        {
            List<DockMenu.Entry> list = new List<DockMenu.Entry>();
            // 只留两条：设置 + 退出。刷新图标 / 打开文件夹 / 开机自启 / 立即收起 都不在菜单里了
            if (_updInfo != null && _updInfo.Ok && _updInfo.Newer)
                list.Add(new DockMenu.Entry { Text = "发现新版本 v" + _updInfo.Ver + " · 打开更新", Act = delegate { ShowSettings(); } });
            list.Add(new DockMenu.Entry { Text = "桌面", Act = delegate { OpenDesktopFolder(); } });
            list.Add(new DockMenu.Entry { Text = _locked ? "解锁位置" : "锁定位置", Act = delegate
            {
                _locked = !_locked;
                SaveSettings();
                Log.Write("lock=" + _locked);
            } });
            list.Add(new DockMenu.Entry { Text = "隐藏系统任务栏：" + (_hideTaskbar ? "开" : "关"), Act = delegate { ToggleHideTaskbar(); } });
            list.Add(new DockMenu.Entry { Text = "常驻显示：" + (_noHide ? "开" : "关"), Act = delegate { ToggleNoHide(); } });
            list.Add(new DockMenu.Entry { Text = "设置…", Act = delegate { ShowSettings(); } });
            list.Add(new DockMenu.Entry { Text = "退出", Act = delegate { Close(); } });
            return list;
        }

        // ------------------------------------------------------------ 顶部/底部入口
        // 右键菜单「桌面」：打开系统真正的桌面文件夹（不是 items 目录）
        private void OpenDesktopFolder()
        {
            try
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrEmpty(dir)) dir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                if (!string.IsNullOrEmpty(dir)) Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch { }
        }

        private void OpenDesktop()
        {
            try { Process.Start("explorer.exe", "\"" + _desktopDir + "\""); }
            catch { }
        }

        // 菜单里两条一键开关：隐藏系统任务栏 / 取消自动隐藏
        private void ToggleHideTaskbar()
        {
            _hideTaskbar = !_hideTaskbar;
            try
            {
                if (_hideTaskbar) TaskbarCtl.Hide();
                else TaskbarCtl.Restore();      // 取消隐藏必须走 Restore（还原 AppBar 状态），Show 只是临时召回
            }
            catch { }
            UpdateWorkArea();
            SaveSettings();
            ApplyLayout(null);
            Log.Write("hidetaskbar=" + _hideTaskbar);
        }

        private void ToggleNoHide()
        {
            _noHide = !_noHide;
            SaveSettings();
            Log.Write("nohide=" + _noHide);
        }

        // 白条长度上限 = 图标那一排的总长占面板长度的百分比：
        // 白条最宽也就和图标排一样长，图标越多/越大，上限越高，设置里的滑条跟着变。
        private static int MaxBarPct(int count, int icon, int gap)
        {
            int slots = count < 1 ? 1 : count;
            int content = slots * (icon + gap) - gap;
            int slack = (int)Math.Ceiling(icon * (DockItem.HOVER_ZOOM * 1.08f) / 2f) + (int)PUSH_PX + 6;
            int len = content + (PAD + slack) * 2;   // 面板长度，和 PanelSizeFor 同一套算法
            if (len < MIN_LEN) len = MIN_LEN;
            int pct = (int)Math.Round(100.0 * content / len);
            if (pct > 100) pct = 100;
            if (pct < 10) pct = 10;
            return pct;
        }

        private SettingsForm _settings;   // 非模态：设置窗开着的时候，快捷栏照样能点、能用
        private bool _quitting;            // 正在退出：设置窗跟着关，但不再提交/回滚

        private void ShowSettings()
        {
            // 已经开着就把窗口提到前面，别再开第二个
            if (_settings != null)
            {
                try { _settings.Activate(); } catch { }
                return;
            }

            bool oldMenu = _menuOpen;
            _menuOpen = true;
            int oldSize = _iconSize, oldBg = _bgStyle, oldBar = _barPct, oldGap = _gap, oldAlpha = _alphaPct;
            bool oldHide = _hideTaskbar, oldNoHide = _noHide, oldMaxHk = _maxHotkey;
            int oldHover = _hoverMs;
            string oldZ = _zMode;
            string oldKey = _hotkey;
            bool pending = false;
            string oldMon = _monitor;
            double oldRatio = _ratio;
            string oldDesk = _desktopDir;
            try
            {
                SettingsForm f = new SettingsForm(_desktopDir, _itemsDir, _iconSize, _bgStyle, _barPct, _gap, CollectItemFiles(), IsAutoStart(),
                        delegate(int count, int icon, int gap) { return MaxBarPct(count, icon, gap); }, _alphaPct, _hideTaskbar, _noHide, _monitor, _autoUpdate, _updInfo,
                        _hoverMs, _zMode, _hotkey, _maxHotkey);
                _settings = f;
                f.Changed += delegate { QueuePreview(f); };

                // 把「当前设置窗里的值」落成正式配置：确定和「应用」共用这一段
                Action commit = delegate
                {
                    _iconSize = f.IconSize;
                    _bgStyle = f.BgStyle;
                    _macStyle = false;
                    _barPct = f.BarPct;
                    _alphaPct = f.AlphaPct;
                    _gap = f.Gap;
                    _desktopDir = f.DesktopDir;
                    _hideTaskbar = f.HideTaskbar;
                    _noHide = f.NoHide;
                    _maxHotkey = f.MaxHotkey;
                    _hoverMs = f.HoverMs;
                    _zMode = f.ZMode;
                    string newKey = f.Hotkey;
                    if (!string.Equals(newKey, _hotkey, StringComparison.OrdinalIgnoreCase))
                    {
                        _hotkey = newKey;
                        ApplyHotkey();
                    }
                    string newMon = f.Monitor;
                    if (newMon != _monitor) { _monitor = newMon; _ratio = 0.5; }   // 换屏后重新居中
                    NormalizeMonitor();
                    _autoUpdate = f.AutoUpdate;
                    pending = f.UpdatePending;
                    try
                    {
                        if (_hideTaskbar && !TaskbarCtl.Hidden) TaskbarCtl.Hide();
                        else if (!_hideTaskbar && TaskbarCtl.Hidden) TaskbarCtl.Restore();
                    }
                    catch { }
                    UpdateWorkArea();
                    if (f.AutoStart != IsAutoStart()) SetAutoStart(f.AutoStart);
                    CommitItems(f.ItemPaths);
                    SaveSettings();
                    ApplyLook();
                    Reload();
                };

                // 「应用」：保存并立刻生效，窗口继续开着；应用过的值顺势成为「取消」的新基线
                f.ApplyNow += delegate
                {
                    commit();
                    oldSize = _iconSize; oldBg = _bgStyle; oldBar = _barPct; oldGap = _gap; oldAlpha = _alphaPct;
                    oldHide = _hideTaskbar; oldNoHide = _noHide; oldMaxHk = _maxHotkey; oldHover = _hoverMs; oldZ = _zMode;
                    oldKey = _hotkey; oldMon = _monitor; oldRatio = _ratio; oldDesk = _desktopDir;
                    Log.Write("settings apply");
                };

                // 关窗统一走这里：确定 = 提交，其余（取消 / × / Esc）= 回滚
                f.FormClosed += delegate
                {
                    if (_quitting) { _settings = null; try { f.Dispose(); } catch { } return; }
                    bool ok;
                    try { ok = (f.DialogResult == DialogResult.OK); }
                    catch { ok = false; }
                    if (ok) commit();
                    else
                    {
                        _iconSize = oldSize;
                        _bgStyle = oldBg;
                        _macStyle = false;
                        _barPct = oldBar;
                        _alphaPct = oldAlpha;
                        _gap = oldGap;
                        _desktopDir = oldDesk;
                        _hideTaskbar = oldHide;
                        _noHide = oldNoHide;
                        _maxHotkey = oldMaxHk;
                        _hoverMs = oldHover;
                        _zMode = oldZ;
                        _hotkey = oldKey;
                        _monitor = oldMon;
                        _ratio = oldRatio;
                        try
                        {
                            if (_hideTaskbar && !TaskbarCtl.Hidden) TaskbarCtl.Hide();
                            else if (!_hideTaskbar && TaskbarCtl.Hidden) TaskbarCtl.Restore();
                        }
                        catch { }
                        UpdateWorkArea();
                        ApplyLook();
                        Reload();
                    }

                    _pvOn = false;
                    if (_pvTimer != null) _pvTimer.Stop();
                    _settings = null;
                    _menuOpen = oldMenu;
                    _t = 1f;
                    _wantShow = true;
                    _leaveMs = 0; _barLeaveMs = 0; _wantBar = true;
                    ApplyPosition();
                    // 平时 Dock 不是常驻置顶：只有升起时才浮到最上层，收起要降回壁纸层
                    if (_wantShow) RaiseForShow(); else LowerWhenHidden();
                    try { f.Dispose(); } catch { }

                    // 新版本已下载好并交给替换脚本：正常退出（Dispose 里会把系统任务栏放回来），
                    // 由脚本等本进程结束后改名替换并重新拉起
                    if (pending)
                    {
                        Log.Write("update: 退出进程，交给替换脚本");
                        Close();
                    }
                };

                // 设置窗开着期间自己先不置顶，不然顶在最上面会把设置窗压住；关掉后恢复
                TopMost = false;
                // 用 Show()（非模态）而不是 ShowDialog()：模态会把快捷栏变成「不可用窗口」，
                // 点它就只剩一声「叮」，整条栏看着像卡死了
                f.Show();
                try { f.Activate(); } catch { }
            }
            catch (Exception ex)
            {
                Log.Write("settings err: " + ex);
                _settings = null;
                _menuOpen = oldMenu;
            }
        }

        // ------------------------------------------------------------ 设置窗口的实时预览
        private bool _pvPending;
        private void QueuePreview(SettingsForm f)
        {
            _pvOn = true;
            _pvSize = f.IconSize;
            _pvBg = f.BgStyle;
            _pvBar = f.BarPct;
            _pvAlpha = f.AlphaPct;
            _pvGap = f.Gap;
            _pvMonitor = f.Monitor;
            _pvPaths = new List<string>(f.ItemPaths);
            _pvPending = true;
            if (_pvTimer == null)
            {
                _pvTimer = new System.Windows.Forms.Timer();
                _pvTimer.Interval = 60;   // 节流而不是防抖：一直拖也一直刷，不等松手
                _pvTimer.Tick += delegate
                {
                    _pvTimer.Stop();
                    if (!_pvPending) return;
                    _pvPending = false;
                    ApplyPreview();
                };
            }
            if (!_pvTimer.Enabled) _pvTimer.Start();
        }

        private void ApplyPreview()
        {
            if (!_pvOn || _pvPaths == null) return;
            bool rebuild = (_pvSize != _iconSize) || (_pvPaths.Count != _items.Count);
            if (!rebuild)
            {
                for (int i = 0; i < _pvPaths.Count; i++)
                {
                    if (!string.Equals(_items[i].TargetPath, _pvPaths[i], StringComparison.OrdinalIgnoreCase))
                    {
                        rebuild = true;
                        break;
                    }
                }
            }
            _iconSize = _pvSize;
            _bgStyle = _pvBg;
            _macStyle = false;
            _barPct = _pvBar;
            _alphaPct = _pvAlpha;
            _gap = _pvGap;
            // 换显示器：立刻搬过去并重新居中（自由悬浮模式下坐标是绝对的，不受影响）
            if (!_floating && _pvMonitor != null && _pvMonitor != _monitor)
            {
                _monitor = _pvMonitor;
                _ratio = 0.5;
                NormalizeMonitor();
                UpdateWorkArea();
            }
            if (rebuild) BuildItemsFrom(_pvPaths);
            ApplyLook();
            ApplyLayout(null);
            ApplyPosition();
        }

        // 把设置窗口里的目标清单落盘：缺的建快捷方式，多的删掉，再写顺序
        private void CommitItems(List<string> sources)
        {
            try { if (!Directory.Exists(_itemsDir)) Directory.CreateDirectory(_itemsDir); }
            catch { }

            List<string> names = new List<string>();
            foreach (string src in sources)
            {
                if (!File.Exists(src) && !Directory.Exists(src)) continue;
                string name = Path.GetFileName(src);
                string noExt = Path.GetFileNameWithoutExtension(name);
                string lnk = Path.Combine(_itemsDir, noExt + ".lnk");
                string plain = Path.Combine(_itemsDir, name);

                bool exists = File.Exists(lnk) || File.Exists(plain) || Directory.Exists(plain);
                if (!exists)
                {
                    try
                    {
                        string ext = Path.GetExtension(name).ToLowerInvariant();
                        if (ext == ".lnk" || ext == ".url") File.Copy(src, plain, true);
                        else Shortcut.Create(src, lnk);
                    }
                    catch { }
                }
                if (File.Exists(lnk)) names.Add(Path.GetFileName(lnk));
                else if (File.Exists(plain)) names.Add(Path.GetFileName(plain));
                else if (Directory.Exists(plain)) names.Add(Path.GetFileName(plain));
            }

            // 删掉已经不在名单里的旧项目
            List<string> keep = new List<string>();
            foreach (string n in names) keep.Add(n);
            try
            {
                foreach (string f in Directory.GetFiles(_itemsDir))
                {
                    string n = Path.GetFileName(f);
                    if (string.Equals(n, "order.txt", StringComparison.OrdinalIgnoreCase)) continue;
                    bool inList = false;
                    foreach (string k in keep)
                    {
                        if (string.Equals(k, n, StringComparison.OrdinalIgnoreCase)) { inList = true; break; }
                    }
                    if (!inList) { try { File.Delete(f); } catch { } }
                }
                foreach (string d in Directory.GetDirectories(_itemsDir))
                {
                    string n = Path.GetFileName(d);
                    bool inList = false;
                    foreach (string k in keep)
                    {
                        if (string.Equals(k, n, StringComparison.OrdinalIgnoreCase)) { inList = true; break; }
                    }
                    if (!inList) { try { Directory.Delete(d, true); } catch { } }
                }
            }
            catch { }

            try { File.WriteAllLines(Path.Combine(_itemsDir, "order.txt"), names.ToArray()); }
            catch { }
        }

        // ------------------------------------------------------------ 外观（背景 / 白条 / 图标大小）
        // 图标尺寸现在是滑条：32（原「小」）～100，中间连续可调
        private static int SnapIconSize(int v)
        {
            if (v < 32) return 32;
            if (v > 100) return 100;
            return v;
        }

        private Color ItemBg()
        {
            return Pal.Panel;
        }

        // 背景颜色：黑 / 白 / 跟随系统
        private Color PanelFill()
        {
            if (_bgStyle == 0) return Color.FromArgb(18, 18, 22);
            if (_bgStyle == 1) return Color.FromArgb(250, 250, 253);
            return Pal.Panel;
        }

        // 在快捷栏往里挪一点的位置抓一小块屏幕，取平均色当背景色
        private void SampleTintColor()
        {
            try
            {
                Rectangle b = Bounds;
                if (b.Width < 10 || b.Height < 10) return;
                Rectangle r;
                if (IsVertical(_edge))
                {
                    int x = (_edge == DockEdge.Left) ? b.Right + 24 : b.Left - 84;
                    r = new Rectangle(x, b.Top + b.Height / 2 - 140, 60, 280);
                }
                else
                {
                    int y = (_edge == DockEdge.Top) ? b.Bottom + 24 : b.Top - 84;
                    r = new Rectangle(b.Left + b.Width / 2 - 140, y, 280, 60);
                }
                Rectangle wa = _workArea;
                r.Intersect(wa);
                if (r.Width < 4 || r.Height < 4) return;

                using (Bitmap t = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(t))
                        g.CopyFromScreen(r.Left, r.Top, 0, 0, new Size(r.Width, r.Height));
                    long sr = 0, sg = 0, sb = 0, n = 0;
                    for (int y = 0; y < t.Height; y += 6)
                    {
                        for (int x = 0; x < t.Width; x += 6)
                        {
                            Color c = t.GetPixel(x, y);
                            sr += c.R; sg += c.G; sb += c.B; n++;
                        }
                    }
                    if (n == 0) return;
                    _tintColor = Color.FromArgb((int)(sr / n), (int)(sg / n), (int)(sb / n));
                }
            }
            catch { }
        }

        private void ApplyLook()
        {
            BackColor = PanelFill();
            // 分层窗口不需要透明键：画面自己带 alpha，背景模式在 Render 里画
            try { TransparencyKey = Color.Empty; }
            catch { }
            try { Opacity = 1.0; }
            catch { }
            Render();
        }

        // ------------------------------------------------------------ 设置
        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(_iniPath))
                {
                    // 首次启动（没有 dock.ini）：停靠屏幕底边居中 + 常驻显示。
                    // 这是没有托盘图标的纯前台程序，默认自动隐藏会让刚下载的人以为"根本没启动"。
                    _edge = DockEdge.Bottom;
                    _ratio = 0.5;
                    _noHide = true;
                    Log.Write("config 缺失：使用首次启动默认（底部居中 + 常驻显示）");
                    return;
                }
                foreach (string line in File.ReadAllLines(_iniPath))
                {
                    string s = line.Trim();
                    if (s.Length == 0 || s.StartsWith("#")) continue;
                    int eq = s.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = s.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = s.Substring(eq + 1).Trim();
                    if (k == "edge")
                    {
                        if (string.Equals(v, "free", StringComparison.OrdinalIgnoreCase)) _floating = true;
                        else
                        {
                            DockEdge tmp;
                            if (Enum.TryParse<DockEdge>(v, true, out tmp) && tmp != DockEdge.None)
                            {
                                _edge = tmp;
                                _floating = false;
                            }
                        }
                    }
                    else if (k == "ratio")
                    {
                        double d;
                        if (double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d))
                            _ratio = Math.Min(1.0, Math.Max(0.0, d));
                    }
                    else if (k == "x")
                    {
                        int n;
                        if (int.TryParse(v, out n)) _floatX = n;
                    }
                    else if (k == "y")
                    {
                        int n;
                        if (int.TryParse(v, out n)) _floatY = n;
                    }
                    else if (k == "icon")
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 20 && n <= 100) _iconSize = SnapIconSize(n);
                    }
                    else if (k == "bgstyle")
                    {
                        int n;
                        // 0=黑 1=白 2=跟随系统 3=macOS
                        if (int.TryParse(v, out n)) { if (n > 3) n = 3; if (n < 0) n = 0; _bgStyle = n; }
                    }
                    else if (k == "bg")
                    {
                        // 旧配置：0=深色面板 1=半透明 2=无背景 → 折成「黑 / 白 / 跟随系统 + 透明度」
                        int n;
                        if (int.TryParse(v, out n))
                        {
                            if (n == 2) { _bgStyle = 1; _alphaPct = 100; }
                            else if (n == 1) _bgStyle = 1;
                            else _bgStyle = 2;
                        }
                    }
                    else if (k == "gap")
                    {
                        int n;
                        if (int.TryParse(v, out n) && n >= 0 && n <= 40) _gap = n;
                    }
                    else if (k == "desktop")
                    {
                        if (v.Length > 2 && Directory.Exists(v)) _desktopDir = v;
                    }
                    else if (k == "bar")
                    {                        int n;
                        if (int.TryParse(v, out n))
                        {
                            if (n > 100) n = 100;      // 旧配置里的像素值统一收到 100%
                            if (n == 0) n = 100;       // 旧配置里 0 = 全长
                            if (n < 5) n = 5;
                            _barPct = n;
                        }
                    }
                    else if (k == "lock")
                    {
                        _locked = v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (k == "alpha")
                    {
                        int n;
                        if (int.TryParse(v, out n))
                        {
                            if (n < 0) n = 0;
                            if (n > 100) n = 100;
                            _alphaPct = n;
                        }
                    }
                    else if (k == "monitor")
                    {
                        // auto（跟随所在屏） / all（所有屏整体居中） / \\.\DISPLAYn（固定某块屏）
                        if (string.Equals(v, "auto", StringComparison.OrdinalIgnoreCase)) _monitor = "auto";
                        else if (string.Equals(v, "all", StringComparison.OrdinalIgnoreCase)) _monitor = "all";
                        else if (v.Length > 0) _monitor = v;
                    }
                    else if (k == "hidetaskbar") _hideTaskbar = (v == "1");
                    else if (k == "nohide") _noHide = (v == "1");
                    else if (k == "maxhk") _maxHotkey = (v == "1");
                    else if (k == "hover")
                    {
                        int n;
                        if (int.TryParse(v, out n))
                        {
                            if (n < 0) n = 0;
                            if (n > 3000) n = 3000;
                            _hoverMs = n;
                        }
                    }
                    else if (k == "zmode")
                    {
                        // auto（呼出置顶、收起归壁纸层） / top（始终置顶） / bottom（始终在普通窗口之下）
                        if (string.Equals(v, "top", StringComparison.OrdinalIgnoreCase)) _zMode = "top";
                        else if (string.Equals(v, "bottom", StringComparison.OrdinalIgnoreCase)) _zMode = "bottom";
                        else _zMode = "auto";
                    }
                    else if (k == "hotkey") _hotkey = v.Trim();
                    else if (k == "update") _autoUpdate = (v == "1");
                    else if (k == "clock") _clockOn = (v == "1");
                    else if (k == "style") _macStyle = false;   // iOS/macOS 模板已删，旧键直接忽略
                    else if (k == "lpad") _lpadOn = (v == "1");
                    else if (k == "fs") _fsLoose = (v == "1");
                }
            }
            catch { }
            if (_edge == DockEdge.None) _edge = DockEdge.Bottom;

            // iOS / macOS 那套模板已删（改天重做）：老配置里遗留的 bgstyle=3、style=mac
            // 一律回落到「白色」经典模板，不再有任何毛玻璃浮板 / 圆角外壳 / 倒影
            if (_bgStyle < 0 || _bgStyle > 2) _bgStyle = 1;
            _macStyle = false;
        }

        private void SaveSettings()
        {
            try
            {
                File.WriteAllText(_iniPath,
                    "# MyDock 配置：edge=Left/Top/Right/Bottom，或 free(自由悬浮)  ratio=沿边位置0~1  x/y=悬浮坐标\r\n" +
                    "# monitor=auto(跟随快捷栏所在屏) / all(所有屏拼成一块整体居中) / \\\\.\\DISPLAYn(固定某块屏)\r\n" +
                    "edge=" + (_floating ? "Free" : _edge.ToString()) + "\r\n" +
                    "ratio=" + _ratio.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "\r\n" +
                    "monitor=" + _monitor + "\r\n" +
                    "x=" + _floatX + "\r\n" +
                    "y=" + _floatY + "\r\n" +
                    "icon=" + _iconSize + "\r\n" +
                    "gap=" + _gap + "\r\n" +
                    "bgstyle=" + _bgStyle + "\r\n" +
                    "bar=" + _barPct + "\r\n" +
                    "alpha=" + _alphaPct + "\r\n" +
                    "hidetaskbar=" + (_hideTaskbar ? 1 : 0) + "\r\n" +
                    "nohide=" + (_noHide ? 1 : 0) + "\r\n" +
                    "maxhk=" + (_maxHotkey ? 1 : 0) + "\r\n" +
                    "hover=" + _hoverMs + "\r\n" +
                    "zmode=" + _zMode + "\r\n" +
                    "hotkey=" + (_hotkey == null ? "" : _hotkey) + "\r\n" +
                    "update=" + (_autoUpdate ? 1 : 0) + "\r\n" +
                    "clock=" + (_clockOn ? 1 : 0) + "\r\n" +
                    "style=" + (_macStyle ? "mac" : "classic") + "\r\n" +
                    "lpad=" + (_lpadOn ? 1 : 0) + "\r\n" +
                    "fs=" + (_fsLoose ? 1 : 0) + "\r\n" +
                    "lock=" + (_locked ? 1 : 0) + "\r\n" +
                    "desktop=" + _desktopDir + "\r\n");
            }
            catch { }
        }

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunName = "MyDock";

        private bool IsAutoStart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, false))
                {
                    if (k == null) return false;
                    object v = k.GetValue(RunName);
                    return v != null && v.ToString().Length > 0;
                }
            }
            catch { return false; }
        }

        private void SetAutoStart(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) { Log.Write("autostart 失败：Run 键打不开（无写权限）"); return; }
                    if (on)
                    {
                        string v = "\"" + Application.ExecutablePath + "\"";
                        k.SetValue(RunName, v);
                        Log.Write("autostart 已写入 " + v);
                        EnsureStartupApproved();
                    }
                    else
                    {
                        k.DeleteValue(RunName, false);
                        Log.Write("autostart 已删除");
                    }
                }
            }
            catch (Exception ex) { Log.Write("autostart 异常：" + ex.GetType().Name + " " + ex.Message); }
        }

        // Windows 会把"这个启动项是否被用户禁用"单独记在 StartupApproved\Run 里。
        // 只要那里留了一条禁用记录，Run 键写得再对，开机也不会执行——这是"勾了却没启动"最隐蔽的原因。
        private void EnsureStartupApproved()
        {
            try
            {
                const string saPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(saPath, true))
                {
                    if (k == null) return;                       // 没这个键＝系统默认启用
                    object v = k.GetValue(RunName);
                    if (v == null) return;                       // 没记录＝默认启用
                    byte[] b = v as byte[];
                    if (b == null || b.Length < 12) return;
                    if (b[0] != 0x02 && b[0] != 0x03)            // 不是"已启用"
                    {
                        b[0] = 0x02; b[1] = 0x00; b[2] = 0x00; b[3] = 0x00;
                        k.SetValue(RunName, b, RegistryValueKind.Binary);
                        Log.Write("autostart 启动项曾被禁用，已重新置为启用");
                    }
                }
            }
            catch { }
        }

        // 每次启动对齐一次 Run 键：程序换了位置（复制到桌面/改名/更新覆盖到别的目录）时，
        // 旧的 Run 值会指向不存在的文件，导致"勾了自启动却没起来"
        private void SyncAutoStartPath()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    object v = k.GetValue(RunName);
                    if (v == null) return;                       // 没开自启动，不去动它
                    string want = "\"" + Application.ExecutablePath + "\"";
                    string old = v.ToString().Trim().Trim('"');
                    if (v.ToString() != want && !string.Equals(old, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                    {
                        // 只有旧目标已经不在了才改（真换了位置/删了文件）。旧文件还在＝那是用户的
                        // 正式副本在跑，这个新副本（比如刚下载到下载目录的）不许把自启动抢过去。
                        if (System.IO.File.Exists(old))
                        {
                            Log.Write("autostart 指向另一个副本，未改动 " + old);
                        }
                        else
                        {
                            k.SetValue(RunName, want);
                            Log.Write("autostart 路径已修正 " + v + " -> " + want);
                        }
                    }
                }
                EnsureStartupApproved();
            }
            catch { }
        }

        // ------------------------------------------------------------ 加载图标
        private void Reload()
        {
            int t0 = Environment.TickCount;
            try { if (!Directory.Exists(_itemsDir)) Directory.CreateDirectory(_itemsDir); }
            catch { }
            BuildItemsFrom(CollectItemFiles());
            ApplyLayout(null);
            UpdateWorkArea();
            ApplyPosition();
            _itemsSig = ItemsSig();
            Log.Write("reload n=" + _items.Count + " ms=" + (Environment.TickCount - t0));
        }

        // 按 items 目录 + order.txt 得出“当前应该在栏里”的文件列表
        private List<string> CollectItemFiles()
        {
            List<string> files = new List<string>();
            try
            {
                if (!Directory.Exists(_itemsDir)) Directory.CreateDirectory(_itemsDir);
                files.AddRange(Directory.GetFiles(_itemsDir));
                files.AddRange(Directory.GetDirectories(_itemsDir));
            }
            catch { }

            List<string> order = ReadOrder();
            List<string> picked = new List<string>();
            foreach (string name in order)
            {
                foreach (string f in files)
                {
                    if (string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase) && !picked.Contains(f))
                    {
                        picked.Add(f);
                        break;
                    }
                }
            }
            files.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string f in files)
            {
                string fn = Path.GetFileName(f);
                if (string.Equals(fn, "order.txt", StringComparison.OrdinalIgnoreCase)) continue;
                if (!picked.Contains(f)) picked.Add(f);
            }
            return picked;
        }

        // 用给定文件列表重建面板上的图标（正式加载与设置窗口的实时预览共用）
        private void BuildItemsFrom(List<string> files)
        {
            foreach (DockItem it in _items) it.Dispose();
            _items.Clear();
            DiscCache.Prune(DockItem.BakeSize(_iconSize), _macStyle);      // 换过图标尺寸/皮肤后，旧尺寸的缓存没用了

            int n = files.Count;
            DockItem[] arr = new DockItem[n];
            int[] tLoad = new int[n];
            int[] tBake = new int[n];
            bool[] missing = new bool[n];

            // 图标读取和圆盘烘焙都放在线程池里并行做：一个 64px 图标要读 shell 图标 + 4×4 超采样烘焙，
            // 30 个以上就是一秒多的串行阻塞，界面这段时间完全不响应
            System.Threading.Tasks.Parallel.For(0, n, delegate(int i)
            {
                string f = files[i];
                if (!File.Exists(f) && !Directory.Exists(f)) return;

                int t0 = Environment.TickCount;
                // 源图直接按 shell 的原生大图（256）取，交给烘焙那一步一次性重采样到圆盘尺寸；
                // 中间多插一道「先缩到某个中间尺寸」只会又糊一层
                int bake = DockItem.BakeSize(_iconSize);
                Image img = IconLoader.Load(f, Math.Max(256, bake * 2));
                tLoad[i] = Environment.TickCount - t0;
                if (img == null) { missing[i] = true; return; }

                int t1 = Environment.TickCount;
                string key = DiscCache.Key(f, bake, _macStyle);
                Bitmap disc = DiscCache.GetOrAdd(key, delegate
                {
                    return _macStyle ? DockItem.MakeMacTile(img, bake)
                                     : DockItem.MakeDisc(img, DockItem.TintOf(img), bake);
                });
                tBake[i] = Environment.TickCount - t1;

                arr[i] = new DockItem(f, null, _iconSize, _macStyle, disc);
                img.Dispose();          // 圆盘已经烘好，源图用完就放掉
            });

            int tLoadSum = 0, tBakeSum = 0;
            for (int i = 0; i < n; i++)
            {
                tLoadSum += tLoad[i];
                tBakeSum += tBake[i];
                if (arr[i] != null) _items.Add(arr[i]);
                if (missing[i]) Log.Write("icon null: " + Path.GetFileName(files[i]));
            }
            if (_items.Count > 8) Log.Write("build n=" + _items.Count + " icon=" + tLoadSum + "ms bake=" + tBakeSum + "ms");
        }

        private string ItemsSig()
        {
            try
            {
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                string[] fs = Directory.GetFiles(_itemsDir);
                Array.Sort(fs, StringComparer.OrdinalIgnoreCase);
                foreach (string f in fs)
                {
                    if (string.Equals(Path.GetFileName(f), "order.txt", StringComparison.OrdinalIgnoreCase)) continue;
                    sb.Append(Path.GetFileName(f)).Append('|');
                    sb.Append(new FileInfo(f).LastWriteTimeUtc.Ticks);
                    sb.Append(';');
                }
                string[] ds = Directory.GetDirectories(_itemsDir);
                Array.Sort(ds, StringComparer.OrdinalIgnoreCase);
                foreach (string d in ds) sb.Append(Path.GetFileName(d)).Append("\\;");
                return sb.ToString();
            }
            catch { return null; }
        }

        private List<string> ReadOrder()
        {
            List<string> order = new List<string>();
            string orderPath = Path.Combine(_itemsDir, "order.txt");
            try
            {
                if (File.Exists(orderPath))
                {
                    foreach (string line in File.ReadAllLines(orderPath))
                    {
                        string s = line.Trim();
                        if (s.Length > 0 && !s.StartsWith("#")) order.Add(s);
                    }
                }
            }
            catch { }
            return order;
        }

        private void SaveOrder()
        {
            try
            {
                List<string> lines = new List<string>();
                foreach (DockItem it in _items) lines.Add(Path.GetFileName(it.TargetPath));
                File.WriteAllLines(Path.Combine(_itemsDir, "order.txt"), lines.ToArray());
            }
            catch { }
        }

        // ------------------------------------------------------------ 布局
        private bool IsVertical(DockEdge e)
        {
            return e == DockEdge.Left || e == DockEdge.Right;
        }

        private Size PanelSizeFor(DockEdge e)
        {
            // 厚度方向从“贴边”往外排：边缘留 GAP_OUT → 白条 → GAP_OUT → 图标 → 放大余量
            int zoomRoom = (int)Math.Ceiling(_iconSize * (DockItem.HOVER_ZOOM * 1.08f) / 2f) + (int)PUSH_PX + 2;
            // macOS 模板：图标下方要给倒影留出一条位置（按悬停放大后的尺寸算，免得放大时倒影被窗口裁掉）
            int refl = _macStyle ? (int)Math.Round(_iconSize * (1f + DockItem.HOVER_ZOOM) * DockItem.REFLECT_H) + 4 : 0;
            int padCard2 = _macStyle ? 14 : CARD_PAD;
            int thick = GAP_OUT + HANDLE_T + GAP_OUT + padCard2 + refl + _iconSize + zoomRoom;
            int slots = _items.Count < 1 ? 1 : _items.Count;

            // 长度方向留出“悬停放大 + 回弹 + 邻居推开”的余量，否则最外侧那颗放大时会被窗口裁掉
            int slack = (int)Math.Ceiling(_iconSize * (DockItem.HOVER_ZOOM * 1.08f) / 2f) + (int)PUSH_PX + 6;
            int fixedPart = (PAD + slack) * 2;
            int clockW = ClockVisible() ? ClockWidth() : 0;

            // 图标太多时面板会撑出屏幕（2560 宽塞 30 颗 64px 就要 2580px）：
            // 先自动收图标间距，实在塞不下再交给下面钳住长度。
            int gapEff = _gap;
            int avail = IsVertical(e) ? _workArea.Height : _workArea.Width;
            if (avail > 200 && slots > 1)
            {
                int need = slots * _iconSize + (slots - 1) * gapEff;
                if (clockW > 0) need += gapEff + clockW;
                if (fixedPart + need > avail)
                {
                    int room = avail - fixedPart - slots * _iconSize - (clockW > 0 ? clockW : 0);
                    int g = room / Math.Max(1, slots - (clockW > 0 ? 0 : 1));
                    if (g < 0) g = 0;
                    if (g > _gap) g = _gap;
                    gapEff = g;
                }
            }
            _gapEff = gapEff;

            int content = slots * (_iconSize + gapEff) - gapEff;
            if (clockW > 0) content += gapEff + clockW;
            int len = content + fixedPart;
            if (avail > 200 && len > avail) len = avail;      // 间距已经归零还塞不下：面板钳在可用长度内
            if (len < MIN_LEN) len = MIN_LEN;
            return IsVertical(e) ? new Size(thick, len) : new Size(len, thick);
        }
        // 滑入距离：以“白条所在的位置”为界，收起时图标排正压在白条上，
        // 展开时从白条那条线滑出来（再叠加 alpha 淡入淡出），不再从屏幕边框外整块推进来
        private int SlideOffset(Size s)
        {
            if (_floating) return 0;
            float vis = Math.Max(Ease(_t), Ease(_tb));
            if (vis > 1f) vis = 1f;
            int dist = GAP_OUT + HANDLE_T;   // 图标排到白条起点的距离
            return (int)Math.Round((1f - vis) * dist);
        }

        private void OffsetByEdge(ref Rectangle r, int d)
        {
            if (d <= 0) return;
            if (_edge == DockEdge.Left) r.X -= d;
            else if (_edge == DockEdge.Right) r.X += d;
            else if (_edge == DockEdge.Top) r.Y -= d;
            else r.Y += d;
        }

        // 面板尺寸固定，动画期间只改透明度 + 沿法线方向的滑动偏移
        private void ApplyLayout(DockItem skip)
        {
            Size s = PanelSizeFor(_edge);
            Rectangle eb = ExpandedBounds();
            int slide = SlideOffset(s);
            OffsetByEdge(ref eb, slide);
            if (!_dragging && Bounds != eb) Bounds = eb;
            LayoutRects(s.Width, s.Height, skip);
            Render();
        }

        // 每帧更新位置（滑动）+ 重画透明图
        private void ApplyFrame()
        {
            if (!_dragging && !_itemDrag)
            {
                Size s = PanelSizeFor(_edge);
                Rectangle eb = ExpandedBounds();
                int slide = SlideOffset(s);
                OffsetByEdge(ref eb, slide);
                if (Bounds != eb) Bounds = eb;
            }
            Render();
        }

        private void LayoutRects(int w, int h, DockItem skip)
        {
            bool vert = IsVertical(_edge);

            int total = vert ? h : w;
            int slots = _items.Count;
            int iconContent = slots * (_iconSize + _gapEff) - _gapEff;
            if (iconContent < 24) iconContent = 24;
            int clockW = ClockVisible() ? ClockWidth() : 0;
            int content = iconContent + (clockW > 0 ? _gapEff + clockW : 0);

            // 白条长度 = 面板长度的百分比；上限永远压在“最外那颗图标的边缘”上，不会伸出去
            int barLen = (int)Math.Round(total * _barPct / 100.0);
            int maxLen = Math.Max(24, total - 20);
            if (maxLen > content) maxLen = content;
            if (barLen > maxLen) barLen = maxLen;
            if (barLen < 24) barLen = 24;
            int barStart = (total - barLen) / 2;

            if (vert)
            {
                // 白条离屏幕边 GAP_OUT，和它到图标的间距一样
                int hx = (_edge == DockEdge.Right) ? w - GAP_OUT - HANDLE_T : GAP_OUT;
                if (hx < 0) hx = 0;
                _barRect = new Rectangle(hx, barStart, HANDLE_T, barLen);
            }
            else
            {
                int hy = (_edge == DockEdge.Top) ? GAP_OUT : h - GAP_OUT - HANDLE_T;
                if (hy < 0) hy = 0;
                _barRect = new Rectangle(barStart, hy, barLen, HANDLE_T);
            }

            int start = (total - content) / 2;
            // 图标排离边的距离：边 → GAP_OUT → 白条 → GAP_OUT → 底卡边 → CARD_PAD →（macOS 倒影区）→ 图标
            int reflH = _macStyle ? (int)Math.Round(_iconSize * (1f + DockItem.HOVER_ZOOM) * DockItem.REFLECT_H) + 4 : 0;
            int padCard = _macStyle ? 14 : CARD_PAD;
            int iconOff = GAP_OUT + HANDLE_T + GAP_OUT + padCard + reflH;

            for (int i = 0; i < slots; i++)
            {
                DockItem it = _items[i];
                if (it == skip) continue;

                Rectangle r;
                if (vert)
                {
                    int x = (_edge == DockEdge.Right)
                        ? w - iconOff - _iconSize
                        : iconOff;
                    r = new Rectangle(x, start + i * (_iconSize + _gapEff), _iconSize, _iconSize);
                }
                else
                {
                    int y = (_edge == DockEdge.Top)
                        ? iconOff
                        : h - iconOff - _iconSize;
                    r = new Rectangle(start + i * (_iconSize + _gapEff), y, _iconSize, _iconSize);
                }
                it.R = r;
            }

            // 右侧常驻时间/电量：占住图标排之后那一块，竖排栏不放
            if (clockW > 0)
            {
                int cy = (_edge == DockEdge.Top) ? iconOff : h - iconOff - _iconSize;
                _clockRect = new Rectangle(start + iconContent + _gapEff, cy, clockW, _iconSize);
            }
            else _clockRect = Rectangle.Empty;

            // 背景底卡：只包住图标那一排（两端各留 CARD_PAD），白条独立待在它外面，
            // 白条到底卡的缝隙 = 白条到屏幕边的缝隙（都是 GAP_OUT）
            int bp = padCard;
            if (vert)
            {
                int x0 = (_edge == DockEdge.Right) ? w - iconOff - _iconSize : iconOff;
                _bgRect = new Rectangle(x0 - bp, start - bp, _iconSize + bp * 2, content + bp * 2);
            }
            else
            {
                int y0 = (_edge == DockEdge.Top) ? iconOff : h - iconOff - _iconSize;
                // 底卡只包到“静止时倒影可见的那一截”，不然下方会空出一条奶白（放大时倒影略微溢出底板，正是 mac 的样子）
                int reflVisible = _macStyle ? (int)Math.Round(_iconSize * DockItem.REFLECT_H) : 0;
                _bgRect = new Rectangle(start - bp, y0 - bp, content + bp * 2, _iconSize + reflVisible + bp * 2);
            }
            if (_bgRect.X < 0) _bgRect.X = 0;
            if (_bgRect.Y < 0) _bgRect.Y = 0;
            if (_bgRect.Right > w - 1) _bgRect.Width = w - 1 - _bgRect.X;
            if (_bgRect.Bottom > h - 1) _bgRect.Height = h - 1 - _bgRect.Y;
        }


        private Rectangle ExpandedBounds()
        {
            Size s = PanelSizeFor(_edge);
            if (_floating)
            {
                Rectangle fa = _workArea;
                int fx = Math.Max(fa.Left, Math.Min(fa.Right - s.Width, _floatX));
                int fy = Math.Max(fa.Top, Math.Min(fa.Bottom - s.Height, _floatY));
                return new Rectangle(fx, fy, s.Width, s.Height);
            }
            Rectangle wa = _workArea;
            int x, y;
            if (_edge == DockEdge.Left)
            {
                x = wa.Left;
                y = wa.Top + (int)Math.Round((wa.Height - s.Height) * _ratio);
            }
            else if (_edge == DockEdge.Right)
            {
                x = wa.Right - s.Width;
                y = wa.Top + (int)Math.Round((wa.Height - s.Height) * _ratio);
            }
            else if (_edge == DockEdge.Top)
            {
                x = wa.Left + (int)Math.Round((wa.Width - s.Width) * _ratio);
                y = wa.Top;
            }
            else
            {
                x = wa.Left + (int)Math.Round((wa.Width - s.Width) * _ratio);
                y = wa.Bottom - s.Height;
            }
            return new Rectangle(x, y, s.Width, s.Height);
        }

        private static float Ease(float t)
        {
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;
            return t * t * (3f - 2f * t);
        }

        // 放大用“轻微回弹”的缓动（末段略微超过 1 再落回），手感更接近 macOS Dock：
        // 起始有力、收尾带回弹，而不是匀速涨上去。峰值约 1.05，靠 10px 边距兜住。
        private static float EaseBack(float t)
        {
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;
            const float s = 1.15f;
            float u = t - 1f;
            return 1f + (s + 1f) * u * u * u + s * u * u;
        }

        private void ApplyPosition()
        {
            ApplyLayout(null);
        }

        // ------------------------------------------------------------ 全屏锁定
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")]
        private static extern int GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);
        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int state);
        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);

        // 前台是不是一个「铺满屏幕 / 最大化的窗口」。
        // 跟全屏锁定不是一回事：这里只管防误触——有窗口占着屏幕时，贴边先只出白条，
        // 必须把鼠标移到白条上停够时间才展开图标排，免得想点窗口边缘的内容时被弹出来。
        private bool IsCoveringWindow()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == Handle) return false;

                int pid = 0;
                GetWindowThreadProcessId(fg, out pid);
                if (pid == Process.GetCurrentProcess().Id) return false;

                string cls = WindowClass(fg);
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" ||
                    cls == "Shell_SecondaryTrayWnd") return false;

                if (IsZoomed(fg)) return true;      // 系统级的「最大化」最准，带任务栏也算

                RECT r = new RECT();
                if (!GetWindowRect(fg, out r)) return false;
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                if (w < 300 || h < 300) return false;

                Screen sc = Screen.FromPoint(new Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2));
                Rectangle b = sc.Bounds;
                // 宽度几乎铺满、面积也已占八成：当成「窗口占满屏幕」（无边框全屏、贴边最大化都算）
                return w >= b.Width * 0.94 && (double)w * h >= (double)b.Width * b.Height * 0.80;
            }
            catch { return false; }
        }

        private bool IsFullscreenAppActive()
        {
            // 系统自己认为「正在跑全屏应用 / 演示模式」时最准，游戏和全屏视频都吃这一条
            try
            {
                int q;
                if (SHQueryUserNotificationState(out q) == 0 && (q == 2 || q == 3 || q == 4))
                    return true;
            }
            catch { }
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == Handle) return false;

                int pid = 0;
                GetWindowThreadProcessId(fg, out pid);
                if (pid == Process.GetCurrentProcess().Id) return false;

                System.Text.StringBuilder sb = new System.Text.StringBuilder(160);
                GetClassName(fg, sb, 160);
                string cls = sb.ToString();
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" ||
                    cls == "Shell_SecondaryTrayWnd" || cls == "TaskManagerWindow") return false;

                RECT r = new RECT();
                if (!GetWindowRect(fg, out r)) return false;

                Rectangle wr = new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                if (wr.Width < 300 || wr.Height < 300) return false;

                Screen sc = Screen.FromPoint(new Point(wr.X + wr.Width / 2, wr.Y + wr.Height / 2));
                Rectangle b = sc.Bounds;
                // 前提是整块屏幕都被它盖住
                if (wr.Left > b.Left || wr.Top > b.Top || wr.Right < b.Right || wr.Bottom < b.Bottom)
                    return false;
                // Win11 最大化窗口会往四周各外扩 8px 边框：fs=1 的话「铺满就算」，fs=0 只认真全屏
                int tol = _fsLoose ? 12 : 2;
                return (b.Left - wr.Left) <= tol && (b.Top - wr.Top) <= tol &&
                       (wr.Right - b.Right) <= tol && (wr.Bottom - b.Bottom) <= tol;
            }
            catch { return false; }
        }

        // 把 "Ctrl+Alt+D" 拆成 RegisterHotKey 用的修饰键位和虚拟键码
        private static bool ParseHotkey(string s, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrEmpty(s)) return false;
            string[] parts = s.Split('+');
            foreach (string raw in parts)
            {
                string p = raw.Trim();
                if (p.Length == 0) continue;
                if (string.Equals(p, "Ctrl", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p, "Control", StringComparison.OrdinalIgnoreCase)) mods |= 0x0002;
                else if (string.Equals(p, "Alt", StringComparison.OrdinalIgnoreCase)) mods |= 0x0001;
                else if (string.Equals(p, "Shift", StringComparison.OrdinalIgnoreCase)) mods |= 0x0004;
                else if (string.Equals(p, "Win", StringComparison.OrdinalIgnoreCase)) mods |= 0x0008;
                else vk = VkOf(p);
            }
            return vk != 0;
        }

        private static uint VkOf(string p)
        {
            if (p.Length == 1)
            {
                char c = char.ToUpperInvariant(p[0]);
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) return (uint)c;
            }
            try
            {
                Keys k;
                if (Enum.TryParse<Keys>(p, true, out k) && k != Keys.None) return (uint)k;
            }
            catch { }
            return 0;
        }

        // 注册（或重注册）热键。注册失败也不影响功能：PollForceHotkey 会用 GetAsyncKeyState 轮询兜底
        private void ApplyHotkey()
        {
            uint m = 0, k = 0;
            bool want = ParseHotkey(_hotkey, out m, out k);
            try { if (Handle != IntPtr.Zero) UnregisterHotKey(Handle, HOTKEY_ID); } catch { }
            _hkOk = false;
            _hkMods = m; _hkVk = k;
            if (want && Handle != IntPtr.Zero)
            {
                try { _hkOk = RegisterHotKey(Handle, HOTKEY_ID, m | 0x4000, k); }
                catch { _hkOk = false; }
            }
            Log.Write("hotkey=" + (_hotkey == null ? "" : _hotkey) + " ok=" + _hkOk);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyHotkey();
        }

        // 快捷键叫出来：无视全屏锁定直接展开，并且置顶（置底档也先浮上来，不然按了等于没按）
        private void SummonByHotkey()
        {
            try
            {
                if (_wantShow && _t > 0.9f)
                {
                    // 已经展开了：再按一次收起
                    _pinned = false; _pinLeave = 0;
                    _wantShow = false; _wantBar = false;
                    Log.Write("hotkey collapse");
                    return;
                }
                _pinned = true;
                _pinLeave = 0;
                _hoverAcc = _hoverMs;      // 立刻展开，不再等悬停延迟
                _wantShow = true;
                _wantBar = true;
                _leaveMs = 0; _barLeaveMs = 0;
                _forceUntil = Environment.TickCount + 8000;
                _lastFsCheck = 0;
                if (!Visible) Visible = true;
                RaiseForShow();
                Log.Write("hotkey summon");
            }
            catch { }
        }

        // 全屏时唯一的逃生口：Ctrl+Alt+D 把栏临时叫出来 8 秒（够点设置、关功能）
        private void PollForceHotkey()
        {
            try
            {
                if (_hkVk == 0) return;       // 没设快捷键
                bool ck = (GetAsyncKeyState(0x11) & 0x8000) != 0;   // Ctrl
                bool ak = (GetAsyncKeyState(0x12) & 0x8000) != 0;   // Alt
                bool sk = (GetAsyncKeyState(0x10) & 0x8000) != 0;   // Shift
                bool wk = ((GetAsyncKeyState(0x5B) | GetAsyncKeyState(0x5C)) & 0x8000) != 0;   // Win
                bool dk = (GetAsyncKeyState((int)_hkVk) & 0x8000) != 0;
                bool hit = dk
                    && ck == ((_hkMods & 0x0002) != 0)
                    && ak == ((_hkMods & 0x0001) != 0)
                    && sk == ((_hkMods & 0x0004) != 0)
                    && wk == ((_hkMods & 0x0008) != 0);
                if (hit && !_fkDown)
                {
                    _fkDown = true;
                    if (_hkOk)
                    {
                        // 注册成功时 WM_HOTKEY 已经处理过了，这里不重复触发
                    }
                    else SummonByHotkey();
                }
                else if (!hit) _fkDown = false;
            }
            catch { }
        }

        // ------------------------------------------------------------ 自动隐藏逻辑
        private void OnTick(object sender, EventArgs e)
        {
            try
            {
                int nowMs0 = Environment.TickCount;
                int el = (_prevTickMs == 0) ? FRAME_MS : (nowMs0 - _prevTickMs);
                _prevTickMs = nowMs0;
                if (el < 1) el = 1;
                if (el > 60) el = 60;

                // 全屏检测：前台窗口铺满整块屏幕（独占全屏 / 游戏 / 全屏视频 / 最大化）时，
                // 整条栏连白条一起隐身，贴边也不冒头——它在那种场景下就是纯遮挡。
                // Ctrl+Alt+D 是唯一逃生口：临时叫出来 8 秒，够进设置或者关掉这条功能。
                PollForceHotkey();
                if (Environment.TickCount - _lastFsCheck > 250)
                {
                    _lastFsCheck = Environment.TickCount;
                    bool fs = IsFullscreenAppActive();
                    bool forced = Environment.TickCount < _forceUntil;
                    _fsLock = fs;
                    bool cover = IsCoveringWindow();
                    if (cover != _coverMax) Log.Write("cover=" + (cover ? 1 : 0));
                    _coverMax = cover;
                    bool hide = fs && !forced && !_floating && !_pinned;
                    if (hide == Visible)          // hide 为 true 时要 Visible=false，反之要 Visible=true
                    {
                        if (hide)
                        {
                            _wantShow = false;
                            _wantBar = false;
                            _t = 0f;
                            _tb = 0f;
                            ApplyLayout(null);
                            Visible = false;
                        }
                        else
                        {
                            Visible = true;
                            _wantShow = false;
                            _wantBar = false;
                            _leaveMs = 0;
                            _barLeaveMs = 0;
                            _t = 0f;
                            _tb = 0f;
                            ApplyLayout(null);
                            if (!_fsLock) AssertTopMost();
                        }
                        Log.Write("fs lock=" + fs + " forced=" + forced);
                    }
                }
                if (_fsLock && Environment.TickCount > _forceUntil) return;

                // macOS 模板的毛玻璃底：收起状态下补拍一次背景（此时窗口全透明，截屏能拍到真实桌面）
                if (_macStyle)
                {
                    if (_t < 0.18f &&
                        (_glass == null ||
                         _glassSize.Width != _bgRect.Width || _glassSize.Height != _bgRect.Height ||
                         Environment.TickCount - _glassAt > 2000))
                    {
                        RefreshGlass();
                    }
                }

                // ------------------------------------------------ 任务栏接管 / 启动台 / 时钟
                PollTaskbar();
                if (_lpadOn) PollWinKey();
                if (_clockOn && Environment.TickCount - _clockAt > 1000)
                {
                    _clockAt = Environment.TickCount;
                    RefreshClock();
                }

                // 目录指纹变化（设置里增删、外部往 items 里丢文件）就自动重载
                if (!_dragging && !_itemDrag && !_menuOpen && !_dragOver &&
                    Environment.TickCount - _lastSigCheck > 1000)
                {
                    _lastSigCheck = Environment.TickCount;
                    string sig = ItemsSig();
                    if (sig != null && !string.Equals(sig, _itemsSig, StringComparison.Ordinal))
                    {
                        _itemsSig = sig;
                        Reload();
                    }
                }

                if (_floating)
                {
                    if (_t != 1f) { _t = 1f; }
                    if (_tb != 1f) { _tb = 1f; }
                    return;
                }

                // 工作区变了就重新贴边：任务栏一出现（或被藏起来），这条栏自动吸到新的边上
                if (!_dragging && Environment.TickCount - _waCheckAt > 600)
                {
                    _waCheckAt = Environment.TickCount;
                    Rectangle oldWa = _workArea;
                    UpdateWorkArea();
                    if (_workArea != oldWa)
                    {
                        ApplyLayout(null);
                        Log.Write("workarea bottom=" + _workArea.Bottom + " x=" + _workArea.Left);
                    }
                }

                Point p = Cursor.Position;

                // 光标静止时长：有窗口铺满屏幕时，只有「真的停在边上不动」才允许出白条/展开，
                // 扫过屏幕边缘去点窗口内容不会再被误判成「想叫快捷栏」
                if (Math.Abs(p.X - _lastPt.X) <= 2 && Math.Abs(p.Y - _lastPt.Y) <= 2) _stillMs += el;
                else { _stillMs = 0; _lastPt = p; }

                // 悬停高亮 + 右键穿透样式到点恢复（分层窗口没有子控件，全靠这里算）
                UpdateHover(PointToClient(p));

                if (_passR && (Environment.TickCount - _passUntil) >= 0)
                {
                    _passR = false;
                    ApplyPassStyle(false);
                }

                if (_dragging || _menuOpen || _dragOver || _itemDrag)
                {
                    _wantShow = true;
                    _leaveMs = 0; _barLeaveMs = 0; _wantBar = true;
                }
                else if (DateTime.Now < _graceUntil)
                {
                    _wantShow = true;
                    _leaveMs = 0; _barLeaveMs = 0; _wantBar = true;
                }
                else if (_noHide)
                {
                    // 取消自动隐藏：常驻显示，不跟鼠标走
                    _wantShow = true;
                    _wantBar = true;
                    _leaveMs = 0; _barLeaveMs = 0;
                }
                else if (_pinned)
                {
                    // 快捷键叫出来的：不跟鼠标立刻收，鼠标离开面板 1.5 秒才放回去
                    _wantShow = true;
                    _wantBar = true;
                    _leaveMs = 0; _barLeaveMs = 0;
                    _hoverAcc = _hoverMs;
                    Rectangle pb = ExpandedBounds();
                    pb.Inflate(8, 8);
                    if (pb.Contains(p)) _pinLeave = 0;
                    else
                    {
                        _pinLeave += el;
                        if (_pinLeave > 1500)
                        {
                            _pinned = false;
                            _pinLeave = 0;
                            _wantShow = false;
                            _wantBar = false;
                            Log.Write("hotkey release");
                        }
                    }
                }
                else
                {
                    // 白条和图标各认一块热区：碰到边缘只出白条，在白条上停够时间才展开图标排
                    bool onBar = BarHot().Contains(p);
                    bool onGrip = BarGrip().Contains(p);

                    // 严格模式（设置里勾了「窗口最大化 / 全屏时只用热键呼出」）：
                    // 前台有任何铺满屏幕的窗口时，贴边连白条都不出，鼠标怎么蹭都不会冒出来，
                    // 只有热键能叫（走上面的 _pinned 分支）。窗口恢复普通大小后立刻恢复正常灵敏度。
                    if (_maxHotkey && _coverMax)
                    {
                        onBar = false;
                        onGrip = false;
                        _hoverAcc = 0;
                        _wantShow = false;
                        _wantBar = false;
                        _leaveMs = 0;
                        _barLeaveMs = 0;
                    }

                    // 收起状态不认「图标那一片」：那块区域贴着窗口内容，一碰就弹等于没防误触。
                    // 只有展开之后才用整块面板维持显示。
                    bool onPanel;
                    if (_t > 0.05f)
                    {
                        Rectangle panelHit = ExpandedBounds();
                        panelHit.Inflate(6, 6);
                        onPanel = panelHit.Contains(p);
                    }
                    else onPanel = false;

                    // 悬停计时：先让白条真的滑出来（_tb 到位），再开始攒 _hoverMs——
                    // 这样“推一下边缘”只会看到白条，必须停住不动才会展开图标排。
                    // 有窗口占着屏幕时只认白条本体，没窗口挡着时贴边那条热区也算。
                    if (_t <= 0.05f)
                    {
                        // 铺满窗口时：贴边必须「真的停在那儿」够久才算数，扫过去想点窗口边缘不算
                        bool trigger = _coverMax ? (onGrip && _stillMs >= COVER_HOLD) : (onBar || onGrip);
                        if (trigger && _tb >= 0.9f)
                        {
                            _hoverAcc += el;
                            if (_hoverAcc >= _hoverMs) onPanel = true;
                        }
                        else _hoverAcc = 0;
                    }
                    else if (_hoverAcc != 0) _hoverAcc = 0;

                    if (onPanel)
                    {
                        _wantShow = true;
                        _leaveMs = 0;
                    }
                    else if (_wantShow)
                    {
                        _leaveMs += el;
                        if (_leaveMs > 700) _wantShow = false;
                    }

                    // 白条：边缘带或白条本体都能让它出来并保住（移上去计时的时候不能被收掉）
                    // 白条：边缘带或白条本体都能让它出来并保住（移上去计时的时候不能被收掉）。
                    // 但铺满窗口时要求光标先在边上静止一小会儿，手指扫过屏幕边缘不会闪白条。
                    bool barWant = onBar || onGrip;
                    if (_coverMax && !_wantShow && _stillMs < COVER_HOLD) barWant = false;
                    if (barWant)
                    {
                        _wantBar = true;
                        _barLeaveMs = 0;
                    }
                    else if (_wantBar)
                    {
                        _barLeaveMs += el;
                        int lim = _wantShow ? 380 : 550;   // 图标已经在的时候，白条收得更干脆
                        if (_barLeaveMs > lim) _wantBar = false;
                    }
                }

                float target = _wantShow ? 1f : 0f;
                float barTarget = _wantBar ? 1f : 0f;
                // 白条自己也要浮到窗口上面：有最大化窗口盖着的时候，白条沉在下面 = 看不见 = 也点不到
                bool wasActive = _wasWant || _wasBar;
                bool isActive = _wantShow || _wantBar;
                if (isActive && !wasActive) RaiseForShow();
                if (!isActive && wasActive) _needLower = true;
                if (_needLower && _t <= 0.02f && _tb <= 0.02f) { _needLower = false; LowerWhenHidden(); }
                _wasWant = _wantShow;
                _wasBar = _wantBar;

                bool needApply = false;
                if (AnimateHover()) needApply = true;
                if (AnimateItems()) needApply = true;

                // 时间驱动的缓动：不受 timer 抖动影响，展开/收起都平顺
                if (target != _targetT)
                {
                    _targetT = target;
                    _animFrom = _t;
                    _animStartMs = Environment.TickCount;
                }
                if (_t != _targetT)
                {
                    int dur = _targetT > 0.5f ? 180 : 210;
                    float dt = (Environment.TickCount - _animStartMs) / (float)dur;
                    if (dt < 0f) dt = 0f;
                    if (dt > 1f) dt = 1f;
                    _t = _animFrom + (_targetT - _animFrom) * dt;
                    if (dt >= 1f) _t = _targetT;
                    needApply = true;
                }

                if (barTarget != _barTarget)
                {
                    _barTarget = barTarget;
                    _barAnimFrom = _tb;
                    _barAnimStartMs = Environment.TickCount;
                }
                if (_tb != _barTarget)
                {
                    int dur2 = _barTarget > 0.5f ? 150 : 190;
                    float dt2 = (Environment.TickCount - _barAnimStartMs) / (float)dur2;
                    if (dt2 < 0f) dt2 = 0f;
                    if (dt2 > 1f) dt2 = 1f;
                    _tb = _barAnimFrom + (_barTarget - _barAnimFrom) * dt2;
                    if (dt2 >= 1f) _tb = _barTarget;
                    needApply = true;
                }

                if (needApply)
                {
                    // 统计一下实测帧间隔，方便判断动画到底跑到多少 fps
                    int now2 = Environment.TickCount;
                    if (_statLast != 0) { _statN++; _statSum += (now2 - _statLast); }
                    _statLast = now2;
                    ApplyFrame();      // 位置（滑入/滑出）+ 重画透明图
                }
                else if (_statLast != 0)
                {
                    if (_statN > 3)
                        Log.Write(string.Format("anim frames={0} avg={1:F1}ms work={2:F2}ms",
                            _statN, _statSum / (float)_statN,
                            _statWorkN > 0 ? _statWorkSum / _statWorkN : 0));
                    _statLast = 0; _statN = 0; _statSum = 0; _statWorkSum = 0; _statWorkN = 0;
                }
            }
            catch { }
        }

        // ------------------------------------------------------------ 任务栏接管 / Win 键 / 时钟
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vk);

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        // 全局热键：MOD_ALT=1 / MOD_CONTROL=2 / MOD_SHIFT=4 / MOD_WIN=8，MOD_NOREPEAT=0x4000
        private const int HOTKEY_ID = 0x4D44;   // 'MD'
        private const int WM_HOTKEY = 0x0312;

        private const int VK_LWIN = 0x5B;

        private void PollTaskbar()
        {
            if (!_hideTaskbar) return;
            try
            {
                if (!_floating)
                {
                    Point cp = Cursor.Position;
                    Rectangle scr = Screen.PrimaryScreen.Bounds;
                    // 右下角这条 340x12 的窄带：滑进去就把任务栏临时叫回来（看托盘/输入法/第三方图标）
                    Rectangle hot = new Rectangle(scr.Right - 340, scr.Bottom - 12, 340, 12);
                    if (hot.Contains(cp))
                    {
                        if (TaskbarCtl.Hidden) TaskbarCtl.Show();
                        TaskbarCtl.Grace(6000);
                        _recallUntil = Environment.TickCount + 5000;
                    }
                    else if (!TaskbarCtl.Hidden && Environment.TickCount > _recallUntil)
                    {
                        TaskbarCtl.Hide();
                    }
                }
                if (Environment.TickCount - _tbWatchAt > 2000)
                {
                    _tbWatchAt = Environment.TickCount;
                    TaskbarCtl.EnsureHidden();     // explorer 重启过就重新藏一次
                }
            }
            catch { }
        }

        // 单按 Win 键弹启动台；Win+任意键 一律放行给系统（组合键本身不依赖任务栏）
        private void PollWinKey()
        {
            try
            {
                int now = Environment.TickCount;
                bool down = (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0;
                if (down)
                {
                    if (!_winDown)
                    {
                        _winDown = true;
                        _winCombo = false;
                        _winDownAt = now;
                    }
                    else if (!_winCombo && (OtherKeyNow() || now - _winDownAt > 800))
                    {
                        _winCombo = true;
                    }
                }
                else if (_winDown)
                {
                    _winDown = false;
                    int held = now - _winDownAt;
                    if (!_winCombo && held >= 40 && held <= 800)
                    {
                        if (_lpad == null) _lpad = new Launchpad();
                        _lpad.Toggle();
                    }
                }
            }
            catch { }
        }

        private static readonly int[] ModVk = new int[]
        {
            0x01, 0x02, 0x04, 0x05, 0x06,          // 鼠标键
            0x10, 0x11, 0x12,                      // Shift / Ctrl / Alt
            0x5B, 0x5C,                            // LWin / RWin
            0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5     // 左右 Shift / Ctrl / Alt
        };

        private static bool OtherKeyNow()
        {
            for (int vk = 8; vk < 256; vk++)
            {
                bool mod = false;
                for (int i = 0; i < ModVk.Length; i++) if (ModVk[i] == vk) { mod = true; break; }
                if (mod) continue;
                if ((GetAsyncKeyState(vk) & 0x8000) != 0) return true;
            }
            return false;
        }

        // 时钟 + 键盘/鼠标电量区已下线（绘制代码保留，将来要复活把这里改回 _clockOn 判断即可）
        private bool ClockVisible()
        {
            return false;
        }

        private int ClockWidth()
        {
            return Math.Max(88, _iconSize + 40);
        }

        private void RefreshClock()
        {
            _clockMain = DateTime.Now.ToString("H:mm");
            try
            {
                if (_batteryLog == null) _batteryLog = FindBatteryLog();
                if (string.IsNullOrEmpty(_batteryLog)) { _clockSub = ""; return; }
                int kp, mp;
                ReadBattery(_batteryLog, out kp, out mp);
                StringBuilder sb = new StringBuilder();
                if (kp >= 0) sb.Append("键 ").Append(kp).Append('%');
                if (mp >= 0)
                {
                    if (sb.Length > 0) sb.Append("  ");
                    sb.Append("鼠 ").Append(mp).Append('%');
                }
                _clockSub = sb.ToString();
            }
            catch { _clockSub = ""; }
        }

        // 读外设电量总控的日志尾部（只取最后 8KB，不整文件读）
        private static void ReadBattery(string path, out int keyboard, out int mouse)
        {
            keyboard = -1; mouse = -1;
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long len = fs.Length;
                    int take = (int)Math.Min(8192L, len);
                    fs.Seek(len - take, SeekOrigin.Begin);
                    byte[] buf = new byte[take];
                    fs.Read(buf, 0, take);
                    string tail = Encoding.UTF8.GetString(buf);
                    int i = tail.LastIndexOf("\"keyboard\"", StringComparison.Ordinal);
                    if (i >= 0) keyboard = PctAfter(tail, i);
                    int j = tail.LastIndexOf("\"mouse\"", StringComparison.Ordinal);
                    if (j >= 0) mouse = PctAfter(tail, j);
                }
            }
            catch { }
        }

        private static int PctAfter(string s, int from)
        {
            int i = s.IndexOf("\"pct\":", from, StringComparison.Ordinal);
            if (i < 0) return -1;
            i += 6;
            while (i < s.Length && s[i] == ' ') i++;
            int v = 0;
            bool any = false;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9')
            {
                v = v * 10 + (s[i] - '0');
                i++;
                any = true;
            }
            return any ? v : -1;
        }

        private static string FindBatteryLog()
        {
            try
            {
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Doubao", "chats");
                if (!Directory.Exists(root)) return "";
                string best = "";
                DateTime bt = DateTime.MinValue;
                foreach (string d1 in Directory.GetDirectories(root))
                {
                    string[] d2s;
                    try { d2s = Directory.GetDirectories(d1); }
                    catch { continue; }
                    foreach (string d2 in d2s)
                    {
                        string f = Path.Combine(d2, "periph_battery", "hub_data.log");
                        if (!File.Exists(f)) continue;
                        DateTime t = File.GetLastWriteTime(f);
                        if (t > bt) { bt = t; best = f; }
                    }
                }
                return best;
            }
            catch { return ""; }
        }

        // 8 方向 1px 深色描边 + 正文，保证浅色文字浮在任何背景上都读得清
        private static void OutlineText(Graphics g, string s, Font f, Color c, Rectangle r, StringFormat sf)
        {
            if (string.IsNullOrEmpty(s)) return;
            int a = (int)(c.A * 0.8f);
            using (SolidBrush sh = new SolidBrush(Color.FromArgb(a, 0, 0, 0)))
            {
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        Rectangle rr = new Rectangle(r.X + dx, r.Y + dy, r.Width, r.Height);
                        g.DrawString(s, f, sh, rr, sf);
                    }
            }
            using (SolidBrush b = new SolidBrush(c))
                g.DrawString(s, f, b, r, sf);
        }

        private void DrawClock(Graphics g, float a)
        {
            Rectangle r = _clockRect;
            if (r.Width < 20 || r.Height < 20) return;
            int al = (int)Math.Round(a * 255);
            if (al <= 0) return;
            StringFormat sf = new StringFormat();
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Center;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            sf.FormatFlags = StringFormatFlags.NoWrap;
            try
            {
                Rectangle r1 = new Rectangle(r.X, r.Y - 2, r.Width, r.Height / 2);
                Rectangle r2 = new Rectangle(r.X, r.Y + r.Height / 2 - 2, r.Width, r.Height / 2);
                // 升起后会浮在任意窗口上，白字必须带深色描边，否则压在白底窗口上就看不见了
                OutlineText(g, _clockMain, _fClock, Color.FromArgb(al, 240, 244, 248), r1, sf);
                if (_clockSub.Length > 0)
                {
                    int sa = (int)(al * 0.7f);
                    OutlineText(g, _clockSub, _fClockSub, Color.FromArgb(sa, 226, 232, 238), r2, sf);
                }
            }
            finally { sf.Dispose(); }
        }

        // 悬停：只记录“鼠标在沿栏方向走到哪个坐标”，放大程度完全由这个坐标连续推出
        // 注意入参必须是“窗口客户区坐标”，R 是客户区坐标
        private void UpdateHover(Point client)
        {
            int hit = -1;
            if (_t > 0.05f && _items.Count > 0 && !_dragging && !_itemDrag)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].R.Contains(client)) { hit = i; break; }
                }
            }

            if (hit >= 0) _magCoord = IsVertical(_edge) ? client.Y : client.X;

            float tgt = hit >= 0 ? 1f : 0f;
            if (_magTarget != tgt)
            {
                _magTarget = tgt;
                _magFrom = _mag;
                _magStart = Environment.TickCount;
            }

            for (int i = 0; i < _items.Count; i++)
                _items[i].Hover = (i == hit);

            // 悬停时在图标旁边报出名字，文件夹也能看出是哪个
            if (hit != _tipIdx)
            {
                _tipIdx = hit;
                try
                {
                    if (hit >= 0)
                    {
                        string nm = Path.GetFileNameWithoutExtension(_items[hit].TargetPath);
                        ShowNameChip(nm, _items[hit].R);
                    }
                    else HideNameChip();
                }
                catch { }
            }
        }

        private NameChip _chip;

        // ------------------------------------------------ 任务栏接管 / 启动台 / 右侧时钟
        private bool _hideTaskbar;      // 隐藏系统任务栏，把屏幕底边整条让给 Dock
        private bool _noHide;           // 取消自动隐藏：Dock 常驻显示，不再滑走
        private bool _maxHotkey;        // 有窗口最大化/全屏时贴边完全不响应，只能用热键叫出来
        private bool _clockOn;          // 右侧常驻显示时间 + 外设电量
        private bool _lpadOn;           // 单按 Win 键弹启动台
        private Launchpad _lpad;
        private bool _winDown, _winCombo;
        private int _winDownAt;
        private int _tbWatchAt;
        private int _recallUntil;
        private int _clockAt;
        private Rectangle _clockRect;
        private string _clockMain = "";
        private string _clockSub = "";
        private string _batteryLog;
        private readonly Font _fClock = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);
        private readonly Font _fClockSub = new Font("Microsoft YaHei UI", 8.5f);

        private void ShowNameChip(string text, Rectangle iconClient)
        {
            if (_chip == null)
            {
                _chip = new NameChip();
                // 让气泡成为 Dock 的从属窗口：z 序天生跟着 Dock，Dock 被普通窗口盖住时它也一起被盖住；
                // Dock 一隐藏它也自动隐藏，不会再出现“隔着窗口还飘着名字”的情况。
                try { _chip.Owner = this; }
                catch { }
            }
            _chip.SetText(text);
            Point sp = PointToScreen(new Point(iconClient.X, iconClient.Y));
            // 隐藏系统任务栏后工作区会被撑满，这里直接用屏幕边界更稳（不再依赖工作区）
            Rectangle work = Screen.FromPoint(sp).Bounds;
            int x = sp.X + iconClient.Width / 2 - _chip.Width / 2;
            int y = (_edge == DockEdge.Top)
                    ? sp.Y + iconClient.Height + 6 - 10
                    : sp.Y - _chip.Height + 10 - 6;
            if (x < work.Left + 2) x = work.Left + 2;
            if (x + _chip.Width > work.Right) x = work.Right - _chip.Width;
            if (y < work.Top + 2) y = work.Top + 2;
            if (y + _chip.Height > work.Bottom) y = work.Bottom - _chip.Height;
            _chip.SetBounds(x, y, _chip.Width, _chip.Height);
            _chip.ShowNoActivate();
        }

        private void HideNameChip()
        {
            try { if (_chip != null) _chip.HideChip(); }
            catch { }
        }

        // 只推进“放大总强度”这一个 0~1 的标量：进出时平滑升降，
        // 具体每颗放大多少由 Render 按光标坐标连续计算，切换图标不会再跳。
        private bool AnimateHover()
        {
            if (_mag == _magTarget) return false;
            int dur = _magTarget > 0.5f ? 150 : 210;
            float dt = (Environment.TickCount - _magStart) / (float)dur;
            if (dt < 0f) dt = 0f;
            if (dt > 1f) dt = 1f;
            float e = _magTarget > 0.5f ? EaseBack(dt) : Ease(dt);
            _mag = _magFrom + (_magTarget - _magFrom) * e;
            if (dt >= 1f) _mag = _magTarget;
            return true;
        }

        // 白条自己的热区：只认白条那一段（两端各放宽一点），不再整条边都算，
        // 鼠标从屏幕底边横着划过去不会误触。法线方向从屏幕边一直包到白条外沿。
        // 有窗口占着屏幕（最大化/全屏窗口化）时收窄到贴边 6px：只有真的推到边上才出白条。
        private Rectangle BarHot()
        {
            Rectangle eb = ExpandedBounds();
            if (_floating) return eb;
            if (_barRect.Width <= 0 || _barRect.Height <= 0) return EdgeHot();   // 还没排版，退回整条边

            int pad = 28;
            int band = _coverMax ? 6 : (GAP_OUT + HANDLE_T + 12);
            Rectangle b = new Rectangle(eb.X + _barRect.X, eb.Y + _barRect.Y, _barRect.Width, _barRect.Height);
            if (_edge == DockEdge.Left)
                return new Rectangle(eb.X - 2, b.Top - pad, band + 2, b.Height + pad * 2);
            if (_edge == DockEdge.Right)
                return new Rectangle(eb.Right - band, b.Top - pad, band + 2, b.Height + pad * 2);
            if (_edge == DockEdge.Top)
                return new Rectangle(b.Left - pad, eb.Y - 2, b.Width + pad * 2, band + 2);
            return new Rectangle(b.Left - pad, eb.Bottom - band, b.Width + pad * 2, band + 2);
        }

        // 白条本体（含 5px 余量）：展开图标只认这里——「先出白条，停在白条上才展开」
        private Rectangle BarGrip()
        {
            Rectangle eb = ExpandedBounds();
            if (_floating) return eb;
            if (_barRect.Width <= 0 || _barRect.Height <= 0) return BarHot();
            Rectangle b = new Rectangle(eb.X + _barRect.X, eb.Y + _barRect.Y, _barRect.Width, _barRect.Height);
            b.Inflate(5, 5);
            return b;
        }

        // 贴边那条窄热区：整条边都算，方便随便碰到就出白条
        private Rectangle EdgeHot()        {
            Rectangle eb = ExpandedBounds();
            if (_floating) return eb;
            int band = GAP_OUT + HANDLE_T + 8;   // 白条离边 GAP_OUT，热区要把这段也算进去
            if (_edge == DockEdge.Left)
                return new Rectangle(eb.X - 2, eb.Y - 24, band + 2, eb.Height + 48);
            if (_edge == DockEdge.Right)
                return new Rectangle(eb.Right - band, eb.Y - 24, band + 2, eb.Height + 48);
            if (_edge == DockEdge.Top)
                return new Rectangle(eb.X - 24, eb.Y - 2, eb.Width + 48, band + 2);
            return new Rectangle(eb.X - 24, eb.Bottom - band, eb.Width + 48, band + 2);
        }

        // 推进每一颗图标自己的换位/落位动画：有值就说明这一帧还得重画
        private bool AnimateItems()
        {
            bool live = false;
            foreach (DockItem it in _items) if (it.AnimStep()) live = true;
            return live;
        }

        // ------------------------------------------------------------ 多显示器
        // 显示器编号固定为「1 = 主显示器，其余按从左到右、从上到下排」，
        // 这样同一套编号在设置窗和内部解析里永远一致，插拔后也只在末尾增减。
        private static List<Screen> ScreenList()
        {
            List<Screen> list = new List<Screen>();
            Screen prim = Screen.PrimaryScreen;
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
            return list;
        }

        // 某块屏真正可用的区域：任务栏藏起来、explorer 还没把工作区让出来时按屏幕边界算，
        // 免得 Dock 悬在任务栏上沿那条空档里；任务栏一出现，工作区缩小，Dock 自动吸回去。
        private static Rectangle MonitorArea(Screen s)
        {
            Rectangle wa = s.WorkingArea;
            if (TaskbarCtl.Hidden && (wa.Width < s.Bounds.Width || wa.Height < s.Bounds.Height))
                wa = s.Bounds;
            return wa;
        }

        private Screen FindMonitor()
        {
            if (_monitor == "auto" || _monitor == "all") return null;
            foreach (Screen s in ScreenList())
                if (string.Equals(s.DeviceName, _monitor, StringComparison.OrdinalIgnoreCase)) return s;
            return null;
        }

        // 配置里指定的显示器不在了（拔掉 / 换了接口号）就回退自动，别让 Dock 消失
        private void NormalizeMonitor()
        {
            if (_monitor == "auto" || _monitor == "all") return;
            if (FindMonitor() == null)
            {
                Log.Write("monitor " + _monitor + " 找不到，回退 auto（共 " + ScreenList().Count + " 块屏）");
                _monitor = "auto";
            }
        }

        private void UpdateWorkArea()
        {
            try
            {
                List<Screen> list = ScreenList();
                if (list.Count == 0)
                {
                    _workArea = Screen.PrimaryScreen.WorkingArea;
                    return;
                }

                // all：把所有屏的可用区拼成一整块，Dock 在这一整块的中间居中
                if (_monitor == "all")
                {
                    Rectangle u = MonitorArea(list[0]);
                    for (int i = 1; i < list.Count; i++) u = Rectangle.Union(u, MonitorArea(list[i]));
                    if (_edge == DockEdge.Left || _edge == DockEdge.Right)
                    {
                        // 竖边贴边时「整体居中」只有高度有意义：取最左/最右那块屏的高度定中心，
                        // 否则两块屏高度不一样时，Dock 会落在两块屏的夹角里，哪块都不挨着
                        Screen edgeScr = list[0];
                        for (int i = 1; i < list.Count; i++)
                        {
                            if (_edge == DockEdge.Left ? list[i].Bounds.Left < edgeScr.Bounds.Left
                                                       : list[i].Bounds.Right > edgeScr.Bounds.Right)
                                edgeScr = list[i];
                        }
                        Rectangle e = MonitorArea(edgeScr);
                        u = new Rectangle(u.Left, e.Top, u.Width, e.Height);
                    }
                    _workArea = u;
                    return;
                }

                Screen chosen = FindMonitor();
                if (chosen == null && _monitor == "auto" && _workArea.Width > 0 && _workArea.Height > 0)
                {
                    // auto：跟着快捷栏当前所在的那块屏走（拖到副屏就留在副屏）。
                    // 首启还没有位置时进不来这里，直接落到主屏，避免落在副屏上找不到。
                    Rectangle vs = SystemInformation.VirtualScreen;
                    int cx = Left + Width / 2;
                    int cy = Top + Height / 2;
                    cx = Math.Max(vs.Left + 1, Math.Min(vs.Right - 1, cx));
                    cy = Math.Max(vs.Top + 1, Math.Min(vs.Bottom - 1, cy));
                    chosen = Screen.FromPoint(new Point(cx, cy));
                }
                if (chosen == null) chosen = Screen.PrimaryScreen;
                _workArea = MonitorArea(chosen);
            }
            catch
            {
                _workArea = Screen.PrimaryScreen.WorkingArea;
            }
        }

        private void OnDisplayChanged(object sender, EventArgs e)
        {
            NormalizeMonitor();
            UpdateWorkArea();
            ApplyLayout(null);
            ApplyPosition();
        }

        // ------------------------------------------------------------ 鼠标（分层窗口：全部自己判位置）
        private bool _rOnBar;

        private DockItem ItemAt(Point p)
        {
            if (_t < 0.05f) return null;
            foreach (DockItem it in _items) if (it.R.Contains(p)) return it;
            return null;
        }

        private void ShowMenu()
        {
            if (_menu == null) return;
            try
            {
                _menuOpen = true;
                // 就在鼠标点击的位置弹出（ShowAt 里的锚点含 12px 阴影留白，先抵消掉）
                Point cur = Cursor.Position;
                Point anchor = new Point(cur.X - 12, cur.Y - 10);
                _menu.ShowAt(anchor, MenuEntries());
            }
            catch (Exception ex) { Log.Write("menu err: " + ex.Message); }
        }

        private void ApplyPassStyle(bool on)
        {
            try
            {
                int ex = GetWindowLong(Handle, GWL_EXSTYLE);
                if (on) ex |= WS_EX_TRANSPARENT;
                else ex &= ~WS_EX_TRANSPARENT;
                SetWindowLong(Handle, GWL_EXSTYLE, ex);
            }
            catch { }
        }

        // 右键落在白条以外：先让自己对鼠标透明，再把一次真正的右键送给下面的桌面
        private void PassRightToDesktop()
        {
            _passR = true;
            _passUntil = Environment.TickCount + 260;
            ApplyPassStyle(true);
            if (_passTimer != null) { _passTimer.Stop(); _passTimer.Start(); }
            try
            {
                mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, IntPtr.Zero);
                mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, IntPtr.Zero);
            }
            catch { }
        }

        private void OnBarDown(object sender, MouseEventArgs e)
        {
            if (_fsLock) return;

            if (e.Button == MouseButtons.Right)
            {
                // 只有白条上的右键才是「打开设置菜单」；
                // 图标区、底卡、空白一律原样穿透给下面的窗口，免得右键图标时凭空冒出一个菜单
                if (_barRect.Contains(e.Location))
                {
                    _rOnBar = true;
                    return;
                }
                _rOnBar = false;
                return;
            }
            if (e.Button != MouseButtons.Left) return;

            _wantShow = true;
            _leaveMs = 0; _barLeaveMs = 0; _wantBar = true;

            DockItem hit = ItemAt(e.Location);
            if (hit != null)
            {
                _pressItem = hit;
                _itemDrag = false;
                _pressPoint = Cursor.Position;
                _grab = new Point(e.X - hit.R.X, e.Y - hit.R.Y);
                Capture = true;
                return;
            }

            if (_barRect.Contains(e.Location))
            {
                // 双击白条 = 打开桌面图标文件夹（锁定位置时也照样能双击）
                int now = Environment.TickCount;
                if (_barClickTick != 0 && now - _barClickTick < 420 && now >= _barClickTick)
                {
                    _barClickTick = 0;
                    _barPending = false;
                    _t = 1f; _tb = 1f;
                    Render();
                    OpenDesktop();
                    Log.Write("bar dblclick open desktop");
                    return;
                }
                _barClickTick = now;

                if (_locked) return;   // 锁定后白条不再响应拖动，位置固定

                // 延迟拖动：按下去先不动，等鼠标真的挪开几个像素才开始拖。
                // 否则 lock=0 时手一抖，双击就变成「把整条栏拖走」了。
                _barPending = true;
                _barDownAt = Cursor.Position;
            }
        }

        private void OnBarMove(object sender, MouseEventArgs e)
        {
            // 白条上的「按下还没拖动」阶段：超过 4px 才真的开始拖
            if (_barPending && !_dragging)
            {
                Point p0 = Cursor.Position;
                if (Math.Abs(p0.X - _barDownAt.X) > 4 || Math.Abs(p0.Y - _barDownAt.Y) > 4)
                {
                    _barPending = false;
                    _dragging = true;
                    _t = 1f; _tb = 1f;
                    Render();
                    _dragOffset = new Point(p0.X - Left, p0.Y - Top);
                    Capture = true;
                    Log.Write("drag start edge=" + _edge + " free=" + _floating + " loc=" + Location);
                }
                return;
            }
            if (_dragging)
            {
                Point p = Cursor.Position;
                Location = new Point(p.X - _dragOffset.X, p.Y - _dragOffset.Y);
                PushLayered();
                return;
            }
            if (_pressItem != null) ItemDragMove();
        }

        private void OnBarUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {
                if (_rOnBar) ShowMenu();
                else PassRightToDesktop();
                _rOnBar = false;
                return;
            }
            if (e.Button != MouseButtons.Left) return;

            _barPending = false;

            if (_dragging)
            {
                _dragging = false;
                Capture = false;
                FinishDrag();
                return;
            }

            if (_pressItem != null)
            {
                DockItem it = _pressItem;
                bool wasDrag = _itemDrag;
                _itemDrag = false;
                _pressItem = null;
                Capture = false;
                if (wasDrag)
                {
                    _itemDrag = false;
                    if (_ghost != null) _ghost.HideGhost();
                    ApplyLayout(null);
                    it.Pop();               // 从浮影收回到槽位时缩一下，不要硬切
                    SaveOrder();
                    Log.Write("reorder saved");
                }
                else if (it.R.Contains(e.Location))
                {
                    it.Launch();
                }
                Render();
            }
        }

        private void FinishDrag()
        {
            UpdateWorkArea();
            Rectangle wa = _workArea;
            Rectangle b = Bounds;

            if (b.Right > wa.Right) b.X = wa.Right - b.Width;
            if (b.Bottom > wa.Bottom) b.Y = wa.Bottom - b.Height;
            if (b.Left < wa.Left) b.X = wa.Left;
            if (b.Top < wa.Top) b.Y = wa.Top;
            Location = b.Location;
            b = Bounds;

            int dLeft = b.Left - wa.Left;
            int dRight = wa.Right - b.Right;
            int dTop = b.Top - wa.Top;
            int dBottom = wa.Bottom - b.Bottom;
            int dist = Math.Min(Math.Min(dLeft, dRight), Math.Min(dTop, dBottom));

            int cx = b.X + b.Width / 2;
            int cy = b.Y + b.Height / 2;

            if (dist <= SNAP_DIST)
            {
                DockEdge ne;
                int min = dist;
                if (dLeft == min) ne = DockEdge.Left;
                else if (dRight == min) ne = DockEdge.Right;
                else if (dTop == min) ne = DockEdge.Top;
                else ne = DockEdge.Bottom;

                Size ns = PanelSizeFor(ne);
                if (IsVertical(ne))
                {
                    double span = wa.Height - ns.Height;
                    _ratio = span > 0 ? ((cy - wa.Top) - ns.Height / 2.0) / span : 0.5;
                }
                else
                {
                    double span = wa.Width - ns.Width;
                    _ratio = span > 0 ? ((cx - wa.Left) - ns.Width / 2.0) / span : 0.5;
                }
                if (_ratio < 0) _ratio = 0;
                if (_ratio > 1) _ratio = 1;

                // 居中吸附：拖到这条边的中点附近（±64px）就吸正到正中，不用手动对中
                int mid = IsVertical(ne) ? wa.Top + wa.Height / 2 : wa.Left + wa.Width / 2;
                int cur = IsVertical(ne) ? cy : cx;
                if (Math.Abs(cur - mid) <= CENTER_SNAP_DIST) { _ratio = 0.5; Log.Write("center snap edge=" + ne); }

                _edge = ne;
                _floating = false;
                ApplyLayout(null);
                _t = 1f; _tb = 1f;
            }
            else
            {
                _floating = true;
                _floatX = Location.X;
                _floatY = Location.Y;
                ApplyLayout(null);
                _t = 1f; _tb = 1f;
            }
            Render();
            SaveSettings();
            AssertTopMost();
            Log.Write("drop -> free=" + _floating + " edge=" + _edge + " loc=" + Location + " dist=" + dist);
        }

        private void ItemDragMove()
        {
            if (_pressItem == null) return;
            Point d = new Point(Cursor.Position.X - _pressPoint.X, Cursor.Position.Y - _pressPoint.Y);
            if (!_itemDrag && Math.Abs(d.X) < 5 && Math.Abs(d.Y) < 5) return;
            _itemDrag = true;

            Point pc = PointToClient(Cursor.Position);

            bool vert = IsVertical(_edge);
            int along = vert ? pc.Y : pc.X;

            // 换位只在“贴着图标那一排”的范围里生效：
            // 之前只比沿栏方向的坐标，鼠标往上/往外甩出去几十像素，远离面板还在跟远处那颗换位，
            // 手感就是“手都离开这么远了图标自己还跳”。这里按垂直于栏的方向卡一条带子。
            int rowA = int.MaxValue, rowB = int.MinValue;
            foreach (DockItem it in _items)
            {
                int a = vert ? it.R.Left : it.R.Top;
                int b = vert ? it.R.Right : it.R.Bottom;
                if (a < rowA) rowA = a;
                if (b > rowB) rowB = b;
            }
            int cross = vert ? pc.X : pc.Y;
            int guard = (int)Math.Round(_iconSize * 0.55f) + 10;
            bool inBand = rowA != int.MaxValue && cross >= rowA - guard && cross <= rowB + guard;

            if (!inBand && !_gateLogged)
            {
                _gateLogged = true;
                Log.Write(string.Format("drag gate: cross={0} band={1}..{2} guard={3} -> 不换位", cross, rowA, rowB, guard));
            }
            else if (inBand) _gateLogged = false;

            int newIdx = 0;
            if (inBand)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    DockItem other = _items[i];
                    if (other == _pressItem) continue;
                    Rectangle ob = other.R;
                    int c = vert ? ob.Top + ob.Height / 2 : ob.Left + ob.Width / 2;
                    if (c < along) newIdx++;
                }
            }
            else newIdx = _items.IndexOf(_pressItem);
            int cur = _items.IndexOf(_pressItem);
            if (newIdx != cur)
            {
                // 记下换位前每颗图标在屏幕上的位置：换完之后按“旧位置 → 新槽位”的差值
                // 给它们各自挂一段滑动动画，邻居是被“顺”着让出去的，而不是一帧瞬移
                Dictionary<DockItem, Rectangle> was = new Dictionary<DockItem, Rectangle>();
                foreach (DockItem it in _items) was[it] = it.R;

                _items.RemoveAt(cur);
                if (newIdx > _items.Count) newIdx = _items.Count;
                _items.Insert(newIdx, _pressItem);
                LayoutRects(Width, Height, _pressItem);

                Rectangle old;
                foreach (DockItem it in _items)
                {
                    if (it == _pressItem) continue;
                    if (!was.TryGetValue(it, out old)) continue;
                    it.ShiftFrom(old.X - it.R.X, old.Y - it.R.Y);
                }
            }

            // 拖动阶段这颗图标只在浮影窗里出现（主窗口不画它），
            // 这样图标被拖出面板边界时不会出现“一半留在白条、一半跟着鼠标”的割裂感
            if (_ghost == null) _ghost = new DragGhost();
            _ghost.ShowAt(_pressItem.Disc, _iconSize, Cursor.Position);

            Render();
        }


        // ------------------------------------------------------------ 拖入文件
        private void OnDockDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effect = DragDropEffects.Copy;
                _dragOver = true;
            }
        }

        private void OnDockDragLeave(object sender, EventArgs e)
        {
            _dragOver = false;
        }

        private void OnDockDragDrop(object sender, DragEventArgs e)
        {
            _dragOver = false;
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
            if (files == null) return;
            foreach (string f in files)
            {
                try
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    string name = Path.GetFileNameWithoutExtension(f);
                    if (ext == ".lnk" || ext == ".url")
                    {
                        File.Copy(f, Path.Combine(_itemsDir, Path.GetFileName(f)), true);
                    }
                    else
                    {
                        string lnk = Path.Combine(_itemsDir, name + ".lnk");
                        Shortcut.Create(f, lnk);
                    }
                }
                catch { }
            }
            Reload();
            _t = 1f;
            _wantShow = true;
            _leaveMs = 0; _barLeaveMs = 0; _wantBar = true;
            ApplyPosition();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { SystemEvents.DisplaySettingsChanged -= OnDisplayChanged; } catch { }
                try { TaskbarCtl.Restore(); } catch { }        // 退出必须把系统任务栏放回来
                try { if (_lpad != null) _lpad.Dispose(); } catch { }
                // 设置窗是独立窗口，快捷栏退出时要一起收掉，不然进程会留着
                _quitting = true;
                try { if (_settings != null) { _settings.Close(); _settings = null; } } catch { }
                _animRun = false;
                if (_tick != null) _tick.Dispose();
                if (_pvTimer != null) _pvTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ---------------------------------------------------------------- 建立快捷方式
    internal static class Shortcut
    {
        public static void Create(string target, string lnkPath)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                object shell = Activator.CreateInstance(shellType);
                object sc = shellType.InvokeMember("CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                Type scType = sc.GetType();
                if (Directory.Exists(target))
                {
                    // 文件夹直接当目标：图标就是真实的黄文件夹，属性里也显示原目录
                    scType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { target });
                }
                else if (File.Exists(target))
                {
                    scType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { target });
                    scType.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
                }
                else
                {
                    scType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { "explorer.exe" });
                    scType.InvokeMember("Arguments", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { "\"" + target + "\"" });
                }
                scType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- 设置窗口：勾选桌面上的图标
    // ---------------------------------------------------------------- 图标提取（取 256 大图标，避免模糊）
    internal static class IconLoader
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

        [DllImport("shell32.dll")]
        private static extern int SHGetImageList(int iImageList, ref Guid riid, out IImageList ppv);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        // 直接从 .ico 文件按指定尺寸取图标：PrivateExtractIcons 会挑最接近的原生尺寸再缩放，
        // 比 SHGetFileInfo 强的地方是它认 IconFile —— .url 快捷方式那个“网页快捷方式”通用图标就是
        // 这么来的（六个 Steam 游戏全显示成同一个白块）
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int PrivateExtractIcons(string lpszFile, int nIconIndex, int cxIcon, int cyIcon,
            IntPtr[] phicon, IntPtr[] piconid, int nIcons, int flags);

        [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IImageList
        {
            [PreserveSig] int Add(IntPtr hbmImage, IntPtr hbmMask, ref int pi);
            [PreserveSig] int ReplaceIcon(int i, IntPtr hicon, ref int pi);
            [PreserveSig] int SetOverlayImage(int iImage, int iOverlay);
            [PreserveSig] int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);
            [PreserveSig] int AddMasked(IntPtr hbmImage, int crMask, ref int pi);
            [PreserveSig] int Draw(IntPtr pimldp);
            [PreserveSig] int Remove(int i);
            [PreserveSig] int GetIcon(int i, int flags, ref IntPtr picon);
        }

        private const uint SHGFI_SYSICONINDEX = 0x000004000;
        private const int SHIL_JUMBO = 4;
        private const int ILD_TRANSPARENT = 0x00000001;

        public static Image Load(string path, int size)
        {
            // 1) .url：自己读 IconFile 直接取图标
            //    SHGetFileInfo 对 .url 只肯给那个统一的“网页快捷方式”图标（近白色），
            //    六个 Steam 游戏全显示成同一块白饼就是这么来的
            try
            {
                Image urlIcon = FromUrlIco(path, size);
                if (urlIcon != null) return urlIcon;
            }
            catch { }

            // 1b) .lnk：读它自己的目标程序 / IconLocation 去取图
            //     shell 的 jumbo(256) 那一档对快捷方式会把左下角那枚“快捷方式箭头”角标一起烘进画布，
            //     直接拿来用，每个图标上都会顶着一个蓝色小箭头；从目标 exe / ico 取就没有这个问题
            try
            {
                Image lnkIcon = FromLnk(path, size);
                if (lnkIcon != null) return lnkIcon;
            }
            catch { }

            // 2) shell 图像列表：大中小三档都试，按“真实内容占比”挑一档
            //    jumbo(256) 有时把 32px 的小图标画在一张 256 空画布中央，覆盖率只有 2%，
            //    直接拿来用就是一颗芝麻大的图标 —— 必须回退到 32/48 那两档
            try
            {
                Image best = FromShellList(path, size);
                if (best != null) return best;
            }
            catch { }

            // 3) 关联图标兜底
            try
            {
                using (Icon ic = Icon.ExtractAssociatedIcon(path))
                {
                    if (ic != null) return Fit(ic.ToBitmap(), size);
                }
            }
            catch { }

            // 4) 全都不行：按文件名首字画一个占位图标，绝不在面板上留一块纯色
            try { return LetterGlyph(path, size); }
            catch { }
            return null;
        }

        // ---------------------------------------------------------- .lnk
        // 问 .lnk 要两样东西：目标程序、图标位置（IconLocation 形如 "C:\a\b.ico,3"）。
        // 有 IconLocation 就用它（很多程序把图标单独放在 ico 里，比 exe 里那档还清楚），
        // 否则用目标 exe 自己的图标。
        private static Image FromLnk(string path, int size)
        {
            if (!Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return null;

            string target = null, icon = null;
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return null;
                object shell = Activator.CreateInstance(t);
                object lnk = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod,
                    null, shell, new object[] { path });
                target = (string)t.InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, lnk, null);
                icon = (string)t.InvokeMember("IconLocation", System.Reflection.BindingFlags.GetProperty, null, lnk, null);
            }
            catch { return null; }

            int idx = 0;
            string iconFile = icon;
            if (!string.IsNullOrEmpty(icon))
            {
                int comma = icon.LastIndexOf(',');
                if (comma > 0)
                {
                    int tmp;
                    if (int.TryParse(icon.Substring(comma + 1).Trim(), out tmp)) idx = tmp;
                    iconFile = icon.Substring(0, comma).Trim();
                }
                iconFile = Environment.ExpandEnvironmentVariables(iconFile);
            }

            string src = null;
            if (!string.IsNullOrEmpty(iconFile) && File.Exists(iconFile)) src = iconFile;
            else if (!string.IsNullOrEmpty(target) && File.Exists(target)) { src = target; idx = 0; }
            if (src == null) return null;

            // 图标只带 32/48 那几档的，就别硬拉 256（拉出来是一团糊），按原生尺寸取再缩放
            // IconLocation 和 exe 自己的图标都要看一眼：有些程序（抖音就是）把托盘用的小图
            // 单独做成一个 ico，那张 ico 里的 logo 是裁掉一截的，直接用圆盘上就缺一块
            Bitmap raw = null;
            float bestSpan = -1f;
            string[] files = { iconFile, target };
            int[] idxs = { idx, 0 };
            for (int k = 0; k < 2; k++)
            {
                string f2 = files[k];
                if (string.IsNullOrEmpty(f2) || !File.Exists(f2)) continue;
                if (k == 1 && string.Equals(f2, iconFile, StringComparison.OrdinalIgnoreCase)) continue;
                Bitmap rb = null;
                try { rb = RawIcon(f2, idxs[k], size); }
                catch { }
                if (rb == null) continue;
                if (raw == null) { raw = rb; bestSpan = InkSpan(rb); continue; }
                float sp = InkSpan(rb);
                if (sp > bestSpan + 0.02f) { raw.Dispose(); raw = rb; bestSpan = sp; }
                else rb.Dispose();
            }
            if (raw == null) return null;

            Image fitted = Fit(raw, size);
            if (!ReferenceEquals(fitted, raw)) raw.Dispose();
            if (fitted == null) return null;
            if (Coverage(fitted) < 0.02) { fitted.Dispose(); return null; }
            return fitted;
        }

        // 从文件里按原生尺寸取一张图（取不到就 null）
        private static Bitmap RawIcon(string file, int idx, int size)
        {
            int want = NativeIcoSize(file, size);
            IntPtr[] ph = new IntPtr[1];
            IntPtr[] pid = new IntPtr[1];
            int got = PrivateExtractIcons(file, idx, want, want, ph, pid, 1, 0);
            if (got <= 0 || ph[0] == IntPtr.Zero) return null;
            try
            {
                using (Icon ic = Icon.FromHandle(ph[0])) return ic.ToBitmap();
            }
            finally { try { DestroyIcon(ph[0]); } catch { } }
        }

        // 图标“画得满不满”：和四角色差明显的像素占了多大一块。被裁过的图这个值会明显偏小
        private static float InkSpan(Bitmap b)
        {
            int w = b.Width, h = b.Height;
            Color c = b.GetPixel(3, 3);
            int x0 = w, y0 = h, x1 = -1, y1 = -1;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    Color p = b.GetPixel(x, y);
                    if (p.A < 40) continue;
                    if (Math.Abs(p.R - c.R) + Math.Abs(p.G - c.G) + Math.Abs(p.B - c.B) <= 45) continue;
                    if (x < x0) x0 = x; if (x > x1) x1 = x;
                    if (y < y0) y0 = y; if (y > y1) y1 = y;
                }
            if (x1 < x0) return 0f;
            return (x1 - x0 + 1) * (y1 - y0 + 1) / (float)(w * h);
        }

        // ---------------------------------------------------------- .url / .ico
        private static Image FromUrlIco(string path, int size)
        {
            if (!Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase)) return null;

            string ico0 = IniValue(path, "IconFile");

            // Steam 游戏的 .url 里那颗 ico 常常只带 32px（深岩银河、一起来扫雷这种，放大就是一坨糊），
            // 但游戏自己的主程序里基本都带 256 的原生图标 —— 顺着 appid 摸到安装目录去取
            try
            {
                Image steamIcon = FromSteamGame(path, ico0, size);
                if (steamIcon != null) return steamIcon;
            }
            catch { }

            string ico = ico0;
            if (string.IsNullOrEmpty(ico) || !File.Exists(ico)) return null;

            int idx = 0;
            string sIdx = IniValue(path, "IconIndex");
            if (sIdx != null) { int tmp; if (int.TryParse(sIdx.Trim(), out tmp)) idx = tmp; }

            int want = NativeIcoSize(ico, size);
            IntPtr[] ph = new IntPtr[1];
            IntPtr[] pid = new IntPtr[1];
            int got = PrivateExtractIcons(ico, idx, want, want, ph, pid, 1, 0);
            if (got <= 0 || ph[0] == IntPtr.Zero) return null;
            try
            {
                using (Icon ic = Icon.FromHandle(ph[0]))
                {
                    Bitmap raw = ic.ToBitmap();
                    Image norm = Fit(raw, size);
                    if (Coverage(norm) < 0.02) { norm.Dispose(); return null; }
                    return norm;
                }
            }
            finally { try { DestroyIcon(ph[0]); } catch { } }
        }

        // ---------------------------------------------------------- Steam 游戏
        // .url 里的 URL 是 steam://rungameid/<appid>，IconFile 在 <Steam>\steam\games\xxx.ico。
        // 顺着 appid 读 appmanifest_<appid>.acf 拿到安装目录，再从里面挑一颗“图标最满”的 exe：
        // 同分时目录越浅越优先（主程序一般在根目录），名字贴近安装目录名的再加分。
        private static Image FromSteamGame(string urlFile, string iconFile, int size)
        {
            string url = IniValue(urlFile, "URL");
            if (string.IsNullOrEmpty(url)) return null;

            int at = url.IndexOf("rungameid/", StringComparison.OrdinalIgnoreCase);
            if (at < 0) return null;
            int id;
            string num = url.Substring(at + 10).Trim().TrimEnd('/');
            if (!int.TryParse(num, out id) || id <= 0) return null;

            if (string.IsNullOrEmpty(iconFile)) return null;

            // 这颗 ico 自己就带 128 以上大图的话，没必要再去翻游戏目录（翻目录 + 逐个提图标是要花时间的）
            if (NativeIcoSize(iconFile, size) >= 128) return null;

            string gamesDir = Path.GetDirectoryName(iconFile);
            if (string.IsNullOrEmpty(gamesDir)) return null;

            // IconFile 在 <Steam>\steam\games\ 下面，而 steamapps 通常和 steam 目录同级，
            // 所以从 games 的上一级、上两级各试一次，哪个下面有 steamapps 就用哪个
            string steamRoot = null;
            string up = Path.GetDirectoryName(gamesDir);
            for (int i = 0; i < 2 && !string.IsNullOrEmpty(up); i++)
            {
                if (Directory.Exists(Path.Combine(up, "steamapps"))) { steamRoot = up; break; }
                up = Path.GetDirectoryName(up);
            }
            if (steamRoot == null) return null;

            string acf = Path.Combine(steamRoot, "steamapps", "appmanifest_" + id + ".acf");
            if (!File.Exists(acf)) return null;
            string inst = AcfValue(acf, "installdir");
            if (string.IsNullOrEmpty(inst)) return null;
            string gameDir = Path.Combine(steamRoot, "steamapps", "common", inst);
            if (!Directory.Exists(gameDir)) return null;

            string token = inst.ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("'", "");
            List<string> exes = new List<string>();
            try
            {
                foreach (string e in Directory.GetFiles(gameDir, "*.exe", SearchOption.AllDirectories))
                {
                    string n = Path.GetFileNameWithoutExtension(e).ToLowerInvariant();
                    // 崩溃收集器 / 安装器 / 运行库 / 专用服务器都不是“这张脸”
                    if (n.Contains("unins") || n.Contains("crash") || n.Contains("report")
                        || n.Contains("vcredist") || n.Contains("redist") || n.Contains("setup")
                        || n.Contains("server") || n.Contains("helper") || n.Contains("prereq")
                        || n.Contains("installer")) continue;
                    exes.Add(e);
                    if (exes.Count >= 120) break;
                }
            }
            catch { }
            if (exes.Count == 0) return null;

            string bestExe = null;
            double bestScore = double.MinValue;
            // 先按“便宜信号”排一遍：目录浅的优先（主程序一般在根目录）、名字贴安装目录名的优先、
            // 体量小的优先。排完只对前几个去提图标，免得为了一个图标把几十个 exe 都读一遍
            exes.Sort(delegate(string a, string b)
            {
                int da = a.Substring(gameDir.Length).TrimStart('\\').Split('\\').Length;
                int db = b.Substring(gameDir.Length).TrimStart('\\').Split('\\').Length;
                if (da != db) return da - db;
                bool ta = Path.GetFileNameWithoutExtension(a).ToLowerInvariant().Replace("_", "").Replace(" ", "").StartsWith(token);
                bool tb = Path.GetFileNameWithoutExtension(b).ToLowerInvariant().Replace("_", "").Replace(" ", "").StartsWith(token);
                if (ta != tb) return ta ? -1 : 1;
                try { return new FileInfo(a).Length.CompareTo(new FileInfo(b).Length); }
                catch { return 0; }
            });

            int probe = Math.Min(exes.Count, 6);
            for (int i = 0; i < probe; i++)
            {
                string e = exes[i];
                IntPtr[] ph = new IntPtr[1];
                IntPtr[] pid = new IntPtr[1];
                int got = PrivateExtractIcons(e, 0, 256, 256, ph, pid, 1, 0);
                if (got <= 0 || ph[0] == IntPtr.Zero) continue;
                double cov = 0;
                try
                {
                    using (Icon ic = Icon.FromHandle(ph[0]))
                    {
                        Bitmap raw = ic.ToBitmap();
                        cov = Coverage(raw);
                        raw.Dispose();
                    }
                }
                catch { cov = 0; }
                finally { try { DestroyIcon(ph[0]); } catch { } }

                if (cov > bestScore) { bestScore = cov; bestExe = e; }
                if (cov >= 0.90) break;      // 已经是一颗“铺满画布”的正规图标，不用再往后试了
            }
            if (bestExe == null) return null;

            IntPtr[] ph2 = new IntPtr[1];
            IntPtr[] pid2 = new IntPtr[1];
            int got2 = PrivateExtractIcons(bestExe, 0, 256, 256, ph2, pid2, 1, 0);
            if (got2 <= 0 || ph2[0] == IntPtr.Zero) return null;
            try { Log.Write("steam icon " + id + " <- " + Path.GetFileName(bestExe)); } catch { }
            try
            {
                using (Icon ic = Icon.FromHandle(ph2[0]))
                {
                    Bitmap raw = ic.ToBitmap();
                    Image norm = Fit(raw, size);
                    if (Coverage(norm) < 0.02) { norm.Dispose(); return null; }
                    return norm;
                }
            }
            finally { try { DestroyIcon(ph2[0]); } catch { } }
        }

        // 从 Valve 的 .acf（VDF 文本）里取一个键的值：形如  "installdir"		"Deep Rock Galactic"
        private static string AcfValue(string file, string key)
        {
            try
            {
                string text = File.ReadAllText(file);
                string pat = "\"" + key + "\"";
                int i = text.IndexOf(pat, StringComparison.OrdinalIgnoreCase);
                if (i < 0) return null;
                int q1 = text.IndexOf('"', i + pat.Length);
                if (q1 < 0) return null;
                int q2 = text.IndexOf('"', q1 + 1);
                if (q2 < 0) return null;
                return text.Substring(q1 + 1, q2 - q1 - 1);
            }
            catch { }
            return null;
        }

        // 读 .ico 头，挑一个“最接近但不超过 256”的原生尺寸：
        // 明明只有 32px 的图标，硬要 256 出来就是一团糊的色块 —— 那正是“单色色块”的另一个来源
        private static int NativeIcoSize(string file, int size)
        {
            try
            {
                using (FileStream fs = File.OpenRead(file))
                {
                    byte[] h = new byte[6];
                    if (fs.Read(h, 0, 6) != 6) return 256;
                    if (h[0] != 0 || h[1] != 0 || h[2] != 1 || h[3] != 0) return 256;   // 不是 .ico（可能是 dll/exe）
                    int n = h[4] | (h[5] << 8);
                    int best = 0;
                    byte[] e = new byte[16];
                    for (int i = 0; i < n; i++)
                    {
                        if (fs.Read(e, 0, 16) != 16) break;
                        int w = e[0] == 0 ? 256 : e[0];
                        if (w > best) best = w;
                    }
                    if (best <= 0) return 256;
                    return best > 256 ? 256 : best;
                }
            }
            catch { return 256; }
        }

        private static string IniValue(string path, string key)
        {
            try
            {
                foreach (string line in File.ReadAllLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (line.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                        return line.Substring(eq + 1).Trim();
                }
            }
            catch { }
            return null;
        }

        // ---------------------------------------------------------- shell 图像列表
        private static Image FromShellList(string path, int size)
        {
            SHFILEINFO sfi = new SHFILEINFO();
            IntPtr res = SHGetFileInfo(path, 0, ref sfi, (uint)Marshal.SizeOf(typeof(SHFILEINFO)), SHGFI_SYSICONINDEX);
            if (res == IntPtr.Zero || sfi.iIcon < 0) return null;

            Image best = null;
            double bestCov = -1;

            // 4=jumbo(256) 2=48 0=32：先看大图，只有大图“基本是空画布”时才让位给小图
            int[] kinds = new int[] { 4, 2, 0 };
            for (int k = 0; k < kinds.Length; k++)
            {
                IntPtr hIcon = IntPtr.Zero;
                try
                {
                    Guid iid = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");
                    IImageList il;
                    if (SHGetImageList(kinds[k], ref iid, out il) != 0 || il == null) continue;
                    if (il.GetIcon(sfi.iIcon, ILD_TRANSPARENT, ref hIcon) != 0 || hIcon == IntPtr.Zero) continue;

                    Bitmap raw;
                    using (Icon ic = Icon.FromHandle(hIcon)) raw = ic.ToBitmap();
                    double cov = Coverage(raw);          // 先用“原始画布”的覆盖率判断这一档值不值得用
                    if (cov > bestCov)
                    {
                        Image norm = Fit(raw, size);
                        bestCov = cov;
                        if (best != null) best.Dispose();
                        best = norm;
                    }
                }
                catch { }
                finally
                {
                    if (hIcon != IntPtr.Zero) { try { DestroyIcon(hIcon); } catch { } }
                }
            }

            if (best != null && bestCov >= 0.02) return best;
            if (best != null) best.Dispose();
            return null;
        }

        // 不透明像素占全部像素的比例（轮廓类图标覆盖率天生低，只是用来区分“有没有东西”）
        private static double Coverage(Image img)
        {
            if (img == null) return 0;
            Bitmap bmp = img as Bitmap;
            bool owned = false;
            if (bmp == null) { bmp = new Bitmap(img); owned = true; }
            try
            {
                Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
                System.Drawing.Imaging.BitmapData bd = bmp.LockBits(rect,
                    System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    int stride = bd.Stride, w = bmp.Width, h = bmp.Height;
                    byte[] buf = new byte[stride * h];
                    Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                    int hit = 0, tot = 0;
                    for (int y = 0; y < h; y++)
                    {
                        int row = y * stride;
                        for (int x = 0; x < w; x++)
                        {
                            tot++;
                            if (buf[row + x * 4 + 3] >= 64) hit++;
                        }
                    }
                    return tot == 0 ? 0 : hit / (double)tot;
                }
                finally { bmp.UnlockBits(bd); }
            }
            catch { return 0; }
            finally { if (owned) bmp.Dispose(); }
        }

        // 先裁掉四周空白（大画布里塞了一颗小图标时，这一步能把它救回正常大小），再缩放到目标尺寸
        // 对“整块不透明的浅色/深色方片”图标（豆包、QQ 这种白底方片 + 中间一张图），
        // 还会再按“抠掉纯色底”取一次景：不然圆盘一裁，中间那张图只占半个图标，看着就是一团白/一块糊
        private static Image Fit(Bitmap src, int size)
        {
            Rectangle box = new Rectangle(0, 0, src.Width, src.Height);
            try
            {
                Rectangle content = AlphaBounds(src);
                Color field = Color.Empty;
                Rectangle inner = Rectangle.Empty;

                // 只有“几乎填满整个画布、而且边框是接近纯白/纯黑的一色”才算方片图标
                if (Coverage(src) >= 0.82)
                {
                    field = BorderColor(src);
                    if (IsFlatField(field)) inner = FieldBounds(src, field, 92);
                }

                Rectangle take = content;
                if (inner.Width > 0 && inner.Height > 0)
                {
                    double innerArea = inner.Width * (double)inner.Height / (src.Width * (double)src.Height);

                    // 白/黑方片里还垫着一整块品牌色的（豆包那张天蓝圆底）：把卡的白底直接刷成这个品牌色，
                    // 整张卡原样铺进圆盘，圆盘里就是这一整块纯色，没有任何“垫出来的一圈”。
                    // 头像是卡里原本的比例（缩小靠取景，不靠缩图），QQ 那种脚踩到边的构图同理保留
                    Color alt = PlateAlt(src, field);
                    if (alt != Color.Empty)
                        return PlateTint(src, size, field, alt, Rectangle.Empty, 0.86f);

                    // 其余方片图标：整张卡原样铺进圆盘。卡的白角本来就落在圆外，
                    // 圆盘里剩下的是卡自己的底色，就等于一整块纯色底
                    if (innerArea >= 0.40) return Normalize(src, size, new Rectangle(0, 0, src.Width, src.Height));
                    if (innerArea >= 0.20) take = inner;
                }
                else if (take.Width > 0 && take.Height > 0 &&
                         !(take.Width < src.Width * 0.92 || take.Height < src.Height * 0.92))
                {
                    return Normalize(src, size, box);   // 内容本来就铺满画布，不用裁
                }

                if (take.Width > 0 && take.Height > 0)
                {
                    int grow = Math.Max(1, Math.Min(take.Width, take.Height) / 12);
                    take.Inflate(grow, grow);
                    box = Rectangle.Intersect(box, take);
                    if (box.Width <= 0 || box.Height <= 0) box = new Rectangle(0, 0, src.Width, src.Height);
                }
            }
            catch (Exception ex) { try { Log.Write("fit err " + ex.GetType().Name + ": " + ex.Message); } catch { } }
            return Normalize(src, size, box);
        }

        // 方片图标里的“副色”：白卡/黑卡中间通常还垫着一整块品牌底色（豆包那张天蓝圆底）。
        // 跳过和卡片底色相近的像素，统计占比最大的那种颜色；占比够大且确实是个彩色才算数，
        // 否则（QQ 那种白卡上只有一只企鹅）返回 Empty，继续按卡片底色做底
        private static Color PlateAlt(Bitmap bmp, Color plate)
        {
            try
            {
                Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
                System.Drawing.Imaging.BitmapData bd = bmp.LockBits(rect,
                    System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    int stride = bd.Stride, w = bmp.Width, h = bmp.Height;
                    byte[] buf = new byte[stride * h];
                    Marshal.Copy(bd.Scan0, buf, 0, buf.Length);

                    Dictionary<int, int> hist = new Dictionary<int, int>();
                    Dictionary<int, int[]> sum = new Dictionary<int, int[]>();
                    long total = 0;
                    for (int y = 0; y < h; y++)
                    {
                        int row = y * stride;
                        for (int x = 0; x < w; x++)
                        {
                            int i = row + x * 4;
                            if (buf[i + 3] < 200) continue;
                            int b = buf[i], g = buf[i + 1], r = buf[i + 2];
                            if (Math.Abs(r - plate.R) + Math.Abs(g - plate.G) + Math.Abs(b - plate.B) <= 45) continue;
                            int key = (r / 16) * 256 + (g / 16) * 16 + (b / 16);
                            int n; hist.TryGetValue(key, out n); hist[key] = n + 1;
                            int[] s; if (!sum.TryGetValue(key, out s)) { s = new int[3]; sum[key] = s; }
                            s[0] += r; s[1] += g; s[2] += b;
                            total++;
                        }
                    }
                    if (total == 0) return Color.Empty;

                    int bestKey = -1, bestN = 0;
                    foreach (KeyValuePair<int, int> kv in hist)
                        if (kv.Value > bestN) { bestN = kv.Value; bestKey = kv.Key; }
                    if (bestKey < 0 || bestN / (double)total < 0.25) return Color.Empty;

                    int[] ss = sum[bestKey];
                    int cr = ss[0] / bestN, cg = ss[1] / bestN, cb = ss[2] / bestN;
                    int lo = Math.Min(cr, Math.Min(cg, cb)), hi = Math.Max(cr, Math.Max(cg, cb));
                    if (hi - lo < 35) return Color.Empty;        // 灰黑灰白不算品牌色
                    if (hi >= 250 && lo >= 240) return Color.Empty;
                    return Color.FromArgb(cr, cg, cb);
                }
                finally { bmp.UnlockBits(bd); }
            }
            catch { return Color.Empty; }
        }

        // 把“和卡片底色相连的那一整片底色”刷成 fill：从四边往里泛洪，只吃颜色相近的像素，
        // 头像里的白色高光不会被误伤。然后铺一块纯色底、按 crop 取景铺满圆盘。
        // scale 是取景缩放：小于 1 时头像会小一圈，缩出来的那一圈是同色底，看不出痕迹
        private static Image PlateTint(Bitmap src, int size, Color plate, Color fill, Rectangle crop, float scale)
        {
            int w = src.Width, h = src.Height;
            Bitmap tinted = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(tinted))
                g.DrawImage(src, new Rectangle(0, 0, w, h), new Rectangle(0, 0, w, h), GraphicsUnit.Pixel);

            Rectangle rect = new Rectangle(0, 0, w, h);
            System.Drawing.Imaging.BitmapData bd = tinted.LockBits(rect,
                System.Drawing.Imaging.ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                int stride = bd.Stride;
                byte[] buf = new byte[stride * h];
                Marshal.Copy(bd.Scan0, buf, 0, buf.Length);

                bool[] seen = new bool[w * h];
                Stack<int> st = new Stack<int>();
                for (int x = 0; x < w; x++) { st.Push(x); st.Push((h - 1) * w + x); }
                for (int y = 0; y < h; y++) { st.Push(y * w); st.Push(y * w + w - 1); }

                while (st.Count > 0)
                {
                    int p = st.Pop();
                    if (seen[p]) continue;
                    seen[p] = true;
                    int x = p % w, y = p / w;
                    int i = y * stride + x * 4;
                    if (buf[i + 3] < 8) continue;        // 透明角：本来就该露出底色，不用刷
                    int b = buf[i], g = buf[i + 1], r = buf[i + 2];
                    // 从四边往里泛洪，“卡底白”和“卡里那块品牌色”都算背景（两者交界处有抗锯齿过渡，
                    // 单认一种会在圆里留一道白弧）。人像内部的白色高光不连边，不会被吃掉
                    int dPlate = Math.Abs(r - plate.R) + Math.Abs(g - plate.G) + Math.Abs(b - plate.B);
                    int dFill = Math.Abs(r - fill.R) + Math.Abs(g - fill.G) + Math.Abs(b - fill.B);
                    if (dPlate > 45 && dFill > 45) continue;

                    buf[i] = (byte)fill.B; buf[i + 1] = (byte)fill.G; buf[i + 2] = (byte)fill.R; buf[i + 3] = 255;

                    if (x > 0 && !seen[p - 1]) st.Push(p - 1);
                    if (x < w - 1 && !seen[p + 1]) st.Push(p + 1);
                    if (y > 0 && !seen[p - w]) st.Push(p - w);
                    if (y < h - 1 && !seen[p + w]) st.Push(p + w);
                }
                Marshal.Copy(buf, 0, bd.Scan0, buf.Length);

                // 把“和底色几乎一样”的像素全部压成同一个值：原图标底色往往带一层渐变/内发光，
                // 直接留着，圆盘上就会看出深浅不一的圈。人像本身和底色差得远，不受影响
                int loose = 0;
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int i = row + x * 4;
                        int d = Math.Abs(buf[i + 2] - fill.R) + Math.Abs(buf[i + 1] - fill.G) + Math.Abs(buf[i] - fill.B);
                        if (d > 40) continue;
                        buf[i] = (byte)fill.B; buf[i + 1] = (byte)fill.G; buf[i + 2] = (byte)fill.R; buf[i + 3] = 255;
                        loose++;
                    }
                }
                Marshal.Copy(buf, 0, bd.Scan0, buf.Length);

                // 主体（头像/logo）的包围盒：和刚刷上的纯色底差得多的像素就是主体。
                // 卡里那圈原本的浅蓝和 fill 几乎同色，会被一起跳过，只框住人像本身
                int x0 = w, y0 = h, x1 = -1, y1 = -1;
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int i = row + x * 4;
                        if (buf[i + 3] < 160) continue;
                        int d = Math.Abs(buf[i + 2] - fill.R) + Math.Abs(buf[i + 1] - fill.G) + Math.Abs(buf[i] - fill.B);
                        if (d <= 45) continue;
                        if (x < x0) x0 = x; if (x > x1) x1 = x;
                        if (y < y0) y0 = y; if (y > y1) y1 = y;
                    }
                }
                if (x1 >= x0) crop = new Rectangle(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
            }
            finally { tinted.UnlockBits(bd); }

            // 底部那一截还有多高是纯底色：人像被切成平口、下面又垫着一层底色的，就是它。
            // 这段留着，圆盘底部就会出现“肩膀悬空、脚下一圈蓝”的怪样
            int dip = 0;
            {
                System.Drawing.Imaging.BitmapData b2 = tinted.LockBits(new Rectangle(0, 0, w, h),
                    System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    int st2 = b2.Stride;
                    byte[] bb = new byte[st2 * h];
                    Marshal.Copy(b2.Scan0, bb, 0, bb.Length);
                    for (int y = h - 1; y >= 0; y--)
                    {
                        int row = y * st2; bool hit = false;
                        for (int x = 0; x < w; x++)
                        {
                            int i = row + x * 4;
                            if (bb[i + 3] < 160) continue;
                            int d = Math.Abs(bb[i + 2] - fill.R) + Math.Abs(bb[i + 1] - fill.G) + Math.Abs(bb[i] - fill.B);
                            if (d > 40) { hit = true; break; }
                        }
                        if (hit) break;
                        dip++;
                    }
                }
                finally { tinted.UnlockBits(b2); }
            }
            // 一大半都是底色（整个卡就是一块纯色、主体在中间）就不算“平口切”，别乱挪
            if (dip > h / 9) dip = 0;

            Bitmap outBmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(outBmp))
            {
                g.Clear(fill);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;

                // 整张卡一比一铺进圆盘（缩放只做一次），再把主体整体下移“平口的厚度”，
                // 让切面正好落在圆盘底边上 —— 看上去就是肩/身被圆盘切掉，而不是飘在半空
                float s = Math.Min(size / (float)w, size / (float)h);
                float dw = w * s, dh = h * s;
                float dx = (size - dw) / 2f, dy = dip * s;
                g.DrawImage(tinted, new RectangleF(dx, dy, dw, dh), new RectangleF(0, 0, w, h), GraphicsUnit.Pixel);
            }
            tinted.Dispose();
            return outBmp;
        }

        // 边框主色：先取四个角块的平均色（方片图标的“底色”只在角上露出来，中间都被主体盖住了），
        // 角上取不到足够不透明像素时退回“最外两圈”的老办法
        private static Color BorderColor(Bitmap bmp)
        {
            try
            {
                int blk = bmp.Width / 8;
                if (blk < 8) blk = 8;
                long cr = 0, cg = 0, cb = 0; int cn = 0;
                int[] xs = { 0, bmp.Width - blk };
                int[] ys = { 0, bmp.Height - blk };
                foreach (int y0 in ys)
                    foreach (int x0 in xs)
                        for (int y = y0; y < y0 + blk; y++)
                            for (int x = x0; x < x0 + blk; x++)
                            {
                                int argb = bmp.GetPixel(x, y).ToArgb();
                                int al = (argb >> 24) & 0xFF;
                                if (al < 200) continue;
                                cb += argb & 0xFF; cg += (argb >> 8) & 0xFF; cr += (argb >> 16) & 0xFF; cn++;
                            }
                if (cn >= blk * blk)
                    return Color.FromArgb((int)(cr / cn), (int)(cg / cn), (int)(cb / cn));

                Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
                System.Drawing.Imaging.BitmapData bd = bmp.LockBits(rect,
                    System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    int stride = bd.Stride, w = bmp.Width, h = bmp.Height;
                    byte[] buf = new byte[stride * h];
                    Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                    long r = 0, g = 0, b = 0; int n = 0;
                    for (int y = 0; y < h; y++)
                    {
                        if (y > 1 && y < h - 2) continue;
                        int row = y * stride;
                        for (int x = 0; x < w; x++)
                        {
                            int i = row + x * 4;
                            if (buf[i + 3] < 200) continue;
                            b += buf[i]; g += buf[i + 1]; r += buf[i + 2]; n++;
                        }
                    }
                    if (n == 0) return Color.Empty;
                    return Color.FromArgb((int)(r / n), (int)(g / n), (int)(b / n));
                }
                finally { bmp.UnlockBits(bd); }
            }
            catch { return Color.Empty; }
        }

        // 接近纯白或纯黑的一色底才做“抠底取景”：彩色底的图标（微信、哔哩哔哩）本来就是整块图，
        // 按底色抠会把中间的图形裁得七零八落
        private static bool IsFlatField(Color c)
        {
            if (c == Color.Empty) return false;
            int lo = Math.Min(c.R, Math.Min(c.G, c.B)), hi = Math.Max(c.R, Math.Max(c.G, c.B));
            return lo >= 225 || hi <= 40;
        }

        // 把“和底色差得不多”的像素当背景，取剩下的内容包围盒
        private static Rectangle FieldBounds(Bitmap bmp, Color field, int tol)
        {
            try
            {
                Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
                System.Drawing.Imaging.BitmapData bd = bmp.LockBits(rect,
                    System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    int stride = bd.Stride, w = bmp.Width, h = bmp.Height;
                    byte[] buf = new byte[stride * h];
                    Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                    int x0 = w, y0 = h, x1 = -1, y1 = -1;
                    for (int y = 0; y < h; y++)
                    {
                        int row = y * stride;
                        for (int x = 0; x < w; x++)
                        {
                            int i = row + x * 4;
                            if (buf[i + 3] < 128) continue;
                            int d = Math.Abs(buf[i + 2] - field.R) + Math.Abs(buf[i + 1] - field.G) + Math.Abs(buf[i] - field.B);
                            if (d <= tol) continue;
                            if (x < x0) x0 = x;
                            if (x > x1) x1 = x;
                            if (y < y0) y0 = y;
                            if (y > y1) y1 = y;
                        }
                    }
                    if (x1 < x0 || y1 < y0) return Rectangle.Empty;
                    return new Rectangle(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
                }
                finally { bmp.UnlockBits(bd); }
            }
            catch { return Rectangle.Empty; }
        }

        private static Rectangle AlphaBounds(Bitmap bmp)
        {
            try
            {
                Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
                System.Drawing.Imaging.BitmapData bd = bmp.LockBits(rect,
                    System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    int stride = bd.Stride, w = bmp.Width, h = bmp.Height;
                    byte[] buf = new byte[stride * h];
                    Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                    int x0 = w, y0 = h, x1 = -1, y1 = -1;
                    for (int y = 0; y < h; y++)
                    {
                        int row = y * stride;
                        for (int x = 0; x < w; x++)
                        {
                            if (buf[row + x * 4 + 3] < 16) continue;
                            if (x < x0) x0 = x;
                            if (x > x1) x1 = x;
                            if (y < y0) y0 = y;
                            if (y > y1) y1 = y;
                        }
                    }
                    if (x1 < x0 || y1 < y0) return Rectangle.Empty;
                    return new Rectangle(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
                }
                finally { bmp.UnlockBits(bd); }
            }
            catch { return Rectangle.Empty; }
        }

        // 兜底占位：文件名首字 + 由名字散列出来的底色，至少一眼能认出是哪个快捷方式
        private static Image LetterGlyph(string path, int size)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(name)) name = Path.GetFileName(path);
            string ch = name.Length > 0 ? name.Substring(0, 1) : "?";

            Bitmap bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

                int hh = 0;
                foreach (char c in name) hh = (hh * 31 + c) & 0x7fffffff;
                Color bg = HueColor(hh % 360, 0.42f, 0.52f);

                using (GraphicsPath p = Gfx.Circle(new RectangleF(0.5f, 0.5f, size - 1f, size - 1f)))
                using (SolidBrush b = new SolidBrush(bg))
                    g.FillPath(b, p);

                using (Font f = new Font("Microsoft YaHei UI", size * 0.42f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    using (SolidBrush fb = new SolidBrush(Color.FromArgb(243, 255, 255, 255)))
                        g.DrawString(ch, f, fb, new RectangleF(0f, 0f, size, size), sf);
                }
            }
            return bmp;
        }

        internal static Color HueColor(int hue, float s, float l)
        {
            float c = (1f - Math.Abs(2f * l - 1f)) * s;
            float x = c * (1f - Math.Abs((hue / 60f) % 2f - 1f));
            float m = l - c / 2f;
            float r, g, b;
            if (hue < 60) { r = c; g = x; b = 0f; }
            else if (hue < 120) { r = x; g = c; b = 0f; }
            else if (hue < 180) { r = 0f; g = c; b = x; }
            else if (hue < 240) { r = 0f; g = x; b = c; }
            else if (hue < 300) { r = x; g = 0f; b = c; }
            else { r = c; g = 0f; b = x; }
            return Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((b + m) * 255));
        }

        private static Image Normalize(Bitmap src, int size, Rectangle box)
        {
            int box2 = size;
            Bitmap bmp = new Bitmap(box2, box2, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            Graphics g = Graphics.FromImage(bmp);
            g.Clear(Color.Transparent);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;

            // 裁出来的内容按短边取正方形，保持图标本身的比例不变形
            int side = Math.Min(box.Width, box.Height);
            int cx = box.X + (box.Width - side) / 2;
            int cy = box.Y + (box.Height - side) / 2;
            Rectangle srcRect = new Rectangle(cx, cy, side, side);
            g.DrawImage(src, new Rectangle(0, 0, box2, box2), srcRect, GraphicsUnit.Pixel);
            g.Dispose();
            src.Dispose();
            return bmp;
        }
    }

    // ---------------------------------------------------------------- 圆盘缓存
    // 同一个快捷方式同一尺寸/皮肤的圆盘只烘一次：往栏里再加一颗图标时，其余几十颗
    // 不需要重新读图标、重新 4×4 超采样，重载从「一秒多」降到「几毫秒」。
    // key 里带文件修改时间，快捷方式被改过（换了图标）会自动重烘。
    internal static class DiscCache
    {
        private static readonly Dictionary<string, Bitmap> _map =
            new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        private static readonly object _lk = new object();

        public static string Key(string path, int size, bool mac)
        {
            string tail = "|" + size + "|" + (mac ? 1 : 0);
            try
            {
                FileInfo fi = new FileInfo(path);
                return path + tail + "|" + fi.LastWriteTimeUtc.Ticks + "|" + fi.Length;
            }
            catch { return path + tail; }
        }

        public static Bitmap GetOrAdd(string key, Func<Bitmap> make)
        {
            lock (_lk)
            {
                Bitmap hit;
                if (_map.TryGetValue(key, out hit) && hit != null) return hit;
            }

            Bitmap nb = make();
            if (nb == null) return null;

            lock (_lk)
            {
                Bitmap ex;
                if (_map.TryGetValue(key, out ex) && ex != null) { nb.Dispose(); return ex; }
                _map[key] = nb;
                return nb;
            }
        }

        // 只留当前尺寸/皮肤的条目：换过尺寸后旧图没人引用了，正好清掉
        public static void Prune(int size, bool mac)
        {
            string tail = "|" + size + "|" + (mac ? 1 : 0) + "|";
            lock (_lk)
            {
                List<string> dead = null;
                foreach (string k in _map.Keys)
                {
                    if (k.IndexOf(tail, StringComparison.Ordinal) < 0)
                    {
                        if (dead == null) dead = new List<string>();
                        dead.Add(k);
                    }
                }
                if (dead == null) return;
                foreach (string k in dead)
                {
                    Bitmap b;
                    if (_map.TryGetValue(k, out b) && b != null) { try { b.Dispose(); } catch { } }
                    _map.Remove(k);
                }
            }
        }
    }
}




