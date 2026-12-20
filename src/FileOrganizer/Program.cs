using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace FileOrganizer;

internal static partial class Program
{
    private static readonly StringBuilder Report = new StringBuilder();

    private static void Print(string line)
    {
        Console.WriteLine(line);
        Report.AppendLine(line);
    }

    /// <summary>
    /// 注意：这里不要调用 SetCurrentProcessExplicitAppUserModelID。
    /// 设了显式 AUMID 却没有在开始菜单注册对应快捷方式时，Win10/11 任务栏会认为
    /// 这是"未知应用"从而显示系统默认图标，比不设更糟。
    /// 不设 AUMID 时任务栏按 exe 路径分组、取 exe 图标（配合 fix_icon_id.py 把图标组
    /// ID 改成 1），图标就能正确显示。
    /// </summary>
    [STAThread]
    private static void Main(string[] args)
    {

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // ===== 诊断入口统一闸门（必须在任何业务代码之前）=====
        // 教训：2026-11-22 诊断进程用示例配置跑完后，窗口关闭仍把示例写进了用户真实配置。
        // 现在除 --backups / --restore（本来就要操作真实目录）外，其余诊断一律进沙箱。
        if (args.Length > 0 && args[0].StartsWith("--"))
        {
            if (args[0] == "--backups")
            {
                Print("CONFIG_DIR " + ConfigStore.Dir);
                foreach (var row in ConfigStore.ListBackups()) Print("  " + row);
                Flush();
                return;
            }

            if (args[0] == "--restore")
            {
                int n;
                if (args.Length < 2 || !int.TryParse(args[1], out n) || n < 0 || n > 5)
                {
                    Print("用法：--restore <1|2|3|4|5|0>   0 = config.last.json（仅恢复已存在的历史文件）");
                    Flush();
                    return;
                }
                string msg;
                Print((ConfigStore.RestoreBackup(n, out msg) ? "RESTORE_OK " : "RESTORE_FAIL ") + msg);
                Flush();
                return;
            }

            // 图标缓存修复：不读写配置，只处理 %LocalAppData% 下的外壳缓存，
            // 与托盘菜单「修复任务栏图标…」走同一套 IconFix 逻辑，供脚本化调用。
            if (args[0] == "--iconfix")
            {
                string d;
                bool ok = IconFix.TryFix(out d);
                Print("ICONFIX " + (ok ? "OK " : "FAIL ") + d);
                Flush();
                return;
            }

            ConfigStore.BlockRealWrite = true;      // 兜底闸门
            ConfigStore.UseSandbox(args[0]);        // 写入全部转到临时目录
            Print("SANDBOX " + ConfigStore.Dir);
        }

        if (args.Length > 0 && args[0] == "--res")
        {
            foreach (var n in typeof(MainForm).Assembly.GetManifestResourceNames()) Print("RES " + n);
            var ico = MainForm.LoadIconAt(32);
            Print("ICON32 " + (ico == null ? "NULL" : ico.Width + "x" + ico.Height));
            Print("ICONERR " + (MainForm._iconError == "" ? "(none)" : MainForm._iconError));
            Flush();
            return;
        }

        if (args.Length > 0 && args[0] == "--selfcheck")
        {
            var form = new MainForm();
            form.Show();
            Application.DoEvents();
            var errors = form.CheckLayout();
            foreach (var e in errors) Print("LAYOUT " + e);
            Print("LAYOUT_TOTAL " + errors.Count);

            // 证明"摘要控件"这条断言真的在跑（不是空跑）：累计检查过的卡片数必须 > 0 且全部带摘要
            Print($"SUMMARY_CTRL {form._sumOk}/{form._sumChecked} 张规则卡片带摘要控件 " +
                  (form._sumChecked > 0 && form._sumOk == form._sumChecked ? "OK" : "FAIL"));
            // v3.2.3：切回来黑屏的根因是窗口类背景刷为黑色 → 这里断言它已被换成界面底色
            Print("CLASSBRUSH_FIX " + MainForm.ClassBrushFix);
            Print("CLASSBRUSH_OK " +
                  (MainForm.ClassBrushFix.StartsWith("OnShown") ? "OK" : "FAIL(背景刷没挂上)"));
            Print($"FOLDER_SUMMARY_CTRL {form._folderSumOk}/{form._folderSumChecked} 张文件夹卡片带摘要控件 " +
                  (form._folderSumChecked > 0 && form._folderSumOk == form._folderSumChecked ? "OK" : "FAIL"));
            foreach (var line in form.CheckFolderFeatures()) Print(line);

            // v3.3.4：验证「开始整理文件」用的过滤器不会把文件夹任务一起带跑。
            // 只在临时目录建计划、不执行任何搬移，也不碰真实配置。
            var sepTmp = Path.Combine(Path.GetTempPath(), "FileOrganizer-sepcheck-" + Guid.NewGuid().ToString("N"));
            try
            {
                var sepSrc = Path.Combine(sepTmp, "源");
                var sepSub = Path.Combine(sepSrc, "子A");
                var sepFileSrc = Path.Combine(sepTmp, "文件源");
                Directory.CreateDirectory(sepSub);
                Directory.CreateDirectory(sepFileSrc);
                File.WriteAllText(Path.Combine(sepFileSrc, "a.txt"), "x");
                File.WriteAllText(Path.Combine(sepSub, "内容.txt"), "x");
                var sepCfg = new AppConfig();
                var sepG = new RuleGroup { Name = "文件组" };
                sepG.Rules.Add(new FileRule
                {
                    Name = "文件规则", SourceDir = sepFileSrc, Prefix = "a", Suffix = "txt",
                    DoCopy = true, CopyTarget = Path.Combine(sepTmp, "文件目标")
                });
                sepCfg.Groups.Add(sepG);
                sepCfg.FolderTasks.Add(new FolderTask
                {
                    Name = "文件夹任务", SourceDir = sepSrc, Subdirs = new List<string> { "子A" },
                    DoMove = true, MoveTarget = Path.Combine(sepTmp, "移动目标")
                });
                var sepEng = new Engine(sepCfg, new Engine.Options { Dup = "rename" }, (k, m) => { }, (i, n) => { }, () => false);
                var sepMixed = sepEng.BuildPlanReport("自检");
                var sepFiles = sepEng.BuildPlanReport("自检", filter: MainForm.ManualFileFilter());
                bool sepOk = sepMixed.Items.Any(p => p.Kind == "文件夹") && sepMixed.Items.Any(p => p.Kind == "文件") &&
                             sepFiles.Items.Count > 0 && sepFiles.Items.All(p => p.Kind == "文件");
                Print("MANUAL_FILE_ONLY " + (sepOk
                    ? "OK(混合计划含文件夹+文件，文件入口只跑文件)"
                    : "FAIL mixed=" + sepMixed.Items.Count + " only=" + sepFiles.Items.Count));
            }
            catch (Exception ex) { Print("MANUAL_FILE_ONLY FAIL " + ex.Message); }
            finally { try { Directory.Delete(sepTmp, true); } catch { } }

            foreach (var line in form.CheckScheduleFeatures()) Print(line);
            foreach (var line in form.CheckUiFeatures()) Print(line);
            RunOverwritePersistCheck();
            RunOptionDefaultCheck();
            Flush();
            return;
        }

        if (args.Length > 0 && args[0] == "--shot" && args.Length > 1)
        {
            // 程序内部 DrawToBitmap：不依赖前台窗口/最小化，出包预览图用这个
            bool expand = args.Length > 2 && args[2] == "expand";
            bool demo = args.Length > 2 && args[2] == "demo";
            bool sched = args.Length > 2 && (args[2] == "sched" || args[2] == "schedexp");
            bool folder = args.Length > 2 && args[2] == "folder";   // v2.9.0：文件夹移动页预览
            var form = (demo || sched || folder) ? new MainForm(DemoConfig()) : new MainForm();
            form.Show();
            Application.DoEvents();
            if (sched)
            {
                form.ShowSchedulePage();       // 定时执行页预览（demo 配置）
                form.Size = new Size(1010, 1200);
                Application.DoEvents();
                if (args[2] == "schedexp")
                {
                    form.ExpandAllSchedules(); // 展开全部定时卡片：三种触发方式的参数区要能直接看
                    Application.DoEvents();
                }
            }
            if (folder)
            {
                form.ShowFolderPage();         // 文件夹移动页预览（demo 配置，不暴露用户路径）
                Application.DoEvents();
            }
            // demo 用示例配置（含新默认：包含匹配已勾选），停在规则页让「选项与执行」里的勾选可见
            if (expand)
            {
                form.ExpandAll();
                form.Size = new Size(1010, 1180);   // 展开态内容更高，加高窗口便于看图
                Application.DoEvents();
            }
            form.ActiveControl = null;
            DeselectAll(form);

            form.Invalidate(true);
            form.Refresh();
            Application.DoEvents();
            form.Location = new Point(-32000, 0);
            Application.DoEvents();

            using (var bmp = new Bitmap(form.Width, form.Height))
            {
                form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                bmp.Save(args[1], ImageFormat.Png);
            }
            Print("SHOT_SAVED " + args[1]);
            Flush();
            return;
        }

        if (args.Length > 0 && args[0] == "--screenshot" && args.Length > 1)
        {
            // 真实屏幕截图：走 GDI 视觉样式，与 --shot 的 DrawToBitmap 对照。
            // 只用于诊断"用户看到的框线"和"自截图"不一致的问题，demo 配置 + 沙箱。
            bool sched = args.Length > 2 && args[2] == "sched";
            var form = new MainForm(DemoConfig());
            form.Show();
            Application.DoEvents();
            if (sched)
            {
                form.ShowSchedulePage();
                form.Size = new Size(1010, 1200);
                Application.DoEvents();
                form.ExpandAllSchedules();
                Application.DoEvents();
            }
            form.ActiveControl = null;
            DeselectAll(form);
            form.Location = new Point(40, 40);
            form.Invalidate(true);
            form.Refresh();
            Application.DoEvents();
            System.Threading.Thread.Sleep(400);
            using (var bmp = new Bitmap(form.Width, form.Height))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(form.PointToScreen(Point.Empty), Point.Empty, bmp.Size);
                bmp.Save(args[1], ImageFormat.Png);
            }
            Print("SCREENSHOT_SAVED " + args[1]);
            Flush();
            return;
        }

        if (args.Length > 0 && args[0] == "--sponsortest" && args.Length > 1)
        {
            // v1.0.0：赞助码弹窗截图核对（比例 2:3、文字不压图），供出包前自查
            var form = new MainForm(DemoConfig());
            form.Show();
            Application.DoEvents();
            using (var img = MainForm.LoadSponsorImage())
            {
                if (img == null) { Print("SPONSOR_IMG missing"); Flush(); return; }
                Print("SPONSOR_IMG " + img.Width + "x" + img.Height);
                using (var dlg = form.CreateSponsorDialog(img))
                {
                    dlg.Show();
                    Application.DoEvents();
                    dlg.Location = new Point(-32000, 0);
                    Application.DoEvents();
                    using (var bmp = new Bitmap(dlg.Width, dlg.Height))
                    {
                        dlg.DrawToBitmap(bmp, new Rectangle(0, 0, dlg.Width, dlg.Height));
                        bmp.Save(args[1], ImageFormat.Png);
                    }
                    Print("SPONSOR_SHOT_SAVED " + args[1]);
                }
            }
            Flush();
            return;
        }

        if (args.Length > 0 && args[0] == "--movetest")
        {
            RunMoveTest();
            return;
        }

        if (args.Length > 0 && args[0] == "--undotest")
        {
            RunUndoTest();
            return;
        }

        if (args.Length > 0 && args[0] == "--probe")
        {
            RunProbe(args.Length > 1 ? args[1] : null);
            return;
        }

        if (args.Length > 0 && args[0] == "--tray")
        {
            RunTrayCheck();
            return;
        }

        if (args.Length > 0 && args[0] == "--residue")
        {
            RunResidueCheck(args.Length > 1 ? args[1] : null);
            return;
        }

        if (args.Length > 0 && args[0] == "--blacktest")
        {
            // 黑屏量化自检：最小化恢复 / 被遮挡后重新露出，期间高频抓屏统计近黑像素占比。
            // 间隔必须 ≤5ms，30ms 会漏掉黑帧（Tkinter 那个项目就是这么被假通过的）。
            RunBlackCheck(args.Length > 1 ? args[1] : null,
                          args.Length > 2 && args[2] == "nocap");
            return;
        }

        if (args.Length > 0 && args[0] == "--safety")
        {
            RunSafetyCheck();
            return;
        }

        if (args.Length > 0 && args[0] == "--pathtest")
        {
            RunPathTest();
            return;
        }

        if (args.Length > 0 && args[0] == "--icon")
        {
            RunIconCheck();
            return;
        }

        if (args.Length > 0 && args[0] == "--foldertest")
        {
            RunFolderTest();
            return;
        }

        if (args.Length > 0 && args[0] == "--scheduletest")
        {
            RunScheduleTest();
            return;
        }

        if (args.Length > 0 && args[0] == "--timertest")
        {
            RunTimerTest();
            return;
        }

        if (args.Length > 0 && args[0] == "--csvtest")
        {
            // 只读一个 CSV，打印解析结果；用来确认"文件夹任务区块"到底被识别了多少条
            var path = args.Length > 1 ? args[1] : "";
            if (!File.Exists(path)) { Print("CSV_NOT_FOUND " + path); Flush(); return; }
            try
            {
                var (cc, note) = CsvRules.Import(File.ReadAllText(path));
                Print("CSV_FILE " + path);
                Print("CSV_GROUPS " + cc.Groups.Count + " 规则 " + cc.Groups.Sum(g => g.Rules.Count));
                Print("CSV_FOLDERTASKS " + cc.FolderTasks.Count);
                foreach (var t in cc.FolderTasks)
                    Print("  FOLDER " + t.Name + " | 启用=" + t.Enabled + " | 子文件夹=" + string.Join("|", t.Subdirs) +
                          " | 移动=" + t.DoMove + "→" + t.MoveTarget + " | 复制=" + t.DoCopy + "→" + t.CopyTarget);
                Print("CSV_NOTE " + note.Replace("\n", " "));
            }
            catch (Exception ex) { Print("CSV_FAIL " + ex.Message); }
            Flush();
            return;
        }

        if (args.Length > 0 && args[0] == "--autostarttest")
        {
            RunAutoStartTest();
            return;
        }

        Application.Run(new MainForm());
    }

    /// <summary>
    /// 路径识别自检：本地盘、网络盘（含 WebDAV 挂载）、UNC、网址、格式错，都要判对，
    /// 否则执行前的预检会误报或漏报。
    /// </summary>
    private static void RunPathTest()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "fo-pathtest-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        Directory.CreateDirectory(tmp);

        void Case(string label, string path, Func<PathCheck.Result, bool> ok, string expect)
        {
            PathCheck.Result r;
            try { r = PathCheck.CheckNow(path); }
            catch (Exception ex) { Print("PATH " + label + " 抛异常 " + ex.Message + " FAIL"); return; }
            Print("PATH " + label + " kind=" + r.Kind + " exists=" + r.Exists + " writable=" + r.Writable +
                  (ok(r) ? " OK" : " FAIL(期望 " + expect + ")"));
        }

        Case("本地临时目录", tmp, r => r.Kind == PathKind.LocalFixed && r.Usable && r.Writable, "本地可读可写");
        Case("本地不存在的目录", Path.Combine(tmp, "no-such-dir-xyz"), r => !r.Usable && !r.Exists, "不可用");
        Case("网址", "https://dav.example.com/files", r => r.Kind == PathKind.WebUrl, "识别为网址");
        Case("UNC 网络路径", @"\\127.0.0.1\share-not-exist", r => r.Kind == PathKind.Unc, "识别为网络路径");
        Case("空路径", "", r => r.Kind == PathKind.Empty, "空");
        Case("格式不对", "abc", r => r.Kind == PathKind.Bad, "格式不对");

        try { Directory.Delete(tmp, true); } catch { }

        int net = 0;
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Network) continue;
            net++;
            Print("PATH_DRIVE 网络盘 " + d.Name + " ready=" + (d.IsReady ? "是" : "否"));
        }
        Print("PATH_NETWORK_DRIVES " + net);

        Flush();
    }

    /// <summary>
    /// 配置安全自检：证明诊断进程跑完不会动用户的真实配置。
    /// 记录真实 config.json 的 MD5/大小/时间 → 故意走最容易闯祸的路径
    /// （用示例配置建窗体 → 保存 → 关窗触发落盘）→ 再比对，必须一字不变。
    /// </summary>
    private static void RunSafetyCheck()
    {
        var real = Path.Combine(ConfigStore.RealDir, "config.json");

        Func<string> snapshot = () =>
        {
            if (!File.Exists(real)) return "(不存在)";
            var fi = new FileInfo(real);
            return "md5=" + Md5(real) + " len=" + fi.Length + " mtime=" + fi.LastWriteTime.ToString("HH:mm:ss");
        };

        var before = snapshot();
        Print("REAL_BEFORE " + before);
        Print("SANDBOX_MODE " + (ConfigStore.Sandboxed ? "ON" : "OFF(危险)"));
        Print("BLOCK_REAL_WRITE " + (ConfigStore.BlockRealWrite ? "ON" : "OFF(危险)"));

        // 最坏路径：示例配置 + 显式保存 + 关窗落盘
        var demo = DemoConfig();
        var form = new MainForm(demo);
        form.Show();
        Application.DoEvents();
        ConfigStore.Save(demo);
        form.ExitApp();
        Application.DoEvents();

        var after = snapshot();
        Print("REAL_AFTER  " + after);
        Print(before == after ? "SAFETY_OK 真实配置一个字节都没动" : "SAFETY_FAIL 真实配置被改动了！");

        // 单份验证：连续保存 6 次（内容各不相同），目录里只应有 config.json 一份，且是最后一次的内容
        for (int i = 0; i < 6; i++)
        {
            var c = DemoConfig();
            if (c.Groups.Count > 0) c.Groups[0].Name = "单份测试" + i;
            ConfigStore.Save(c);
        }
        var cfgFiles = Directory.GetFiles(ConfigStore.Dir)
                                .Select(Path.GetFileName)
                                .Where(x => x.StartsWith("config"))
                                .OrderBy(x => x).ToArray();
        Print("CONFIG_FILES " + string.Join(", ", cfgFiles));
        var lastText = File.ReadAllText(Path.Combine(ConfigStore.Dir, "config.json"));
        Print(lastText.Contains("单份测试5") ? "SINGLE_OK 只留 config.json，且是最新版" : "SINGLE_FAIL 最新版内容不对");
        Print(cfgFiles.All(x => x == "config.json") ? "NO_BACKUP_OK 没有产生任何备份文件" : "NO_BACKUP_FAIL 仍产生了备份文件");

        var again = snapshot();
        Print("REAL_AFTER_ROTATE " + again);
        Print(again == before ? "SAFETY_OK_2 保存测试后真实配置仍未动" : "SAFETY_FAIL_2 保存测试动了真实配置！");

        try
        {
            var files = Directory.GetFiles(ConfigStore.Dir)
                                 .Select(f => Path.GetFileName(f)).OrderBy(x => x).ToArray();
            Print("SANDBOX_FILES " + string.Join(", ", files));
        }
        catch { }

        Flush();
    }

    private static string Md5(string path)
    {
        using (var md5 = System.Security.Cryptography.MD5.Create())
        using (var fs = File.OpenRead(path))
            return BitConverter.ToString(md5.ComputeHash(fs)).Replace("-", "");
    }

    /// <summary>
    /// 规则跨组移动的界面级验证：移动后
    /// ① 规则归属真的变了 ② 目标组自动展开 ③ 规则卡片真的挂到目标组卡片里（不是只改了数据）
    /// ④ 卡片纵向依然连续（不出现空白/错位）。
    /// </summary>
    /// <summary>
    /// 「撤销上次」闭环自检：在沙箱里造文件 → 引擎执行 → 台账落盘 → UndoEngine 回退 → 校验。
    /// 绝不碰真实目录（本参数在 Main 开头已被塞进沙箱，BlockRealWrite 也开着）。
    /// </summary>
    private static void RunUndoTest()
    {
        Print("UNDO_DIR " + ConfigStore.Dir);
        var root = Path.Combine(ConfigStore.Dir, "undo-selftest");
        var src = Path.Combine(root, "源");
        var dst = Path.Combine(root, "目标");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);

        // 三个场景：普通复制 / 普通移动 / 覆盖（带备份）
        var fCopy = Path.Combine(src, "甲.txt");
        var fMove = Path.Combine(src, "乙.txt");
        var fOver = Path.Combine(src, "丙.txt");
        var fOverTarget = Path.Combine(dst, "丙.txt");
        File.WriteAllText(fCopy, "复制内容");
        File.WriteAllText(fMove, "移动内容");
        File.WriteAllText(fOver, "新内容");
        File.WriteAllText(fOverTarget, "旧内容-必须能还原");

        var cfg = new AppConfig { Options = new AppOptions { Dup = "overwrite", BackupOverwritten = true } };
        cfg.Groups.Add(new RuleGroup { Name = "G", Rules = new List<FileRule>
        {
            new FileRule { Name = "复制甲", SourceDir = src, Prefix = "甲", Suffix = "txt", Enabled = true,
                           DoCopy = true, CopyTarget = dst },
            new FileRule { Name = "移动乙", SourceDir = src, Prefix = "乙", Suffix = "txt", Enabled = true,
                           DoMove = true, MoveTarget = dst },
            new FileRule { Name = "覆盖丙", SourceDir = src, Prefix = "丙", Suffix = "txt", Enabled = true,
                           DoMove = true, MoveTarget = dst, DoCopy = false }
        }});

        var opt = new Engine.Options { Dup = "overwrite", OverwriteConfirmed = true, BackupOverwritten = true };
        var eng = new Engine(cfg, opt, (k, m) => Print("  LOG " + k + " " + m), (i, n) => { }, () => false);
        var res = eng.Execute("自检");
        Print("UNDO_EXEC " + res + " 台账项 " + (res.Undo == null ? 0 : res.Undo.Entries.Count));

        bool saveOk = UndoStore.Save(res.Undo, out var saveMsg);
        Print("UNDO_SAVE " + (saveOk ? "OK" : "FAIL") + " " + saveMsg);
        var loaded = UndoStore.Load();
        Print("UNDO_LOAD " + (loaded != null && loaded.Entries.Count == res.Undo.Entries.Count ? "OK" : "FAIL"));

        var ur = UndoEngine.Run(loaded, (k, m) => Print("  UNDO " + k + " " + m));
        Print("UNDO_RESULT " + ur.Summary);

        // ---- 断言 ----
        Print("UNDO_COPY_SRC " + (File.Exists(fCopy) ? "OK(源文件始终在)" : "FAIL"));
        Print("UNDO_COPY_DEST " + (!File.Exists(Path.Combine(dst, "甲.txt")) ? "OK(副本已删)" : "FAIL(副本还在)"));
        Print("UNDO_MOVE_SRC " + (File.Exists(fMove) && File.ReadAllText(fMove) == "移动内容" ? "OK(已搬回原处)" : "FAIL"));
        Print("UNDO_MOVE_DEST " + (!File.Exists(Path.Combine(dst, "乙.txt")) ? "OK(目标已清)" : "FAIL"));
        Print("UNDO_OVERWRITE " + (File.Exists(fOverTarget) && File.ReadAllText(fOverTarget) == "旧内容-必须能还原"
              ? "OK(被覆盖的原文件已还原)" : "FAIL(原文件没还原)"));

        // 二次撤销必须被拒绝，不能重复删
        string m2;
        UndoStore.MarkUndone(loaded, out m2);
        var again = UndoEngine.Run(UndoStore.Load(), null);
        Print("UNDO_TWICE " + (again.Ok == 0 && again.Fail == 0 ? "OK(已标记，不再二次回退)" : "FAIL(重复撤销)"));

        // 台账必须留在沙箱，真实目录不能被碰
        Print("UNDO_SANDBOX " + (ConfigStore.Sandboxed ? "OK" : "FAIL(未进沙箱)"));
        Flush();
    }

    private static void RunMoveTest()
    {
        var cfg = DemoConfig();
        var form = new MainForm(cfg);
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(0, 0);
        form.Size = new Size(970, 700);
        form.Show();
        Pump(300);
        form.ExpandAll();
        Pump(300);

        var from = cfg.Groups[0];
        var target = cfg.Groups[1];
        var rule = from.Rules[0];
        int fromBefore = from.Rules.Count, toBefore = target.Rules.Count;

        // 先验菜单本身：组多时别的组都要列出来（用户靠它挑目标组）
        var menu = form.BuildMoveMenu(rule);
        if (menu == null) Print("MOVE_MENU FAIL(空)");
        else
        {
            var texts = menu.Items.Cast<ToolStripItem>()
                                   .Select(i => i is ToolStripSeparator ? "---" : i.Text).ToArray();
            var targets = menu.Items.Cast<ToolStripItem>()
                                    .Count(i => i is ToolStripMenuItem && i.Text.Contains("条）"));
            // 「移到」菜单只列一遍其他组（复制已拆到独立的复制菜单）
            int expectTargets = cfg.Groups.Count - 1;
            Print("MOVE_MENU 目标组项 " + targets + " / 应有 " + expectTargets +
                  (targets == expectTargets ? " OK" : " FAIL"));
            // 关键回归断言：「移到」菜单里绝不能再出现"复制"，否则又会误点成复制
            bool hasCopy = texts.Any(t => t.Contains("复制"));
            Print("MOVE_MENU_NO_COPY " + (!hasCopy ? "OK(移到菜单无复制项)" : "FAIL(移到菜单混入了复制)"));
            Print("MOVE_MENU_ITEMS " + string.Join(" | ", texts));
            menu.Dispose();
        }

        form.MoveRuleTo(rule, target);
        Pump(500);

        // ---- 菜单点击的真实路径：不能崩，且必须"菜单关了才动界面" ----
        // 崩溃原因：Click 里同步重建会 Dispose 掉菜单的 owner（规则卡片里的「移到」按钮），
        // 菜单收尾时访问已释放对象 → "无法访问已释放的对象。对象名：ContextMenuStrip"。
        {
            var g = cfg.Groups.FirstOrDefault(x => x.Rules.Count >= 2);
            if (g == null) Print("MOVE_CLICK SKIP(没有含 2 条以上规则的组)");
            else
            {
                var r = g.Rules[0];
                var second = g.Rules[1];
                var m2 = form.BuildMoveMenu(r);
                var down = m2.Items.Cast<ToolStripItem>()
                                    .OfType<ToolStripMenuItem>()
                                    .FirstOrDefault(i => i.Text == "在本组内下移");
                if (down == null) Print("MOVE_CLICK FAIL(找不到「在本组内下移」)");
                else
                {
                    down.PerformClick();
                    // 立刻检查：此时必须还没换位置（说明是延迟到菜单收尾之后执行）
                    bool deferred = ReferenceEquals(g.Rules[0], r) && ReferenceEquals(g.Rules[1], second);
                    Pump(400);
                    bool movedAfter = ReferenceEquals(g.Rules[0], second) && ReferenceEquals(g.Rules[1], r);
                    Print("MOVE_CLICK_DEFERRED " + (deferred ? "OK(点击后未立即重建)" : "FAIL(点击时就重建了，会崩)"));
                    Print("MOVE_CLICK_EFFECT " + (movedAfter ? "OK(菜单关闭后已下移)" : "FAIL(没有移动)"));
                    m2.Dispose();
                }
            }
        }

        // ---- 最贴近真实崩溃的路径：菜单 owner 就是卡片里的「移到」按钮 ----
        // 点击后该按钮随卡片一起被 Dispose，菜单收尾若还访问它就会抛
        // "无法访问已释放的对象。对象名：ContextMenuStrip"，进程直接崩。
        {
            var g2 = cfg.Groups.FirstOrDefault(x => x.Rules.Count >= 2);
            Panel card2 = null;
            if (g2 != null) form._ruleCards.TryGetValue(g2.Rules[0].Id, out card2);
            var btn = card2 == null ? null
                    : card2.Controls.OfType<Button>().FirstOrDefault(x => x.Text == "移到");
            if (btn == null) Print("MOVE_CLICK_OWNER SKIP(找不到「移到」按钮)");
            else
            {
                var m3 = form.BuildMoveMenu(g2.Rules[0]);
                m3.Show(btn, new Point(0, btn.Height));
                Pump(200);
                var down3 = m3.Items.Cast<ToolStripItem>().OfType<ToolStripMenuItem>()
                                      .FirstOrDefault(i => i.Text == "在本组内下移");
                if (down3 == null) Print("MOVE_CLICK_OWNER FAIL(找不到菜单项)");
                else
                {
                    down3.PerformClick();
                    Pump(700);
                    Print("MOVE_CLICK_OWNER OK(owner 是规则卡片按钮，点击后未崩)");
                }
            }
        }

        Print($"MOVE_COUNTS 源 {fromBefore}→{from.Rules.Count} 目标 {toBefore}→{target.Rules.Count} " +
              ((from.Rules.Count == fromBefore - 1 && target.Rules.Count == toBefore + 1) ? "OK" : "FAIL"));
        Print("MOVE_OWNERSHIP " + (target.Rules.Contains(rule) && !from.Rules.Contains(rule) ? "OK" : "FAIL"));
        Print("MOVE_TARGET_EXPANDED " + (form._expandedGroups.Contains(target.Id) ? "OK" : "FAIL"));

        bool inTargetCard = false;
        if (form._ruleCards.TryGetValue(rule.Id, out var rc) && rc != null && !rc.IsDisposed)
            inTargetCard = rc.Parent != null && rc.Parent.Parent != null &&
                           form._groupCards.TryGetValue(target.Id, out var gc) && ReferenceEquals(rc.Parent.Parent, gc);
        Print("MOVE_CARD_REPARENT " + (inTargetCard ? "OK" : "FAIL"));

        // 卡片连续性（顶部无空白）
        int expect = form._board.Padding.Top - Math.Abs(form._board.AutoScrollPosition.Y);
        int bad = 0;
        foreach (Control c in form._board.Controls)
        {
            if (Math.Abs(c.Top - expect) > 1) bad++;
            expect += c.Height + 10;
        }
        Print("MOVE_STACK_GAPS " + bad);

        // ---- 组排序：上移/下移必须真的换位置，而且不能丢内容 ----
        var g0 = cfg.Groups[0];
        int groupCount = cfg.Groups.Count;
        int before = cfg.Groups.IndexOf(g0), rulesInG0 = g0.Rules.Count;
        form.MoveGroup(g0, 1);
        int afterDown = cfg.Groups.IndexOf(g0);
        form.MoveGroup(g0, -1);
        int afterUp = cfg.Groups.IndexOf(g0);
        Print("GROUP_ORDER 下移 " + before + "→" + afterDown + "，上移回 " + afterUp +
              ((afterDown == before + 1 && afterUp == before && cfg.Groups.Count == groupCount && g0.Rules.Count == rulesInG0)
                  ? " OK" : " FAIL"));

        // ---- 复制到其他组：目标 +1、原组不变、新规则必须是新 Id ----
        var cFrom = cfg.Groups[0];
        var cTo = cfg.Groups[1];
        var cRule = cFrom.Rules[0];
        int cFromBefore = cFrom.Rules.Count, cToBefore = cTo.Rules.Count;
        form.CopyRuleTo(cRule, cTo);
        var copied = cTo.Rules.LastOrDefault();
        Print("COPY_RULE 原组 " + cFromBefore + "→" + cFrom.Rules.Count +
              "，目标组 " + cToBefore + "→" + cTo.Rules.Count +
              ((cFrom.Rules.Count == cFromBefore && cTo.Rules.Count == cToBefore + 1) ? " OK" : " FAIL"));
        Print("COPY_RULE_ID " + (copied != null && copied.Id != cRule.Id && copied.Prefix == cRule.Prefix
                                     && copied.CopyTarget == cRule.CopyTarget
                                     ? "OK(新 Id、内容一致)" : "FAIL"));

        // ---- 复制菜单：独立的复制菜单里要有跨组项，且不能再有"移到"项 ----
        var copyMenu = form.BuildCopyMenu(cRule);
        if (copyMenu == null) Print("COPY_MENU FAIL(空)");
        else
        {
            var ct = copyMenu.Items.Cast<ToolStripItem>().Select(i => i.Text).ToArray();
            int cross = ct.Count(t => t.Contains("复制到 ⇉"));
            bool hasHere = ct.Contains("在本组复制一份");
            bool hasMove = ct.Any(t => t.Contains("移到 →") || t == "在本组内上移" || t == "在本组内下移");
            Print("COPY_MENU 跨组项 " + cross + " / 应有 " + (cfg.Groups.Count - 1) +
                  ((cross == cfg.Groups.Count - 1 && hasHere) ? " OK" : " FAIL"));
            Print("COPY_MENU_NO_MOVE " + (!hasMove ? "OK(复制菜单无移动项)" : "FAIL(复制菜单混入了移动)"));
            copyMenu.Dispose();
        }

        Flush();
        form.ExitApp();
    }

    /// <summary>
    /// 布局诊断：复现"滚动过之后重建"的坐标系问题。
    /// 用户窗口只有 600 多高、组里有 10 条规则，必然滚动过 —— 这正是出问题的前提。
    /// </summary>
    private static void RunProbe(string outPng)
    {
        var cfg = new AppConfig();
        var g1 = new RuleGroup { Name = "上课相关文档" };
        for (int i = 1; i <= 10; i++)
            g1.Rules.Add(new FileRule
            {
                Name = "规则 " + i, SourceDir = "D:\\录音", Prefix = "讲课_", Suffix = "mp3",
                DoMove = true, MoveTarget = "D:\\归档"
            });
        cfg.Groups.Add(g1);
        var g2 = new RuleGroup { Name = "发心相关" };
        g2.Rules.Add(new FileRule { Name = "发心", SourceDir = "D:\\x", Prefix = "fx", Suffix = "docx", DoCopy = true, CopyTarget = "D:\\y" });
        cfg.Groups.Add(g2);
        cfg.Normalize();

        var form = new MainForm(cfg);
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(0, 0);
        form.Size = new Size(970, 622);
        form.Show();
        Pump(300);
        form.ToggleGroup(cfg.Groups[0]);   // 展开第一组，让内容超出视口（用户就是这样）
        Pump(300);
        Dump("初始");

        form._board.AutoScrollPosition = new Point(0, 500);
        Pump(200);
        Dump("滚动到500");

        // 用"加一条规则"这类结构性重建来复现
        cfg.Groups[0].Rules.Add(new FileRule { Name = "新加的", SourceDir = "D:\\录音", Prefix = "x", Suffix = "mp3" });
        typeof(MainForm).GetMethod("RenderBoard", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Invoke(form, null);
        Pump(300);
        Dump("重建后");

        if (!string.IsNullOrEmpty(outPng))
        {
            form._board.AutoScrollPosition = Point.Empty;
            Pump(250);
            using (var bmp = new Bitmap(form.Width, form.Height))
            {
                form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                bmp.Save(outPng, ImageFormat.Png);
            }
            Print("PROBE_PNG " + outPng);
        }
        Flush();
        form.ExitApp();
    }

    private static void Dump(string tag)
    {
        var f = Application.OpenForms.Count > 0 ? Application.OpenForms[0] as MainForm : null;
        if (f == null || f._board == null) { Print(tag + " NOBOARD"); return; }
        var b = f._board;
        Print($"--- {tag} boardClient={b.ClientSize.Width}x{b.ClientSize.Height} " +
              $"autoPos={b.AutoScrollPosition.X},{b.AutoScrollPosition.Y} " +
              $"display={b.DisplayRectangle.Width}x{b.DisplayRectangle.Height} " +
              $"vscroll={b.VerticalScroll.Visible} pad={b.Padding.Top}");
        int i = 0;
        foreach (Control c in b.Controls)
        {
            Print($"  [{i++}] {c.GetType().Name} top={c.Top} h={c.Height} vis={c.Visible} " +
                  $"screenY={(c.Top + b.AutoScrollPosition.Y)}");
        }
    }

    /// <summary>
    /// 托盘自检：最小化 → 应隐藏到托盘（任务栏按钮让位、托盘图标可见）
    /// → 从托盘恢复 → 应回到任务栏且窗口可见。少一步用户就"找不回窗口"。
    /// </summary>
    private static void RunTrayCheck()
    {
        var form = new MainForm(DemoConfig());
        form.Show();
        Pump(300);
        Print("TRAY_INIT " + form.TrayState);
        Print("TRAY_INIT_TASKBAR " + form.ShowInTaskbar);

        form.WindowState = FormWindowState.Minimized;
        Pump(400);
        Print("TRAY_MIN " + form.TrayState);
        Print("TRAY_MIN_TASKBAR " + form.ShowInTaskbar);
        Print("TRAY_MIN_VISIBLE " + form.Visible);

        form.ShowFromTray();
        Pump(400);
        Print("TRAY_RESTORE " + form.TrayState);
        Print("TRAY_RESTORE_TASKBAR " + form.ShowInTaskbar);
        Print("TRAY_RESTORE_VISIBLE " + form.Visible);
        Print("TRAY_RESTORE_STATE " + form.WindowState);

        // v3.0.0：模拟用户点右上角 ×（CloseReason.UserClosing）。
        // 期望：不真退出（FormClosing 被 Cancel）、窗口隐藏、托盘图标保留。
        form.Close();
        Pump(300);
        Print("TRAY_X_NOT_CLOSED " + (!form.IsDisposed && form.IsHandleCreated ? "OK(点×后窗体仍存活)" : "FAIL"));
        Print("TRAY_X_VISIBLE " + form.Visible);
        Print("TRAY_X_ICON " + form.TrayState);

        // 整窗合成绘制（WS_EX_COMPOSITED 0x02000000）是黑底/线框修复的结构性证据
        int exStyle = GetWindowLong(form.Handle, -20);
        const int WS_EX_COMPOSITED = 0x02000000;
        Print("TRAY_COMPOSITED " + ((exStyle & WS_EX_COMPOSITED) != 0 ? "OK(整窗合成绘制已启用)" : "FAIL"));

        Flush();
        form.ExitApp();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    private const int WM_GETICON = 0x007F;
    private const int ICON_BIG_IDX = 1;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// 图标自检：exe 资源能加载出各尺寸、窗口 ICON_BIG 句柄非空、
    /// 最小化到托盘再恢复（任务栏按钮会重建）后句柄仍在、反复 5 次不失效。
    /// 任务栏画成"白纸"时，先跑这个分清是资源问题还是缓存问题。
    /// </summary>
    private static void RunIconCheck()
    {
        var asm = typeof(MainForm).Assembly;
        var res = asm.GetManifestResourceNames()
                     .FirstOrDefault(n => n.EndsWith("app.ico", StringComparison.OrdinalIgnoreCase));
        Print("ICON_RES " + (res ?? "(找不到内嵌 app.ico) FAIL"));

        foreach (var sz in new[] { 16, 24, 32, 48, 64, 128 })
        {
            var ic = MainForm.LoadIconAt(sz);
            Print($"ICON_LOAD {sz} -> " + (ic == null ? "null FAIL" : ic.Width + "x" + ic.Height + " OK"));
        }

        var form = new MainForm(DemoConfig());
        form.Show();
        Pump(400);

        long g1 = (long)SendMessage(form.Handle, WM_GETICON, (IntPtr)ICON_BIG_IDX, IntPtr.Zero);
        Print("ICON_WM_BIG " + g1 + (g1 != 0 ? " OK" : " FAIL(窗口大图标句柄为空)"));

        // 隐藏到托盘再恢复：ShowInTaskbar 由 false 改回 true，任务栏按钮会重建
        form.HideToTray();
        Pump(500);
        form.ShowFromTray();
        Pump(500);
        long g2 = (long)SendMessage(form.Handle, WM_GETICON, (IntPtr)ICON_BIG_IDX, IntPtr.Zero);
        Print("ICON_AFTER_TRAY " + g2 + (g2 != 0 ? " OK" : " FAIL(托盘恢复后图标丢了)"));

        // 反复往返 5 次：句柄失效 / GDI 句柄泄漏都会在这里暴露
        for (int i = 0; i < 5; i++)
        {
            form.HideToTray(); Pump(120);
            form.ShowFromTray(); Pump(120);
        }
        long g3 = (long)SendMessage(form.Handle, WM_GETICON, (IntPtr)ICON_BIG_IDX, IntPtr.Zero);
        Print("ICON_AFTER_5X " + g3 + (g3 != 0 && g3 == g2 ? " OK(句柄稳定)" : " FAIL"));
        Print("ICON_CACHE_FILES " + IconFix.CountCacheFiles() + " 个（图标缓存，非 0 属正常）");
        Print("ICON_ERR (" + (MainForm._iconError ?? "none") + ")");

        Flush();
        form.ExitApp();
    }

    /// <summary>抓窗口当前真实像素（PrintWindow 不触发子控件重绘，能真实反映"残留"）</summary>
    private static Bitmap Grab(Form form)
    {
        var bmp = new Bitmap(form.Width, form.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            IntPtr hdc = g.GetHdc();
            try { PrintWindow(form.Handle, hdc, 2 /*PW_RENDERFULLCONTENT*/); }
            finally { g.ReleaseHdc(hdc); }
        }
        return bmp;
    }

    private static void Pump(int ms)
    {
        var end = DateTime.Now.AddMilliseconds(ms);
        while (DateTime.Now < end) { Application.DoEvents(); System.Threading.Thread.Sleep(15); }
    }

    /// <summary>
    /// 残留自检：折叠态 → 就地全部展开 → 就地全部折叠，把最后一张与第一张逐像素比对。
    /// 有任何差异都说明折叠后没擦干净（残留）。--residue [out.png] 可另存对照图。
    /// </summary>
    private static void RunResidueCheck(string outPng)
    {
        var cfg = DemoConfig();
        var form = new MainForm(cfg);
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(0, 0);
        form.Show();
        Pump(300);

        Bitmap a = null, b = null, c = null;
        try
        {
            form.CollapseAll();
            Pump(250);
            a = Grab(form);

            foreach (var g in cfg.Groups)
            {
                if (!form._expandedGroups.Contains(g.Id)) form.ToggleGroup(g);
                foreach (var r in g.Rules)
                    if (!form._expandedRules.Contains(r.Id)) form.ToggleRule(r);
            }
            Pump(300);
            b = Grab(form);

            foreach (var g in cfg.Groups)
            {
                foreach (var r in g.Rules)
                    if (form._expandedRules.Contains(r.Id)) form.ToggleRule(r);
                if (form._expandedGroups.Contains(g.Id)) form.ToggleGroup(g);
            }
            Pump(300);
            c = Grab(form);

            // 只比对客户区：标题栏由 DWM 绘制，会随窗口激活状态变灰/变白，那是环境噪声不是残留。
            // 注意 Control.ClientRectangle 的 Left/Top 恒为 0，必须换算成相对窗口的偏移。
            var cs = form.RectangleToScreen(form.ClientRectangle);
            int cx0 = Math.Max(cs.Left - form.Left, 0);
            int cy0 = Math.Max(cs.Top - form.Top, 0);
            int cx1 = Math.Min(cx0 + form.ClientSize.Width, a.Width);
            int cy1 = Math.Min(cy0 + form.ClientSize.Height, a.Height);

            int diff = 0, minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            for (int y = cy0; y < cy1; y++)
            {
                for (int x = cx0; x < cx1; x++)
                {
                    if (a.GetPixel(x, y).ToArgb() == c.GetPixel(x, y).ToArgb()) continue;
                    diff++;
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }

            // 仪器自检：折叠态与展开态必须不同，否则说明抓图没抓到内容，上面的 0 是假的
            int diffAB = 0;
            for (int y = cy0; y < cy1; y++)
                for (int x = cx0; x < cx1; x++)
                    if (a.GetPixel(x, y).ToArgb() != b.GetPixel(x, y).ToArgb()) diffAB++;
            Print("RESIDUE_CHECK_AB " + (diffAB > 2000 ? "OK(展开态确实不同 " + diffAB + " 像素)" : "FAIL(抓图无效 diffAB=" + diffAB + ")"));

            Print("RESIDUE_DIFF " + diff);
            if (diff > 0)
                Print("RESIDUE_BOX " + minX + "," + minY + " - " + maxX + "," + maxY);
            else
                Print("RESIDUE_BOX none");

            if (!string.IsNullOrEmpty(outPng))
            {
                a.Save(outPng.Replace(".png", "-1折叠.png"), ImageFormat.Png);
                b.Save(outPng.Replace(".png", "-2展开.png"), ImageFormat.Png);
                c.Save(outPng.Replace(".png", "-3再折叠.png"), ImageFormat.Png);
            }
            Flush();
        }
        finally
        {
            a?.Dispose(); b?.Dispose(); c?.Dispose();
            form.ExitApp();
        }
    }

    /// <summary>
    /// 包含匹配默认勾选：新配置的默认值 + 老配置缺 Contains 字段时的反序列化结果。
    /// 全程纯内存，不碰文件（更不碰用户真实配置）。
    /// </summary>
    private static void RunOptionDefaultCheck()
    {
        var fresh = new AppConfig();
        Print("OPTION_DEFAULT Contains=" + fresh.Options.Contains +
              (fresh.Options.Contains ? " OK(默认勾选)" : " FAIL"));

        // 老配置 JSON 的 Options 里没有 Contains 字段：反序列化应保留属性初始化器的 true
        const string legacy = "{\"Options\":{\"Recursive\":false,\"Dup\":\"rename\"}," +
                              "\"Groups\":[{\"Name\":\"老组\",\"Rules\":[]}]}";
        try
        {
            var js = new System.Web.Script.Serialization.JavaScriptSerializer();
            var cfg = js.Deserialize<AppConfig>(legacy);
            bool ok = cfg != null && cfg.Options != null && cfg.Options.Contains && !cfg.Options.Recursive;
            Print("OPTION_LEGACY Contains=" + (cfg == null || cfg.Options == null ? "null" : cfg.Options.Contains.ToString()) +
                  (ok ? " OK(缺字段仍默认勾选)" : " FAIL"));
        }
        catch (Exception ex)
        {
            Print("OPTION_LEGACY FAIL " + ex.Message);
        }
    }

    /// <summary>
    /// v3.3.5：覆盖授权必须跟着配置走——选了「覆盖」并确认后，重启程序仍要真覆盖，
    /// 不能因为授权只存在内存里而退化成改名。全程临时目录 + 内存 JSON 往返，不碰任何配置文件。
    /// </summary>
    private static void RunOverwritePersistCheck()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "FileOrganizer-overwrite-" + Guid.NewGuid().ToString("N"));
        try
        {
            var src = Path.Combine(tmp, "源");
            var dst = Path.Combine(tmp, "目标");
            Directory.CreateDirectory(src);
            Directory.CreateDirectory(dst);
            File.WriteAllText(Path.Combine(src, "同.txt"), "新内容");
            File.WriteAllText(Path.Combine(dst, "同.txt"), "旧内容");

            var cfg = new AppConfig();
            var g = new RuleGroup { Name = "覆盖组" };
            g.Rules.Add(new FileRule
            {
                Name = "覆盖规则", SourceDir = src, Prefix = "同", Suffix = "txt",
                DoCopy = true, CopyTarget = dst
            });
            cfg.Groups.Add(g);
            cfg.Options.Dup = "overwrite";
            cfg.Options.BackupOverwritten = false;
            cfg.Options.OverwriteConfirmed = true;

            // 模拟「保存配置 → 重启后重新加载」：仅内存 JSON 往返，不写配置文件
            var js = new System.Web.Script.Serialization.JavaScriptSerializer();
            var back = js.Deserialize<AppConfig>(js.Serialize(cfg));
            var opt = new Engine.Options
            {
                Dup = back.Options.Dup,
                OverwriteConfirmed = back.Options.OverwriteConfirmed,
                BackupOverwritten = back.Options.BackupOverwritten
            };
            var res = new Engine(back, opt, (k, m) => { }, (i, n) => { }, () => false).Execute("自检");
            bool ok = res.Fail == 0 &&
                      File.ReadAllText(Path.Combine(dst, "同.txt")) == "新内容" &&
                      !File.Exists(Path.Combine(dst, "同_1.txt"));
            Print("OVERWRITE_PERSIST " + (ok
                ? "OK(重载后仍真覆盖，未改名)"
                : "FAIL fail=" + res.Fail + " dest=" + File.ReadAllText(Path.Combine(dst, "同.txt"))));

            // 反向证明断言有效：未授权时绝不静默覆盖，只能改名
            var dst2 = Path.Combine(tmp, "目标2");
            Directory.CreateDirectory(dst2);
            File.WriteAllText(Path.Combine(dst2, "同.txt"), "原内容");
            g.Rules[0].CopyTarget = dst2;
            var optNo = new Engine.Options { Dup = "overwrite", OverwriteConfirmed = false, BackupOverwritten = false };
            new Engine(cfg, optNo, (k, m) => { }, (i, n) => { }, () => false).Execute("自检");
            bool guarded = File.ReadAllText(Path.Combine(dst2, "同.txt")) == "原内容" &&
                           File.Exists(Path.Combine(dst2, "同_1.txt"));
            Print("OVERWRITE_GUARD " + (guarded ? "OK(未授权不会静默覆盖)" : "FAIL"));

            // 老配置兼容：JSON 里没有 OverwriteConfirmed 字段、但 Dup=overwrite，应视为已授权
            var legacy = "{\"Options\":{\"Recursive\":false,\"Dup\":\"overwrite\"},\"Groups\":[]}";
            var old = js.Deserialize<AppConfig>(legacy);
            Print("OVERWRITE_LEGACY " + (old != null && old.Options.OverwriteConfirmed
                ? "OK(老配置默认仍允许覆盖)" : "FAIL(升级后又会改名)"));
        }
        catch (Exception ex) { Print("OVERWRITE_PERSIST FAIL " + ex.Message); }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    /// <summary>
    /// 文件夹移动诊断入口（已在 Main 里进沙箱）：任务 CRUD、枚举/勾选持久化、
    /// 折叠展开无残留、父子去重、执行顺序、复制校验后才删源、重名加 _1。
    /// </summary>
    private static void RunFolderTest()
    {
        var form = new MainForm(DemoConfig());
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(0, 0);
        form.Show();
        Pump(300);
        form.ShowFolderPage();
        Pump(200);

        foreach (var line in form.CheckFolderFeatures()) Print(line);

        Flush();
        form.ExitApp();
    }

    /// <summary>
    /// 定时执行诊断入口（已在 Main 里进沙箱）：四类下次时刻、持久化往返、
    /// 两类分派正确、同一时刻只触发一次、界面卡片/徽标/折叠无残留、改名删除同步。
    /// </summary>
    private static void RunScheduleTest()
    {
        Print("SANDBOX_MODE " + (ConfigStore.Sandboxed ? "ON" : "OFF(危险)"));

        // --- 1) 纯逻辑：四种模式的下次时刻 + 去重 ---
        var daily = new GroupSchedule { Id = "d", Enabled = true, Mode = "daily", Times = "08:30;20:00" };
        Print("SCHED_DAILY " + (Scheduler.ComputeNext(daily, new DateTime(2026, 11, 22, 21, 0, 0)) == new DateTime(2026, 11, 23, 8, 30, 0) ? "OK" : "FAIL"));
        var month = new GroupSchedule { Id = "m", Enabled = true, Mode = "monthday", MonthDays = "31", Times = "09:00" };
        Print("SCHED_MONTH_CLAMP " + (Scheduler.ComputeNext(month, new DateTime(2026, 2, 1, 9, 0, 0)) == new DateTime(2026, 2, 28, 9, 0, 0) ? "OK" : "FAIL"));
        var tracker = new ScheduleTracker();
        DateTime at;
        bool f1 = tracker.ShouldFire(daily, new DateTime(2026, 11, 22, 8, 30, 10), out at);
        bool f2 = tracker.ShouldFire(daily, new DateTime(2026, 11, 22, 8, 30, 50), out at);
        Print("SCHED_DEDUP " + (f1 && !f2 ? "OK" : "FAIL"));

        // --- 2) 持久化往返：四种模式字段改后 Save→Load 都还在（沙箱内） ---
        var cfg = new AppConfig();
        var g = new RuleGroup { Name = "规则组A" };
        g.Rules.Add(new FileRule { Name = "规则1" });
        cfg.Groups.Add(g);
        cfg.FolderTasks.Add(new FolderTask { Name = "文件夹任务A" });
        cfg.Normalize();
        var sd = cfg.Schedules.First(s => s.Kind == "rule");
        sd.Enabled = true; sd.Mode = "week"; sd.Weekdays = "1,3,5"; sd.Times = "08:30";
        var sf = cfg.Schedules.First(s => s.Kind == "folder");
        sf.Enabled = true; sf.Mode = "monthday"; sf.MonthDays = "1,15"; sf.Times = "20:00";
        ConfigStore.Save(cfg);
        var back = ConfigStore.Load();
        var bd = back.Schedules.First(s => s.Kind == "rule");
        var bf = back.Schedules.First(s => s.Kind == "folder");
        Print("SCHED_PERSIST " + (bd.Enabled && bd.Mode == "week" && bd.Weekdays == "1,3,5" && bd.Times == "08:30" &&
            bf.Enabled && bf.Mode == "monthday" && bf.MonthDays == "1,15" && bf.Times == "20:00" ? "OK" : "FAIL"));

        // --- 3) 界面：卡片/徽标/折叠/改名删除同步 ---
        var form = new MainForm(DemoConfig());
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(0, 0);
        form.Show();
        Pump(300);
        foreach (var line in form.CheckScheduleFeatures()) Print(line);

        // --- 4) 两类分派：同一时刻两类都命中时先文件夹后文件 ---
        var dcfg = DemoConfig();
        var eng = new Engine(dcfg, new Engine.Options { Dup = "rename" }, (k, m) => { }, (i, n) => { }, () => false);
        var repA = eng.BuildPlanReport("定时", filter: new EngineFilter("rule", dcfg.Groups[0].Id));
        var repF = new Engine(dcfg, new Engine.Options { Dup = "rename" }, (k, m) => { }, (i, n) => { }, () => false)
            .BuildPlanReport("定时", filter: new EngineFilter("folder", dcfg.FolderTasks[0].Id));
        bool dispatch = repF.Items.All(p => p.Kind == "文件夹") &&
                        repA.Items.All(p => p.Kind == "文件");
        Print("SCHED_DISPATCH " + (dispatch ? "OK(rule 只跑文件组，folder 只跑文件夹任务)" : "FAIL"));

        Flush();
        form.ExitApp();
    }

    /// <summary>
    /// 定时执行**端到端**自检：真定时器 + 真到点判定 + 真搬文件夹。
    /// 之前的 --scheduletest 只验"下次时刻算得对"，没验"到点会不会真的执行"，
    /// 这条补上：先设一个已过去的时刻（不许执行）→ 再设当前时刻（必须执行）→ 同一分钟再 tick（不许重复）。
    /// 全程在沙箱 + 临时目录，不碰用户配置和真实文件。
    /// </summary>
    private static void RunTimerTest()
    {
        Print("SANDBOX_MODE " + (ConfigStore.Sandboxed ? "ON" : "OFF(危险)"));

        var root = Path.Combine(Path.GetTempPath(), "fo-timertest-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        var src = Path.Combine(root, "src");
        var sub = Path.Combine(src, "整包");        // 要被整体搬走的子文件夹
        var dst = Path.Combine(root, "dst");
        var taskName = "定时搬文件夹";
        try
        {
            Directory.CreateDirectory(sub);
            File.WriteAllText(Path.Combine(sub, "a.txt"), "timertest", Encoding.UTF8);

            var cfg = new AppConfig();
            cfg.FolderTasks.Add(new FolderTask
            {
                Name = taskName, SourceDir = src, Subdirs = new List<string> { "整包" },
                DoMove = true, DoCopy = false, MoveTarget = dst
            });
            cfg.Normalize();
            var s = cfg.Schedules.First(x => x.Kind == "folder");
            s.Enabled = true;
            s.Mode = "daily";
            s.Times = DateTime.Now.AddMinutes(-2).ToString("HH:mm");   // 已过去的时刻

            var form = new MainForm(cfg);
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-4000, 0);
            form.Show();
            Pump(500);

            Print("TIMER_TIMER_RUNNING " + (form.TimerRunning ? "OK(定时器已启动)" : "FAIL(定时器没启动，永远不会到点)"));

            // 1) 时间没到 → 不许执行（证明不是"一 tick 就无脑全跑"）
            form.TickForTest();
            Pump(800);
            Print("TIMER_NOT_EARLY " + (!form.ScheduleBusy && Directory.Exists(sub) && !Directory.Exists(dst)
                ? "OK(未到点不执行)" : "FAIL(未到点就动了)"));

            // 2) 到点 → 必须真的执行，并把文件夹搬到位
            s.Times = DateTime.Now.ToString("HH:mm");
            form.TickForTest();
            var moved = Path.Combine(dst, "整包", "a.txt");
            var deadline = DateTime.Now.AddSeconds(20);
            while (DateTime.Now < deadline && (form.ScheduleBusy || !File.Exists(moved))) Pump(200);
            Print("TIMER_TRIGGERED " + (File.Exists(moved) ? "OK(到点真的执行了)" : "FAIL(到点没执行)"));
            Print("TIMER_MOVED " + (File.Exists(moved) ? "OK(文件已在目标)" : "FAIL(目标没有文件)"));
            Print("TIMER_SRC_GONE " + (!Directory.Exists(sub) ? "OK(源已删除)" : "FAIL(移动后源还在)"));

            var logs = form.LogSnapshot();
            Print("TIMER_LOG_SOURCE " + (logs.Any(l => l.Contains("定时·" + taskName))
                ? "OK(日志标注来源定时)" : "FAIL(日志没标定时来源)"));

            // 3) 同一分钟再 tick → 不许重复执行
            int n1 = form.LogSnapshot().Length;
            form.TickForTest();
            Pump(1500);
            int n2 = form.LogSnapshot().Length;
            Print("TIMER_NO_DUP " + (n2 == n1 ? "OK(同一分钟不重复)" : "FAIL(重复执行了 " + (n2 - n1) + " 条日志)"));

            // 4) 已知边界：整分钟过了就不再补跑——只报告，不判失败
            Print("TIMER_MISS_NOTE 错过整分钟不补跑（当前设计：只在程序打开且正好到点时执行）");

            form.ExitApp();
        }
        catch (Exception ex)
        {
            Print("TIMER_EXCEPTION FAIL " + ex.Message);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
        Flush();
    }

    /// <summary>
    /// 开机自启自检：全程用独立测试子键，绝不碰真实 Run 项。
    /// 验证开关的读、写、关、命令格式，以及测试键硬闸门（真实键禁止整键删除）。
    /// </summary>
    private static void RunAutoStartTest()
    {
        // 用带时间戳的独立测试键，避免和任何其它数据撞名
        var testKey = @"Software\FileOrganizer-AutoStart-Test\Run";
        var testName = "文件自动整理器-自检";
        AutoStart.UseTestKey(testKey, testName);
        try
        {
            AutoStart.CleanupTestKey();
            Print("AUTOSTART_TESTMODE " + (AutoStart.IsTestMode &&
                  AutoStart.CurrentSubKey == testKey ? "OK(已重定向到测试键，真实 Run 不碰)" : "FAIL"));

            bool init = !AutoStart.IsEnabled();
            Print("AUTOSTART_INIT " + (init ? "OK(初始未开启)" : "FAIL"));

            string fakeExe = @"C:\Program Files\FileOrganizer\文件自动整理器.exe";
            bool setOk = AutoStart.Set(true, fakeExe);
            bool onOk = AutoStart.IsEnabled();
            string cmd = AutoStart.GetCommand();
            bool quoted = cmd.StartsWith("\"") && cmd.EndsWith("\"");
            Print("AUTOSTART_ON " + (setOk && onOk && quoted
                  ? "OK(写入并读到自启项，路径带引号)" : "FAIL set=" + setOk + " on=" + onOk + " cmd=" + cmd));

            bool offOk = AutoStart.Set(false, fakeExe) && !AutoStart.IsEnabled();
            Print("AUTOSTART_OFF " + (offOk ? "OK(关闭后读不到自启项)" : "FAIL"));
        }
        finally
        {
            AutoStart.CleanupTestKey();               // 清理测试残留
            AutoStart.UseRealKey();                   // 恢复真实键，供正常路径使用
        }
        Print("AUTOSTART_REALGUARD " + (!AutoStart.IsTestMode &&
              !AutoStart.CleanupTestKey() ? "OK(真实键禁止整键删除)" : "FAIL"));
        Flush();
    }

    /// <summary>出包预览图用的示例配置（不落盘、不影响用户配置）</summary>
    private static AppConfig DemoConfig()
    {
        var cfg = new AppConfig();
        var g1 = new RuleGroup { Name = "音频整理" };
        g1.Rules.Add(new FileRule { Name = "讲课录音", SourceDir = "D:\\录音", Prefix = "讲课_", Suffix = "mp3", DoMove = true, DoCopy = false, MoveTarget = "D:\\归档\\音频" });
        g1.Rules.Add(new FileRule { Name = "会议录音", SourceDir = "D:\\录音", Prefix = "会议_", Suffix = "m4a", DoCopy = true, CopyTarget = "E:\\备份\\录音" });
        cfg.Groups.Add(g1);
        var g2 = new RuleGroup { Name = "图片整理" };
        g2.Rules.Add(new FileRule { Name = "手机照片", SourceDir = "D:\\照片", Prefix = "IMG_", Suffix = "jpg", DoCopy = true, CopyTarget = "E:\\备份\\照片" });
        cfg.Groups.Add(g2);

        // v2.7.0 演示：临时目录当源、列出子文件夹并预勾选，截图能看清新区域（不碰用户真实配置）
        var demoRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FileOrganizer-演示");
        var sub1 = Path.Combine(demoRoot, "2023 资料");
        var sub2 = Path.Combine(demoRoot, "2024 资料");
        try
        {
            Directory.CreateDirectory(sub1);
            Directory.CreateDirectory(sub2);
            cfg.FolderTasks.Add(new FolderTask
            {
                Name = "按年份归档", SourceDir = demoRoot,
                Subdirs = new List<string> { Path.GetFileName(sub1), Path.GetFileName(sub2) },
                DoMove = true, MoveTarget = Path.Combine(demoRoot, "归档")
            });
            cfg.FolderTasks.Add(new FolderTask
            {
                Name = "备份资料夹", SourceDir = demoRoot,
                Subdirs = new List<string> { Path.GetFileName(sub2) },
                DoCopy = true, CopyTarget = "E:\\备份"
            });
        }
        catch { }

        // v2.8.0 演示：两类各配几条定时，供定时页预览（全部 demo 数据，不碰用户真实配置）
        cfg.Normalize();
        var s1 = cfg.Schedules.FirstOrDefault(s => s.Kind == "rule" && s.TargetId == cfg.Groups[0].Id);
        if (s1 != null) { s1.Enabled = true; s1.Mode = "week"; s1.Weekdays = "1,3,5"; s1.Times = "08:30"; }
        if (cfg.Groups.Count > 1)
        {
            var s2 = cfg.Schedules.FirstOrDefault(s => s.Kind == "rule" && s.TargetId == cfg.Groups[1].Id);
            if (s2 != null) { s2.Enabled = true; s2.Mode = "daily"; s2.Times = "09:00;20:00"; }
        }
        if (cfg.FolderTasks.Count > 0)
        {
            var f1 = cfg.Schedules.FirstOrDefault(s => s.Kind == "folder" && s.TargetId == cfg.FolderTasks[0].Id);
            if (f1 != null) { f1.Enabled = true; f1.Mode = "week"; f1.Weekdays = "1"; f1.Times = "09:00"; }
        }
        if (cfg.FolderTasks.Count > 1)
        {
            var f2 = cfg.Schedules.FirstOrDefault(s => s.Kind == "folder" && s.TargetId == cfg.FolderTasks[1].Id);
            if (f2 != null) { f2.Enabled = true; f2.Mode = "monthday"; f2.MonthDays = "1"; f2.Times = "20:00"; }
        }
        return cfg;
    }

    private static void DeselectAll(Control root)
    {
        foreach (Control c in root.Controls)
        {
            var tb = c as TextBox;
            if (tb != null) { tb.Select(0, 0); continue; }
            if (c.HasChildren) DeselectAll(c);
        }
    }

    /// <summary>WinExe 没有控制台，把报告同时写文件，构建脚本读这个文件</summary>
    private static void Flush()
    {
        try
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            File.WriteAllText(Path.Combine(dir, "selfcheck.log"), Report.ToString(), new UTF8Encoding(false));
        }
        catch { }
    }
}
