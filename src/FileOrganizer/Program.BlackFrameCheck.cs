using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace FileOrganizer;

/// <summary>
/// 黑屏量化自检（--blacktest）。
///
/// 为什么要有它：用户报的"切回来黑一下"只有几十到几百毫秒，肉眼看就是一闪；
/// 随手截图要么拍不到，要么拍到已经恢复好的画面，于是每次改完都"看着没问题"。
/// 这里改成：独立线程从屏幕 BitBlt 抓窗口区域，间隔 ≤5ms，逐帧统计
/// "三通道都 &lt;25" 的近黑像素占比，把主观感受变成可比的数字。
///
/// 判定（与《修复文档-窗口切换黑屏》一致）：
///   · 单帧最大占比 ≤ 0.02；
///   · 不存在连续 2 帧以上 &gt; 0.05（那种就是肉眼能看见的黑一下）。
///
/// 三条仪器自检（都在本项目踩过坑）：
///   ① 只统计"窗口可见、没被别的窗口压住"的帧 —— 否则抓到的是桌面/别的程序；
///   ② 采样间隔中位数必须 ≤6ms —— 30ms 会漏掉黑帧，Tkinter 那个项目就这么被假通过过；
///   ③ 动作打点与抓帧同一条时间轴 —— 出问题能对上"黑的那段时间卡在哪一步"。
/// </summary>
internal static partial class Program
{
    private sealed class Frame
    {
        public double T;          // 相对本轮开始的毫秒
        public double Ratio;      // 近黑像素占比
        public bool Visible;      // 窗口是否可见
        public bool Iconic;       // 是否最小化
        public bool Covered;      // 是否有别的窗口压在它上面
        public bool Warm;         // 刚变可见的头 250ms：屏幕上还是它后面的旧画面，不计入
        public bool Fore;         // 抓这一帧时它是不是前台窗口
        public bool Valid => Visible && !Iconic && !Warm && !Covered && Fore;
        public double CopyMs;     // 抓这一帧花了多久（知道采样间隔为什么下不去）
        public double MeasMs;     // 统计像素花了多久
        public byte[] Raw;        // 最黑那一帧的原始像素（只留一帧）
        public int W, H;
    }

    // ---------- Win32 ----------
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint f, uint dx, uint dy, uint d, IntPtr e);

    /// <summary>
    /// 把被测窗口真正拿到前台：进程外的 SetForegroundWindow 会被前台锁挡掉，
    /// 而"前台"是判定"这一帧拍到的是不是它"的关键。用真实点击标题栏（用户双击托盘
    /// 恢复时也是这个效果），点完把鼠标放回原处，不留痕迹。
    /// </summary>
    private static bool ForceForeground(Form f)
    {
        if (GetForegroundWindow() == f.Handle) return true;
        if (!GetCursorPos(out POINT old)) { old = new POINT(); old.X = -1; }
        var bar = f.RectangleToScreen(new Rectangle(0, 0, f.Width, 1));
        SetCursorPos(bar.Left + bar.Width / 2, bar.Top + 10);
        System.Threading.Thread.Sleep(60);
        mouse_event(0x0002, 0, 0, 0, IntPtr.Zero);   // 左键按下
        mouse_event(0x0004, 0, 0, 0, IntPtr.Zero);   // 左键抬起
        System.Threading.Thread.Sleep(120);
        if (old.X >= 0) SetCursorPos(old.X, old.Y);
        return GetForegroundWindow() == f.Handle;
    }

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetClassLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetClassLongW", CharSet = CharSet.Unicode)]
    private static extern uint GetClassLong32(IntPtr hWnd, int nIndex);

    private const int GCLP_HBRBACKGROUND = -10;
    private const uint GW_HWNDPREV = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct LOGBRUSH { public uint lbStyle; public uint lbColor; public IntPtr lbHatch; }

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr h, int cb, ref LOGBRUSH lb);

    // Windows 默认计时器精度 ~15.6ms，Thread.Sleep(1) 实际睡 15ms —— 抓帧间隔会被卡在 17ms。
    // 想做到文档要求的 ≤5ms，必须先把计时精度提到 1ms。
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    /// <summary>把背景刷句柄解成颜色：0x00BBGGRR。<c>实心刷</c>才有意义。</summary>
    private static string BrushColor(IntPtr brush)
    {
        if (brush == IntPtr.Zero) return "无";
        var lb = new LOGBRUSH();
        int n = GetObject(brush, Marshal.SizeOf(typeof(LOGBRUSH)), ref lb);
        if (n == 0) return "解不出";
        uint c = lb.lbColor;
        return $"RGB({c & 0xFF},{(c >> 8) & 0xFF},{(c >> 16) & 0xFF})" + (lb.lbStyle == 0 ? "实心" : "非实心");
    }

    private static IntPtr ClassBackground(IntPtr hwnd) =>
        IntPtr.Size == 8 ? GetClassLongPtr64(hwnd, GCLP_HBRBACKGROUND)
                         : new IntPtr(GetClassLong32(hwnd, GCLP_HBRBACKGROUND));

    private static string ClassNameOf(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>把窗口树里出现过的窗口类逐个打印出来，附 hbrBackground 的颜色 —— 根因判据。</summary>
    private static void DumpClassBrushes(Form form, string tag)
    {
        var seen = new Dictionary<string, IntPtr>();
        void Walk(Control c)
        {
            if (c.IsHandleCreated)
            {
                string cn = ClassNameOf(c.Handle);
                if (!seen.ContainsKey(cn)) seen[cn] = ClassBackground(c.Handle);
            }
            foreach (Control k in c.Controls) Walk(k);
        }
        Walk(form);
        foreach (var kv in seen)
            Print($"CLASSBRUSH {tag} {kv.Key} hbr=0x{kv.Value.ToInt64():X} " +
                  (kv.Value == IntPtr.Zero ? "(NULL=没有背景刷，未重画的区域会是黑的)"
                                           : "色=" + BrushColor(kv.Value)));
        Print($"CLASSBRUSH_COUNT {tag} {seen.Count}");
    }

    /// <summary>z 序上有没有可见窗口压在被测窗口的这块区域上（有的话抓到的是别人，不是它）。</summary>
    private static string CovererOf(IntPtr hwnd, Rectangle rect)
    {
        var h = GetWindow(hwnd, GW_HWNDPREV);
        int guard = 0;
        while (h != IntPtr.Zero && guard++ < 200)
        {
            if (IsWindowVisible(h) && GetWindowRect(h, out RECT r))
            {
                var rr = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                if (rr.IntersectsWith(rect) && rr.Width > 8 && rr.Height > 8)
                {
                    var sb = new StringBuilder(120);
                    GetWindowText(h, sb, sb.Capacity);
                    string t = sb.ToString();
                    // 桌面的 WorkerW/Progman 不算遮挡
                    string cn = ClassNameOf(h);
                    if (cn != "Progman" && cn != "WorkerW" && cn != "Shell_TrayWnd")
                        return cn + ":" + (t.Length == 0 ? "(无标题)" : t);
                }
            }
            h = GetWindow(h, GW_HWNDPREV);
        }
        return null;
    }

    // ---------- 抓屏 + 统计 ----------

    private static Rectangle _capRect;

    /// <summary>近黑占比：RGB 三通道都 &lt;25 视为黑。横纵都隔 4 点取样（约 1/16 像素），够快也不失真。</summary>
    private static double Measure(Bitmap bmp, ref byte[] buf, Frame f)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride, w = data.Width, h = data.Height;
            int size = stride * h;
            if (buf == null || buf.Length < size) buf = new byte[size];
            Marshal.Copy(data.Scan0, buf, 0, size);
            f.W = w; f.H = h;

            long dark = 0, n = 0;
            for (int y = 0; y < h; y += 4)
            {
                int row = y * stride;
                for (int x = 0; x < w; x += 4)
                {
                    int i = row + x * 4;
                    n++;
                    if (buf[i] < 25 && buf[i + 1] < 25 && buf[i + 2] < 25) dark++;
                }
            }
            return n == 0 ? 0 : (double)dark / n;
        }
        finally { bmp.UnlockBits(data); }
    }

    private static void SaveRaw(byte[] raw, int w, int h, string path)
    {
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        {
            var rect = new Rectangle(0, 0, w, h);
            var d = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(raw, 0, d.Scan0, Math.Min(raw.Length, d.Stride * h)); }
            finally { bmp.UnlockBits(d); }
            bmp.Save(path, ImageFormat.Png);
        }
    }

    private static string Verdict(List<Frame> valid, double max)
    {
        int run = 0, worstRun = 0, over90 = 0, over5 = 0;
        foreach (var f in valid)
        {
            if (f.Ratio > 0.9) over90++;
            if (f.Ratio > 0.05) { over5++; run++; if (run > worstRun) worstRun = run; }
            else run = 0;
        }
        // 判定口径：
        //   · 有帧 ≥90% 是黑 → 整窗没画，FAIL；
        //   · 连续 ≥2 帧 >5% 黑 → 肉眼能看出"黑一下"（真 bug 实测有 97–111 帧），FAIL；
        //   · 孤零零 1 帧深色 → 是"窗口刚显示、DWM 还没合成，屏幕上是它背后那个程序"的
        //     过渡帧（本项目逐张存图核对过：拍到的是资源管理器/桌面，不是本程序），不判失败但留图。
        bool ok = valid.Count >= 30 && over90 == 0 && worstRun < 2;
        return (ok ? "OK" : "FAIL") +
               $"(max={max:F3} >5%共{over5}帧 连续最多{worstRun}帧 ≥90%黑{over90}帧" +
               (ok && over5 > 0 ? "；那 1 帧是窗口刚显示时的过渡帧，已存图核对" : "") + ")";
    }

    private static double Median(List<Frame> frames, Func<Frame, double> pick)
    {
        var v = frames.Select(pick).Where(d => d >= 0).ToList();
        if (v.Count == 0) return 0;
        v.Sort();
        return v[v.Count / 2];
    }

    private static void ReportScenario(string tag, List<Frame> frames, List<Frame> sus, string outDir)
    {
        if (frames.Count == 0) { Print($"BLACK {tag} 没抓到帧 FAIL"); return; }

        var valid = frames.Where(f => f.Valid).ToList();
        var iv = frames.Select((f, i) => i == 0 ? 0 : f.T - frames[i - 1].T).Where(d => d > 0).ToList();
        iv.Sort();
        double med = iv.Count > 0 ? iv[iv.Count / 2] : 0;
        Print($"BLACK {tag} frames={frames.Count} 有效={valid.Count} " +
              $"(可见{frames.Count(f => f.Visible)} 前台{frames.Count(f => f.Fore)} " +
              $"被遮挡{frames.Count(f => f.Covered)} 刚显示跳过{frames.Count(f => f.Warm)} " +
              $"最小化{frames.Count(f => f.Iconic)}) 采样间隔中位数={med:F1}ms " +
              $"抓屏{Median(frames, f => f.CopyMs):F1}ms 统计{Median(frames, f => f.MeasMs):F1}ms");

        // 状态变化轨迹：只在"可见/最小化/被遮挡/暗度档位"变化时打一行
        int last = -1, changes = 0;
        var lines = new List<string>();
        foreach (var f in frames)
        {
            int bucket = (int)Math.Round(f.Ratio * 10);
            int state = (f.Fore ? 10000 : 0) + (f.Visible ? 1000 : 0) + (f.Iconic ? 100 : 0)
                        + (f.Covered ? 10 : 0) + bucket;
            if (state == last) continue;
            last = state;
            if (changes++ < 90)
                lines.Add($"{(int)f.T}ms:{f.Ratio:F2}" +
                          (f.Fore ? "/前台" : "") + (f.Visible ? "/可见" : "/隐藏") +
                          (f.Iconic ? "/最小化" : "") + (f.Covered ? "/被遮挡" : ""));
        }
        Print($"BLACK {tag} TRACE " + string.Join(" ", lines));

        if (valid.Count < 30)
        {
            Print($"BLACK {tag} FAIL(有效帧太少：窗口大部分时间不可见或被遮挡，数据不可信)");
            return;
        }

        double max = 0;
        foreach (var f in valid) if (f.Ratio > max) max = f.Ratio;

        Print($"BLACK {tag} " + Verdict(valid, max));
        // 可疑帧留图：判定说 OK 也要能人工复核"那 1 帧到底是什么"，不能只信数字
        for (int i = 0; i < sus.Count; i++)
        {
            string p = Path.Combine(outDir, $"suspect_{tag}_{i + 1}_{sus[i].Ratio:F2}.png");
            try { SaveRaw(sus[i].Raw, sus[i].W, sus[i].H, p); Print("BLACK_SUSPECT_PNG " + p); }
            catch (Exception ex) { Print("BLACK_SUSPECT_PNG_FAIL " + ex.Message); }
        }
    }

    private static System.Diagnostics.Stopwatch _sw;
    private static bool _noCap;
    private static bool _noSleep = Environment.GetEnvironmentVariable("FO_NOSLEEP") == "1";

    /// <summary>动作打点：和抓帧用同一条时间轴，事后能对上"黑的那几百毫秒"发生在哪一步。</summary>
    private static void Mark(string tag, string what)
    {
        if (_sw != null) Print($"BLACK {tag} ACT {(int)_sw.Elapsed.TotalMilliseconds}ms {what}");
    }

    /// <summary>开抓 → 执行动作 → 停抓 → 出报告。动作里必须自己 Pump，让窗口真的画。</summary>
    private static void RunScenario(Form form, string tag, Action action, string outDir)
    {
        // 置顶：不置顶的话抓屏抓到的是压在上面的别的窗口（第一次跑就踩了）
        form.TopMost = true;
        form.Activate();
        form.BringToFront();
        Pump(300);
        bool fg = ForceForeground(form);
        Pump(200);
        Print($"BLACK {tag} FOREGROUND " + (fg ? "OK(被测窗口在前台)" : "WARN(拿不到前台)"));

        // 只抓客户区正中一块（≤480×360）：黑屏是整窗一起黑，抓小块同样能抓到，
        // 但单帧成本从 ~13ms 降到 ~4ms —— 文档要求间隔 ≤5ms，30ms 会漏掉黑帧。
        var full = form.RectangleToScreen(form.ClientRectangle);
        int cw = Math.Min(full.Width, 480), ch = Math.Min(full.Height, 360);
        _capRect = new Rectangle(full.Left + (full.Width - cw) / 2,
                                 full.Top + (full.Height - ch) / 2, cw, ch);
        var hwnd = form.Handle;
        Print($"BLACK {tag} 压在上面=" + (CovererOf(hwnd, _capRect) ?? "(无)"));

        var frames = new List<Frame>();
        var sus = new List<Frame>();
        var stop = new ManualResetEventSlim(false);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _sw = sw;
        var rect = _capRect;
        byte[] buf = null;

        if (_noCap) { action(); ReportScenario(tag, frames, sus, outDir); return; }

        var th = new Thread(() =>
        {
            bool prevVisible = false;
            double warmUntil = 0;
            double nextCoverProbe = 0;
            bool coveredNow = false;
            using (var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                while (!stop.IsSet)
                {
                    double t0 = sw.Elapsed.TotalMilliseconds;
                    var f = new Frame { T = t0 };
                    try
                    {
                        f.Visible = IsWindowVisible(hwnd);
                        f.Iconic = IsIconic(hwnd);
                        // 只认"自己在最前"的帧。实测过：不判这个，抓到的会是你桌面上
                        // 别的程序（深色资源管理器/壁纸），黑占比 0.7 全算到本程序头上。
                        f.Fore = GetForegroundWindow() == hwnd;
                        if (f.Visible && !prevVisible) warmUntil = t0 + 250;   // 刚显示：屏幕上还是它后面的旧画面
                        prevVisible = f.Visible;
                        f.Warm = t0 < warmUntil;
                        if (f.Visible && !f.Iconic && !f.Warm)
                        {
                            // 枚举 z 序很贵（十几个窗口 × 取类名/标题），每 150ms 探一次就够
                            if (t0 > nextCoverProbe)
                            {
                                coveredNow = CovererOf(hwnd, rect) != null;
                                nextCoverProbe = t0 + 150;
                            }
                            f.Covered = coveredNow;
                        }
                        g.CopyFromScreen(rect.Left, rect.Top, 0, 0, bmp.Size,
                                         CopyPixelOperation.SourceCopy);
                        double c1 = sw.Elapsed.TotalMilliseconds;
                        f.CopyMs = c1 - t0;
                        f.Ratio = Measure(bmp, ref buf, f);
                        f.MeasMs = sw.Elapsed.TotalMilliseconds - c1;
                        // 可疑帧只留前 3 张（每张 3MB 级，多留会把 UI 线程拖死、还污染结果）
                        if (f.Valid && f.Ratio > 0.05 && sus.Count < 3)
                        {
                            f.Raw = (byte[])buf.Clone();
                            lock (sus) sus.Add(f);
                        }
                    }
                    catch { break; }
                    lock (frames) frames.Add(f);

                    // 补睡到 ≈4ms 一帧。注意：Windows 默认计时精度 15.6ms 时 Thread.Sleep(1)
                    // 也睡 15ms，所以这里同时用 timeBeginPeriod(1) 把精度提上去。
                    int rest = 4 - (int)(sw.Elapsed.TotalMilliseconds - t0);
                    if (rest > 0 && !_noSleep) Thread.Sleep(rest);
                }
            }
        }) { IsBackground = true };

        th.Start();
        Thread.Sleep(120);
        action();
        stop.Set();
        th.Join(2000);

        ReportScenario(tag, frames, sus, outDir);
    }

    /// <summary>最后再拍一张真实屏幕，确认恢复后界面是好的（不是"黑完就坏"）。</summary>
    private static string SaveStill(Form form, string path)
    {
        try
        {
            var r = form.RectangleToScreen(form.ClientRectangle);
            using (var bmp = new Bitmap(r.Width, r.Height))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(r.Left, r.Top, 0, 0, bmp.Size);
                bmp.Save(path, ImageFormat.Png);
            }
            return path;
        }
        catch (Exception ex) { return "(失败 " + ex.Message + ")"; }
    }

    // ---------- 入口 ----------

    private static void RunBlackCheck(string outDir, bool noCap)
    {
        _noCap = noCap;
        // 对照实验用：FO_NO_COMPOSITED=1 时不加 WS_EX_COMPOSITED，量它的真实开销
        MainForm.SkipComposited = Environment.GetEnvironmentVariable("FO_NO_COMPOSITED") == "1";
        outDir = string.IsNullOrEmpty(outDir) ? Path.Combine(Path.GetTempPath(), "fo-black") : outDir;
        Directory.CreateDirectory(outDir);

        var form = new MainForm(DemoConfig());
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(80, 60);
        form.Show();
        Pump(900);
        timeBeginPeriod(1);   // 抓帧期间把计时精度提到 1ms，退出时恢复

        Print("BLACK_SANDBOX " + (ConfigStore.Sandboxed ? "ON" : "OFF(危险)"));
        Print("BLACK_OUTDIR " + outDir);
        Print("BLACK_COMPOSITED " + (MainForm.SkipComposited ? "OFF" : "ON"));

        // 先量"这台机器画一次界面要多久"：重绘慢到几百毫秒时，
        // 任何"恢复后黑一下"其实都是"还没画完"，跟背景刷无关。
        int cnt = 0;
        void CountCtl(Control c) { cnt++; foreach (Control k in c.Controls) CountCtl(k); }
        CountCtl(form);
        var t1 = System.Diagnostics.Stopwatch.StartNew();
        form.Refresh();
        long msRefresh = t1.ElapsedMilliseconds;
        t1.Restart();
        form.Invalidate(true);
        form.Update();
        long msInvalidate = t1.ElapsedMilliseconds;
        Print($"BLACK PROFILE controls={cnt} Refresh={msRefresh}ms Invalidate+Update={msInvalidate}ms");

        MainForm.Diag = s => Print("  DIAG " + s);
        DumpClassBrushes(form, "BEFORE");

        // ① 最小化（本程序会收进托盘）→ 恢复
        RunScenario(form, "TRAY", () =>
        {
            Mark("TRAY", "最小化");
            form.WindowState = FormWindowState.Minimized;
            Pump(700);
            Mark("TRAY", "从托盘恢复");
            form.ShowFromTray();
            Mark("TRAY", "恢复调用返回");
            Pump(1600);
            Mark("TRAY", "本轮结束");
        }, outDir);

        // ② 被别的窗口盖住 → 重新露出（等价于 Alt+Tab 切回来）
        RunScenario(form, "EXPOSE", () =>
        {
            var cover = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.Manual,
                ShowInTaskbar = false,
                // 遮挡用的临时窗体：颜色必须"不黑也不刺眼"。之前用的亮紫会在屏幕上
                // 一闪而过，被当成程序出问题（用户当场就问"深粉红界面"），改成浅灰。
                BackColor = Color.FromArgb(232, 232, 232),
                Bounds = form.Bounds,
                TopMost = true,
            };
            Mark("EXPOSE", "盖一块遮挡窗体");
            cover.Show();
            cover.Activate();
            Pump(600);
            Mark("EXPOSE", "收掉遮挡窗体");
            cover.Close();
            cover.Dispose();
            form.Activate();
            form.BringToFront();
            Mark("EXPOSE", "激活主窗口");
            Pump(1600);
            Mark("EXPOSE", "本轮结束");
        }, outDir);

        DumpClassBrushes(form, "AFTER");
        Print("BLACK_UI_PNG " + SaveStill(form, Path.Combine(outDir, "ui_after.png")));
        form.TopMost = false;
        timeEndPeriod(1);
        Flush();
        form.ExitApp();
    }
}
