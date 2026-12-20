using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FileOrganizer;

public partial class MainForm : Form
{
    internal AppConfig _cfg;

    // ---------- 浅色主题（不引入新配色）----------
    internal static readonly Color C_BG = Color.FromArgb(245, 247, 250);
    internal static readonly Color C_CARD = Color.White;
    internal static readonly Color C_LINE = Color.FromArgb(226, 232, 240);
    internal static readonly Color C_TX = Color.FromArgb(30, 41, 59);
    internal static readonly Color C_SUB = Color.FromArgb(110, 118, 133);
    internal static readonly Color C_PRI = Color.FromArgb(37, 99, 235);
    internal static readonly Color C_SOFT = Color.FromArgb(234, 242, 255);
    internal static readonly Color C_DANGER = Color.FromArgb(190, 55, 55);
    internal static readonly Color C_OFF = Color.FromArgb(243, 244, 246);

    internal Panel _board;              // 规则页滚动容器
    internal Panel _folderBoard;        // 文件夹移动页滚动容器（与规则区视觉分离）
    internal Panel _schedBoard;         // 定时执行页滚动容器
    internal Control _header, _tabBar;
    private Panel _pageRules, _pageFolders, _pageSchedule, _pageLog;
    private Button _tabRules, _tabFolders, _tabSchedule, _tabLog;
    private LinkLabel _lnkSponsor;   // v1.0.0：请作者喝咖啡（页签栏右侧，不抢眼）
    internal ListBox _logBox;
    internal ToolTip _tip;                          // 路径检查结果提示（本地/网络/WebDAV/不可写）
    internal ProgressBar _bar;
    internal Label _lblProgress, _lblHint;
    // v3.1.0：文件夹页顶条的进度反馈——与规则页的 _bar/_lblProgress 同步更新，
    // 在哪页执行、停留在哪页都能看到进度和结果，不再"点了执行没反应"。
    internal ProgressBar _barFolder;
    internal Label _folderStatus;
    /// <summary>v3.1.1：本次执行是否纯文件夹任务——true 时进度/结论写文件夹页，规则页不动</summary>
    internal bool _folderRunMode;
    internal System.Windows.Forms.Timer _timer;
    internal System.Windows.Forms.Timer _saveTimer;   // 配置写盘防抖
    internal bool _running;
    // v3.3.5：覆盖授权改用 _cfg.Options.OverwriteConfirmed 持久化，不再用内存字段（重启后会丢失）
    private System.Threading.CancellationTokenSource _cts;

    // 定时执行：去重点火器 + 卡片索引（就地折叠/徽标刷新按 Id 找卡片）
    internal readonly ScheduleTracker _schedTracker = new ScheduleTracker();
    internal readonly Dictionary<string, Panel> _schedCards = new Dictionary<string, Panel>();
    internal readonly HashSet<string> _expandedSchedules = new HashSet<string>();
    internal static Icon _appIcon;
    private static Icon _bigIcon, _smallIcon;      // 任务栏大/小图标，必须保持引用不被 GC

    // ---------- 托盘 ----------
    private NotifyIcon _tray;
    private ContextMenuStrip _trayMenu;
    private bool _trayTipShown;
    private bool _reallyExit;

    private const int WM_SETICON = 0x0080;
    private const int WM_SETREDRAW = 0x000B;
    private const int ICON_SMALL = 0;
    private const int ICON_BIG = 1;

    // 注意：必须写 EntryPoint = "SendMessageW"。user32 里没有叫 "SendMessagePtr" 的导出，
    // 漏掉 EntryPoint 会抛 EntryPointNotFoundException，被 catch 吞掉后任务栏图标就永远是默认图标。
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessagePtr(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    internal const int CARD_PAD = 14;   // 卡片左右留白

    public MainForm() : this(null) { }

    /// <summary>cfg 传 null 时读本机配置；出预览图时传示例配置，避免暴露用户自己的组名/路径</summary>
    public MainForm(AppConfig cfg)
    {
        _cfg = cfg ?? ConfigStore.Load();

        Text = "文件自动整理器";
        Font = new Font("Microsoft YaHei UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = C_BG;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1010, 790);
        MinimumSize = new Size(920, 620);
        DoubleBuffered = true;

        _appIcon = LoadAppIcon();
        if (_appIcon != null) Icon = _appIcon;
        ShowIcon = true;

        _tip = new ToolTip { AutoPopDelay = 10000, InitialDelay = 300, ReshowDelay = 100, ShowAlways = true };

        BuildUi();
        RenderAll();
        SetupTimer();
        SetupTray();

        Resize += (s, e) =>
        {
            if (WindowState == FormWindowState.Minimized) HideToTray();
        };
        // 从任务栏/托盘重新激活时校验卡片宽度：这条路不走 OnResize，
        // 旧实现会沿用收起前的宽度，导致右侧输入框/按钮超出窗口被裁（"框不完整"）。
        Activated += (s, e) =>
        {
            EnsureLayoutWidth();
            // v3.2.3：删掉这里的「整窗强制重绘（Invalidate(true)+Update()）」。
            // 它每次点回窗口都会同步重画一遍全部控件（实测 0.5–0.9 秒），
            // 期间窗口是空的 —— 用户看到的就是"切回来黑一下/白一下"。
            // 黑底的真正原因是窗口类背景刷为黑色，已在 ApplyWindowBackgroundFix 里根治，
            // DWM 会自己保留上一帧，不需要再靠这条路兜底。
        };
    }

    // ================= 托盘（任务栏右下角图标） =================

    /// <summary>
    /// 最小化时收进系统托盘：任务栏按钮让位，托盘保留图标。
    /// 双击托盘图标恢复主窗口；右键可立即执行或退出。
    /// </summary>
    private void SetupTray()
    {
        _trayMenu = new ContextMenuStrip();
        var miShow = new ToolStripMenuItem("显示主窗口");
        miShow.Font = new Font(miShow.Font, FontStyle.Bold);
        miShow.Click += (s, e) => ShowFromTray();

        var miRun = new ToolStripMenuItem("立即整理文件");
        miRun.Click += (s, e) =>
        {
            ShowFromTray();
            RunNow();
        };

        // 开机自启：勾选状态来自注册表真实 Run 项；切换动作延迟到菜单关闭后执行，
        // 防「菜单 owner 被重建后 Dispose」的 ObjectDisposedException（项目历史坑）。
        var miAutoStart = new ToolStripMenuItem("开机自启") { Checked = AutoStart.IsEnabled() };
        miAutoStart.Click += (s, e) => RunAfterMenu(() =>
        {
            bool next = !miAutoStart.Checked;
            bool ok = AutoStart.Set(next, Application.ExecutablePath);
            if (ok)
            {
                miAutoStart.Checked = next;
                Log(next ? LogKind.Ok : LogKind.Info,
                    next ? "已开启开机自启" : "已关闭开机自启");
            }
            else
            {
                MessageBox.Show("设置开机自启失败，请检查注册表权限。", "开机自启",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        });

        // v2.9.0：关于——弹窗显示软件名、版本号、主要功能
        var miAbout = new ToolStripMenuItem("关于…");
        miAbout.Click += (s, e) => RunAfterMenu(ShowAbout);

        // v1.0.0：托盘也能找到赞助码入口，和页签栏右侧的链接同一个弹窗
        var miSponsor = new ToolStripMenuItem("请作者喝杯咖啡…");
        miSponsor.Click += (s, e) => RunAfterMenu(ShowSponsor);

        // 任务栏图标变默认图标时不用再去找命令行：这里一点就清缓存
        var miIcon = new ToolStripMenuItem("修复任务栏图标…");
        miIcon.Click += (s, e) => RunAfterMenu(FixTaskbarIcon);

        // 配置备份恢复：从界面挪到这里，避免与「撤销上次（文件操作）」混淆
        var miCfgRestore = new ToolStripMenuItem("恢复上一份规则配置…");
        miCfgRestore.Click += (s, e) => RunAfterMenu(RestoreBackup);

        var miExit = new ToolStripMenuItem("退出");
        miExit.Click += (s, e) => ExitApp();

        _trayMenu.Items.Add(miShow);
        _trayMenu.Items.Add(miRun);
        _trayMenu.Items.Add(miAutoStart);
        _trayMenu.Items.Add(miAbout);
        _trayMenu.Items.Add(miSponsor);
        _trayMenu.Items.Add(miIcon);
        _trayMenu.Items.Add(miCfgRestore);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(miExit);

        var icon = LoadIconAt(16) ?? _appIcon ?? SystemIcons.Application;
        _tray = new NotifyIcon
        {
            Icon = icon,
            Text = "文件自动整理器",
            Visible = false,
            ContextMenuStrip = _trayMenu
        };
        _tray.DoubleClick += (s, e) => ShowFromTray();
        _tray.BalloonTipClicked += (s, e) => ShowFromTray();
    }

    /// <summary>托盘状态（自检用）：是否已创建、图标是否已加载、当前是否可见</summary>
    internal string TrayState =>
        _tray == null ? "none"
        : (_tray.Visible ? "visible" : "hidden") + (_tray.Icon != null ? "+icon" : "+noicon");

    /// <summary>
    /// v3.0.0：整窗合成绘制。双缓冲只护住窗体自身，四个 Dock=Fill 页各自绘制仍会在
    /// 切换/恢复时先擦出黑底再逐块画回来；WS_EX_COMPOSITED 让整个窗口树一次性合成，
    /// 是 WinForms 消除黑底与线框残留最彻底的手段。
    /// </summary>
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            if (!SkipComposited) cp.ExStyle |= 0x02000000; // WS_EX_COMPOSITED
            return cp;
        }
    }

    /// <summary>诊断开关：置 true 时不开 WS_EX_COMPOSITED，用来量它到底是不是重绘慢的元凶。</summary>
    internal static bool SkipComposited;

    /// <summary>背景刷修复的执行结果（自检/诊断用，不许静默失败）</summary>
    internal static string ClassBrushFix = "(未执行)";

    internal void ApplyWindowBackgroundFix(string where)
    {
        // 反向注入开关：用来证明"黑屏自检"抓到的变化确实来自这个修复，而不是空跑
        if (Environment.GetEnvironmentVariable("FO_SKIP_BRUSHFIX") == "1")
        {
            ClassBrushFix = where + " 已跳过（FO_SKIP_BRUSHFIX=1，用于对照实验）";
            Diag?.Invoke("背景刷跳过（对照实验）");
            return;
        }
        try
        {
            var list = WindowBackgroundFix.Apply(this, C_BG);
            ClassBrushFix = where + " " + list.Count + " 个类：" + string.Join("；", list);
            Diag?.Invoke("背景刷 " + where + " → " + ClassBrushFix);
        }
        catch (Exception ex)
        {
            // 留痕，不静默：静默过一次，任务栏图标那个坑就是被 catch{} 吞掉的
            ClassBrushFix = "FAIL " + ex.GetType().Name + " " + ex.Message;
            Diag?.Invoke("背景刷失败 " + ClassBrushFix);
        }
    }

    internal void HideToTray()
    {
        if (_tray == null) return;
        _tray.Visible = true;
        // v3.0.0：不再切 ShowInTaskbar。false→true 会重建窗口句柄，
        // 恢复瞬间所有子控件重绘，正是"较长黑色残留"的根源；Hide() 已足够收起主窗。
        Hide();

        if (!_trayTipShown)
        {
            _trayTipShown = true;
            try
            {
                _tray.ShowBalloonTip(3000, "文件自动整理器还在后台运行",
                    "已最小化到托盘。双击托盘图标可恢复窗口；定时任务会照常执行。",
                    ToolTipIcon.Info);
            }
            catch { }
        }
    }

    internal void ShowFromTray()
    {
        var __sw = System.Diagnostics.Stopwatch.StartNew();
        Diag?.Invoke("ShowFromTray 进入");
        if (_tray != null) _tray.Visible = false;
        Diag?.Invoke("托盘图标已隐藏 +" + __sw.ElapsedMilliseconds);
        if (!Visible) Show();
        Diag?.Invoke("Show() 返回 +" + __sw.ElapsedMilliseconds);
        // 首次显示已挂过；这里再叫一遍是为了覆盖"运行中才创建的窗口类"（成本≈遍历一遍控件树，已设过的直接跳过）
        ApplyWindowBackgroundFix("ShowFromTray");
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        ReapplyIcon(true);
        Diag?.Invoke("ReapplyIcon +" + __sw.ElapsedMilliseconds);
        Activate();
        BringToFront();
        Diag?.Invoke("Activate/BringToFront +" + __sw.ElapsedMilliseconds);
        // v3.0.0：从托盘恢复不走 OnResize，卡片可能仍是收起前的旧宽度（"框不完整"）。
        // 这里按当前客户区校验一次布局；EnsureLayoutWidth 内部已做"最小化/不可见跳过"
        // 和"宽度没变就不重建"，所以恢复时只有宽度真变了才整块重建。
        EnsureLayoutWidth();
        Diag?.Invoke("EnsureLayoutWidth +" + __sw.ElapsedMilliseconds);

        // v3.2.4：删掉这里最后的 Invalidate(true)。
        // 三处主动整窗失效至此全部清除（Activated 的 v3.2.3 已删、ShowFromTray 本处、
        // 切页保留是合理的——它换的是页内容）。Show() 已经让窗口整体失效，系统自会重画；
        // 再 Invalidate(true) 属重复标记，把 115 个控件全标脏、逐个 WM_PAINT，
        // 用户看到的就是"界面一点点冒出来"。DWM 在背景刷修好后已能保留上一帧，
        // 不需要靠这条把整窗推入重绘队列。
        Diag?.Invoke("恢复完成（无主动整窗失效） +" + __sw.ElapsedMilliseconds);
    }

    /// <summary>诊断钩子：为 null 时零开销。--blacktest 用它打印 ShowFromTray 各步耗时。</summary>
    internal static Action<string> Diag;

    /// <summary>v2.9.0：托盘「关于」——软件名 + 版本号（读程序集，单一来源）+ 主要功能。</summary>
    internal void ShowAbout()
    {
        var v = GetType().Assembly.GetName().Version;
        string ver = v == null ? "?" : v.Major + "." + v.Minor + "." + v.Build;
        string msg =
            "文件自动整理器  v" + ver + "\n\n" +
            "主要功能：\n" +
            "• 整理规则：按前缀 + 后缀匹配，自动复制 / 移动文件\n" +
            "• 文件夹移动：整文件夹移动或复制，可手动或定时\n" +
            "• 定时执行：每周 / 每月 / 每天，两类任务各自独立定时\n" +
            "• 运行日志：记录每次执行结果";

        MessageBox.Show(this, msg, "关于 文件自动整理器",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>
    /// v1.0.0：赞助码弹窗。资源内嵌（sponsor.png），
    /// 按原图 2:3 比例显示在 320×480 的框里，不拉伸。
    /// </summary>
    internal void ShowSponsor()
    {
            using (var img = LoadSponsorImage())
            {
                if (img == null)
                {
                    MessageBox.Show(this, "这个包里没有带上赞助码，去 GitHub 仓库看看也能找到。", "请作者喝咖啡",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                using (var dlg = CreateSponsorDialog(img))
                    dlg.ShowDialog(this);
            }
        }

        /// <summary>v1.0.0：构建赞助码弹窗（拆出来供 --sponsortest 截图核对比例）。</summary>
        internal Form CreateSponsorDialog(Image img)
        {
            var dlg = new Form
            {
                Text = "请作者喝杯咖啡",
                BackColor = C_BG,
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                ShowInTaskbar = false,
                AutoScaleMode = AutoScaleMode.Dpi,
                Font = new Font("Microsoft YaHei UI", 9.5f),
                ClientSize = new Size(368, 582)
            };
            if (_appIcon != null) dlg.Icon = _appIcon;
            var tip = new Label
            {
                Text = "软件免费，作者靠咖啡续命。\n用得顺手就扫码请一杯；不请也没关系，软件照用。",
                ForeColor = C_TX, BackColor = C_BG,
                AutoSize = false, Size = new Size(320, 52),
                Location = new Point(24, 14), TextAlign = ContentAlignment.MiddleCenter
            };
            var pic = new PictureBox
            {
                Size = new Size(320, 480),   // 原图 720×1080，2:3 同比例
                Location = new Point(24, 78),
                SizeMode = PictureBoxSizeMode.Zoom,
                Image = img,
                BackColor = Color.White
            };
            dlg.Controls.Add(tip);
            dlg.Controls.Add(pic);
            // 弹窗也是 WinForms 窗口，首次显示后同样挂上背景刷（防切窗口黑一下）
            dlg.Shown += (s, ev) => WindowBackgroundFix.Apply(dlg, C_BG);
            return dlg;
        }

        /// <summary>读取内嵌赞助码；读不到返回 null，由调用方给出明确提示（不静默）</summary>
        internal static Image LoadSponsorImage()
    {
        try
        {
            var asm = typeof(MainForm).Assembly;
            var res = asm.GetManifestResourceNames()
                         .FirstOrDefault(n => n.EndsWith("sponsor.png", StringComparison.OrdinalIgnoreCase));
            if (res == null) return null;
            using (var s = asm.GetManifestResourceStream(res))
            {
                if (s == null) return null;
                using (var tmp = Image.FromStream(s)) return new Bitmap(tmp);
            }
        }
        catch { return null; }
    }

    internal void ExitApp()
    {
        _reallyExit = true;
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // v3.0.0：点右上角 × / Alt+F4 不再真退出——收进托盘继续后台运行（定时任务照常）。
        // 只有托盘菜单「退出」调 ExitApp()（_reallyExit=true）才真正结束进程。
        if (!_reallyExit)
        {
            // 运行中不打断任务，只收进托盘；提示用户任务继续跑完
            e.Cancel = true;
            HideToTray();
            if (_running) TrayBalloon("任务还在执行", "已收进托盘，整理完成后会通知你。");
            return;
        }

        if (_saveTimer != null && _saveTimer.Enabled)
        {
            _saveTimer.Stop();
            Save();
        }
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        base.OnFormClosing(e);
    }

    /// <summary>
    /// 按当前客户区校验卡片宽度，变了就整页重建（托盘恢复/激活/缩放时走）。
    /// v3.0.0：不能用 CardWidth()（基于规则页 _board）判断——窗口缩放时隐藏页的
    /// Width 不跟随重排（实测 client 缩到 904 而 _board.Width 仍 994），
    /// 导致判定"没变化"不重建，文件夹页卡片沿用旧宽度→右侧输入框/按钮被裁。
    /// 一律以 ClientSize.Width 为准。
    /// </summary>
    internal void EnsureLayoutWidth()
    {
        if (_board == null || _board.IsDisposed || !IsHandleCreated) return;
        // v3.2.3：最小化/隐藏时 ClientSize 是缩下来的值（最小化时会被钳到 780），
        // 此刻算出的宽度毫无意义，却会触发一次整块重建；等恢复时宽度又变回来，
        // 于是再重建一次 —— 用户看到的"切回来黑一下"就是这两次白干重建
        // （尤其第二次发生在窗口已经可见的时候，重建没画完之前整窗就是空的）。
        if (WindowState == FormWindowState.Minimized || !Visible)
        {
            Diag?.Invoke("EnsureLayoutWidth 跳过（最小化或不可见）");
            return;
        }
        int want = Math.Max(ClientSize.Width - SystemInformation.VerticalScrollBarWidth
                            - CARD_PAD * 2 - 4, 780);
        Diag?.Invoke($"EnsureLayoutWidth want={want} built={_builtWidth} 重建={(want != _builtWidth)}");
        if (want != _builtWidth) RenderAll();
    }

    /// <summary>配置写盘防抖：输入框每敲一个字都写文件会卡，400ms 收一次</summary>
    internal void SaveSoon()
    {
        if (_saveTimer == null)
        {
            _saveTimer = new System.Windows.Forms.Timer { Interval = 400 };
            _saveTimer.Tick += (s, e) => { _saveTimer.Stop(); Save(); };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>执行结论栏：0 项时必须有明确原因，不能只显示"完成"</summary>
    internal void SetHint(string text, bool warn = false)
    {
        if (_lblHint != null && !_lblHint.IsDisposed)
        {
            _lblHint.Text = text ?? "";
            _lblHint.ForeColor = warn ? C_DANGER : C_SUB;
        }
        // v3.1.1：不再同步到文件夹页状态标签——两页解耦，各页结论各写各的
    }

    // ================= 界面骨架 =================

    private void BuildUi()
    {
        var header = BuildHeader();

        var tabBar = new Panel { Dock = DockStyle.Top, Height = 46, BackColor = C_BG };
        _header = header; _tabBar = tabBar;
        _tabRules = MakeTabButton("整理规则", 14);
        _tabFolders = MakeTabButton("文件夹移动", 126);
        _tabSchedule = MakeTabButton("定时执行", 238);
        _tabLog = MakeTabButton("运行日志", 350);
        _tabRules.Click += (s, e) => SwitchTab(0);
        _tabFolders.Click += (s, e) => SwitchTab(1);
        _tabSchedule.Click += (s, e) => SwitchTab(2);
        _tabLog.Click += (s, e) => SwitchTab(3);
        tabBar.Controls.Add(_tabRules);
        tabBar.Controls.Add(_tabFolders);
        tabBar.Controls.Add(_tabSchedule);
        tabBar.Controls.Add(_tabLog);

        // v1.0.0：赞助码入口。页签栏最右边放一行不抢眼的小链接，
        // 点了弹窗看码；不弹广告、不打扰正常使用。
        _lnkSponsor = new LinkLabel
        {
            Text = "请作者喝杯咖啡",
            AutoSize = false, Size = new Size(124, 22),
            TextAlign = ContentAlignment.MiddleRight,
            BackColor = C_BG,
            LinkColor = C_SUB, ActiveLinkColor = C_PRI, VisitedLinkColor = C_SUB,
            LinkBehavior = LinkBehavior.NeverUnderline,
            Font = new Font("Microsoft YaHei UI", 9.5f),
            Cursor = Cursors.Hand
        };
        _lnkSponsor.LinkClicked += (s, e) => ShowSponsor();
        tabBar.Controls.Add(_lnkSponsor);
        tabBar.Resize += (s, e) => PositionSponsorLink(tabBar);
        PositionSponsorLink(tabBar);

        _pageRules = new Panel { Dock = DockStyle.Fill, BackColor = C_BG };
        _pageLog = new Panel { Dock = DockStyle.Fill, BackColor = C_BG, Padding = new Padding(14, 8, 14, 14), Visible = false };
        _pageFolders = new Panel { Dock = DockStyle.Fill, BackColor = C_BG, Visible = false };
        _pageSchedule = new Panel { Dock = DockStyle.Fill, BackColor = C_BG, Visible = false };
        // v2.9.0：切页残影/黑底——四个整页容器双缓冲，避免 Visible 切换时背景擦除中间态被画出来
        EnableDoubleBuffer(_pageRules);
        EnableDoubleBuffer(_pageLog);
        EnableDoubleBuffer(_pageFolders);
        EnableDoubleBuffer(_pageSchedule);

        _board = new Panel
        {
            Dock = DockStyle.Fill, AutoScroll = true, BackColor = C_BG,
            Padding = new Padding(CARD_PAD, 8, CARD_PAD, 14)
        };
        EnableDoubleBuffer(_board);
        _pageRules.Controls.Add(_board);

        // 文件夹移动页：顶部一条工具条 + 独立滚动容器，和规则区完全分开
        var folderBar = new Panel { Dock = DockStyle.Top, Height = 46, BackColor = C_BG };
        var bAddFolder = Btn("＋ 新建任务", 108);
        bAddFolder.ForeColor = C_PRI;
        bAddFolder.Location = new Point(14, 9);
        bAddFolder.Click += (s, e) => RunAfterMenu(AddFolderTask);
        folderBar.Controls.Add(bAddFolder);

        // v2.9.0：文件夹页手动执行入口，行为对齐规则页「开始」——只跑启用的文件夹任务
        var bRunFolder = new Button
        {
            Text = "立即执行", FlatStyle = FlatStyle.Flat, BackColor = C_PRI, ForeColor = Color.White,
            Size = new Size(88, 28), Location = new Point(130, 9),
            Font = new Font("Microsoft YaHei UI", 9f), UseVisualStyleBackColor = false, Cursor = Cursors.Hand
        };
        bRunFolder.FlatAppearance.BorderSize = 0;
        bRunFolder.Click += (s, e) => RunAfterMenu(RunAllFolderTasksNow);
        folderBar.Controls.Add(bRunFolder);

        // v3.1.1：顶条提示文字取消；进度条紧随「立即执行」按钮并加长，
        // 只留最右的状态标签（执行时显示 n/m）。
        // 位置不能在 BuildUi 里按 ClientSize 算（此刻窗体还没到最终尺寸，会定位到屏幕外），
        // 挂 Resize 实时按顶条宽度重定位，窗口缩放也不会跑偏。
        _barFolder = new ProgressBar
        {
            Style = ProgressBarStyle.Continuous, Minimum = 0, Maximum = 100, Value = 0,
            Size = new Size(200, 16), Location = new Point(226, 15)
        };
        folderBar.Controls.Add(_barFolder);
        _folderStatus = new Label
        {
            Text = "", ForeColor = C_SUB, AutoSize = false,
            Size = new Size(158, 18), Location = new Point(808, 14),
            TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
        };
        folderBar.Controls.Add(_folderStatus);
        folderBar.Resize += (s, e) =>
        {
            int bw = folderBar.ClientSize.Width;
            if (bw < 460 || _barFolder == null || _folderStatus == null) return;
            _barFolder.Location = new Point(226, 15);
            _barFolder.Width = Math.Max(bw - 226 - 174, 60);
            _folderStatus.Location = new Point(bw - 166, 14);
        };
        _folderBoard = new Panel
        {
            Dock = DockStyle.Fill, AutoScroll = true, BackColor = C_BG,
            Padding = new Padding(CARD_PAD, 8, CARD_PAD, 14)
        };
        EnableDoubleBuffer(_folderBoard);
        _pageFolders.Controls.Add(_folderBoard);
        _pageFolders.Controls.Add(folderBar);

        // 定时执行页：顶部一行说明 + 两类定时卡片，独立滚动容器
        var schedBar = new Panel { Dock = DockStyle.Top, Height = 40, BackColor = C_BG };
        schedBar.Controls.Add(new Label
        {
            Text = "两类任务分开定时：勾了「启用定时」且组/任务本身启用才按时执行，到点只跑这一条。",
            ForeColor = C_SUB, AutoSize = true, Location = new Point(14, 12)
        });
        _schedBoard = new Panel
        {
            Dock = DockStyle.Fill, AutoScroll = true, BackColor = C_BG,
            Padding = new Padding(CARD_PAD, 8, CARD_PAD, 14)
        };
        EnableDoubleBuffer(_schedBoard);
        _pageSchedule.Controls.Add(_schedBoard);
        _pageSchedule.Controls.Add(schedBar);

        BuildLogPage();

        Controls.Add(_pageLog);      // 后加的在底层，靠 Visible 切换，无层叠问题
        Controls.Add(_pageFolders);
        Controls.Add(_pageSchedule);
        Controls.Add(_pageRules);
        Controls.Add(tabBar);
        Controls.Add(header);
        SwitchTab(0);
    }

    /// <summary>v1.0.0：赞助链接贴页签栏右侧；下限 470 保证不压到第四个页签（x=350+104）。</summary>
    private void PositionSponsorLink(Panel tabBar)
    {
        if (_lnkSponsor == null || _lnkSponsor.IsDisposed || tabBar == null) return;
        int x = Math.Max(470, tabBar.ClientSize.Width - _lnkSponsor.Width - 16);
        _lnkSponsor.Location = new Point(x, 12);
    }

    private Panel BuildHeader()
    {
        // 用 TableLayoutPanel 定三列：图标 / 标题（自适应） / 按钮区，避免 Dock 叠放顺序导致的遮挡
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = 78, BackColor = C_BG,
            ColumnCount = 3, RowCount = 1, Padding = new Padding(0), Margin = new Padding(0)
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 76));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 318));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var iconPanel = new Panel { Dock = DockStyle.Fill, BackColor = C_BG, Margin = new Padding(0) };
        var pic = new PictureBox
        {
            Size = new Size(44, 44), Location = new Point(20, 17),
            SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent
        };
        try { if (_appIcon != null) pic.Image = new Icon(_appIcon, 44, 44).ToBitmap(); } catch { }
        iconPanel.Controls.Add(pic);

        var titlePanel = new Panel { Dock = DockStyle.Fill, BackColor = C_BG, Margin = new Padding(0) };
        titlePanel.Controls.Add(new Label
        {
            Text = "文件自动整理器",
            Font = new Font("Microsoft YaHei UI", 17f, FontStyle.Bold),
            ForeColor = Color.FromArgb(15, 23, 42),
            AutoSize = true, Location = new Point(0, 12)
        });
        titlePanel.Controls.Add(new Label
        {
            Text = "按前缀 + 后缀匹配，自动复制或移动到目标文件夹",
            Font = new Font("Microsoft YaHei UI", 9f),
            ForeColor = C_SUB, AutoSize = true, Location = new Point(2, 46)
        });

        var rightPanel = new Panel { Dock = DockStyle.Fill, BackColor = C_BG, Margin = new Padding(0) };
        var bAdd = Btn("＋ 新建组", 96);
        bAdd.Location = new Point(4, 23);
        bAdd.Click += (s, e) => AddGroup();

        var bImport = Btn("导入 CSV", 92);
        bImport.Location = new Point(108, 23);
        bImport.Click += (s, e) => ImportCsv();

        var bExport = Btn("导出 CSV", 92);
        bExport.Location = new Point(208, 23);
        bExport.Click += (s, e) => ExportCsv();

        rightPanel.Controls.Add(bAdd);
        rightPanel.Controls.Add(bImport);
        rightPanel.Controls.Add(bExport);

        header.Controls.Add(iconPanel, 0, 0);
        header.Controls.Add(titlePanel, 1, 0);
        header.Controls.Add(rightPanel, 2, 0);
        return header;
    }

    private Button MakeTabButton(string text, int x)
    {
        var b = new Button
        {
            Text = text, Location = new Point(x, 8), Size = new Size(104, 32),
            FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = C_SUB,
            Font = new Font("Microsoft YaHei UI", 9.5f), Cursor = Cursors.Hand
        };
        b.FlatAppearance.BorderColor = C_LINE;
        b.FlatAppearance.BorderSize = 1;
        return b;
    }

    private void SwitchPage(bool rules) => SwitchTab(rules ? 0 : 3);

    /// <summary>0 = 整理规则，1 = 文件夹移动，2 = 定时执行，3 = 运行日志（最后一栏）。互斥显示。</summary>
    private void SwitchTab(int which)
    {
        // v2.9.0：切页残影——挂起布局，状态一次性切换完再统一重绘，
        // 避免四个 Dock=Fill 页逐个 Visible 变化时把擦除中间态画到屏幕上。
        SuspendLayout();
        try
        {
            _pageRules.Visible = which == 0;
            _pageFolders.Visible = which == 1;
            _pageSchedule.Visible = which == 2;
            _pageLog.Visible = which == 3;
            Style(_tabRules, which == 0);
            Style(_tabFolders, which == 1);
            Style(_tabSchedule, which == 2);
            Style(_tabLog, which == 3);
        }
        finally { ResumeLayout(true); }

        // 切到定时页时刷新一次卡片（组/任务若有增删，靠 Normalize 补齐）
        if (which == 2) RenderScheduleBoard();
        if (which == 3) _logBox.Focus();

        // 强制整窗重绘一次：让新页立即盖掉旧页残留像素（含背景擦除黑底）
        if (IsHandleCreated && !IsDisposed)
        {
            Invalidate(true);
            Update();
            Refresh();
        }

        static void Style(Button b, bool on)
        {
            b.BackColor = on ? C_SOFT : Color.White;
            b.ForeColor = on ? C_PRI : C_SUB;
            b.Font = new Font("Microsoft YaHei UI", 9.5f, on ? FontStyle.Bold : FontStyle.Regular);
        }
    }

    /// <summary>出预览图用：切到文件夹移动页，展示 v2.7.0 的新区域</summary>
    internal void ShowFolderPage() => SwitchTab(1);

    /// <summary>自检/预览用：切到定时执行页</summary>
    internal void ShowSchedulePage() => SwitchTab(2);

    private void BuildLogPage()
    {
        var bar = new Panel { Dock = DockStyle.Bottom, Height = 52, BackColor = C_BG };
        var clear = Btn("清空日志", 96);
        clear.Location = new Point(0, 12);
        clear.Click += (s, e) => _logBox.Items.Clear();
        bar.Controls.Add(clear);
        bar.Controls.Add(new Label
        {
            Text = "日志仅保留本次运行（最多 2000 条）",
            ForeColor = C_SUB, AutoSize = true, Location = new Point(108, 18)
        });

        _logBox = new ListBox
        {
            Dock = DockStyle.Fill, BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 9.5f), IntegralHeight = false, HorizontalScrollbar = true
        };

        _pageLog.Controls.Add(bar);      // 先加 Bottom，再加 Fill
        _pageLog.Controls.Add(_logBox);
    }

    // ================= 通用控件工具 =================

    internal static void EnableDoubleBuffer(Control c)
    {
        var pi = typeof(Control).GetProperty("DoubleBuffered",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Public);
        if (pi != null) pi.SetValue(c, true, null);
    }

    internal static Button Btn(string text, int width)
    {
        var b = new Button
        {
            Text = text, FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = C_TX,
            Size = new Size(width, 28), Font = new Font("Microsoft YaHei UI", 9f),
            AutoSize = false, UseVisualStyleBackColor = false
        };
        b.FlatAppearance.BorderColor = C_LINE;
        b.FlatAppearance.BorderSize = 1;
        return b;
    }

    internal static Panel NewCard(int height, int width)
    {
        var p = new Panel
        {
            Height = height, Width = width, BackColor = C_CARD, BorderStyle = BorderStyle.FixedSingle,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        EnableDoubleBuffer(p);
        return p;
    }

    internal static Label CardTitle(string text)
    {
        return new Label
        {
            Text = text, Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold),
            ForeColor = C_TX, Location = new Point(14, 10), AutoSize = true
        };
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

    /// <summary>.NET Framework 的 TextBox 没有 PlaceholderText，用系统 Cue Banner 实现浅灰提示文字</summary>
    internal static void SetCue(TextBox tb, string cue)
    {
        if (tb == null || string.IsNullOrEmpty(cue)) return;
        void Apply(object s, EventArgs e)
        {
            try { SendMessage(tb.Handle, 0x1501 /*EM_SETCUEBANNER*/, (IntPtr)1, cue); } catch { }
        }
        tb.HandleCreated += (s, e) => Apply(s, e);
        if (tb.IsHandleCreated) Apply(tb, EventArgs.Empty);
    }

    /// <summary>
    /// 句柄创建后直接用 WM_SETICON 设任务栏大/小图标。
    /// 只设 Form.Icon 在部分系统上任务栏仍会显示默认图标，这里双保险。
    /// </summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            if (_bigIcon == null) _bigIcon = LoadIconAt(32);
            if (_smallIcon == null) _smallIcon = LoadIconAt(16);
            if (_bigIcon != null) SendMessagePtr(Handle, WM_SETICON, (IntPtr)ICON_BIG, _bigIcon.Handle);
            if (_smallIcon != null) SendMessagePtr(Handle, WM_SETICON, (IntPtr)ICON_SMALL, _smallIcon.Handle);
        }
        catch (Exception ex) { _iconError = ex.Message; }
    }

    internal static string _iconError = "";

    private bool _iconDone;

    /// <summary>
    /// 窗口真正显示后再把图标重设一遍并重绘边框。
    /// 只设 Form.Icon 时，个别系统版本上任务栏按钮可能保留创建时的旧图标。
    /// </summary>
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ReapplyIcon();
        // 首次显示后挂背景刷：此刻所有子控件句柄都在，能拿到全部窗口类
        ApplyWindowBackgroundFix("OnShown");
    }

    /// <summary>
    /// 窗口宽度变了就重建（卡片宽度是按 _board 宽度算死的，靠 Anchor 缩放会让内部
    /// 固定坐标的控件越界）。拖动边框会连发多次 Resize，所以走防抖。
    /// </summary>
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_board == null || _board.IsDisposed || !IsHandleCreated) return;

        if (_resizeTimer == null)
        {
            _resizeTimer = new System.Windows.Forms.Timer { Interval = 120 };
            _resizeTimer.Tick += (s, ev) =>
            {
                _resizeTimer.Stop();
                if (IsDisposed || _board == null || _board.IsDisposed) return;
                EnsureLayoutWidth();
            };
        }
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private System.Windows.Forms.Timer _resizeTimer;

    private void ReapplyIcon(bool force = false)
    {
        if (_iconDone && !force) return;
        try
        {
            if (_bigIcon == null) _bigIcon = LoadIconAt(32);
            if (_smallIcon == null) _smallIcon = LoadIconAt(16);
            // Icon 属性只赋一次：每次 new 一个 Icon 都会多占一个 GDI 句柄，
            // 反复最小化/恢复会让句柄无上限累积，最终图标就设不上了。
            if (!_iconDone && _appIcon != null) Icon = new Icon(_appIcon, 32, 32);
            if (_bigIcon != null) SendMessagePtr(Handle, WM_SETICON, (IntPtr)ICON_BIG, _bigIcon.Handle);
            if (_smallIcon != null) SendMessagePtr(Handle, WM_SETICON, (IntPtr)ICON_SMALL, _smallIcon.Handle);

            if (force)
                RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero,
                    RDW_FRAME | RDW_INVALIDATE | RDW_ALLCHILDREN);
            _iconDone = true;
        }
        catch (Exception ex) { _iconError = ex.Message; }
    }

    private const uint RDW_INVALIDATE = 0x0001;
    private const uint RDW_FRAME = 0x0400;
    private const uint RDW_ALLCHILDREN = 0x0080;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RedrawWindow")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    /// <summary>按指定尺寸取图标帧（ICO 里有 16/24/32/48/64/128，全 BMP 帧）</summary>
    internal static Icon LoadIconAt(int size)
    {
        try
        {
            var asm = typeof(MainForm).Assembly;
            var res = asm.GetManifestResourceNames()
                         .FirstOrDefault(n => n.EndsWith("app.ico", StringComparison.OrdinalIgnoreCase));
            if (res != null)
                using (var s = asm.GetManifestResourceStream(res))
                    if (s != null) return new Icon(s, size, size);
        }
        catch { }
        try { return new Icon(Application.ExecutablePath, size, size); } catch { }
        return null;
    }

    /// <summary>加载程序图标：优先嵌入资源（单文件/exe 都稳），其次 exe 关联图标</summary>
    internal static Icon LoadAppIcon()
    {
        try
        {
            var asm = typeof(MainForm).Assembly;
            var res = asm.GetManifestResourceNames()
                         .FirstOrDefault(n => n.EndsWith("app.ico", StringComparison.OrdinalIgnoreCase));
            if (res != null)
                using (var s = asm.GetManifestResourceStream(res))
                    if (s != null) return new Icon(s);
        }
        catch { }
        try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        return null;
    }
}
