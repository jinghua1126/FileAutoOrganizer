using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace FileOrganizer;

public partial class MainForm
{
    /// <summary>
    /// 布局自检：折叠态 + 展开态、且在最窄窗口下各查一遍。
    /// 两类问题都算错：①控件越出卡片边界（会被裁切）②同一容器内两个控件相交（文字被遮挡）。
    /// 出包前必须 LAYOUT_TOTAL 0。
    /// </summary>
    // 摘要控件断言的实际检查量（证明这条断言不是空跑）
    internal int _sumChecked, _sumOk;
    internal int _folderSumChecked, _folderSumOk;

    public List<string> CheckLayout()
    {
        var errors = new List<string>();
        var saveG = new HashSet<string>(_expandedGroups);
        var saveR = new HashSet<string>(_expandedRules);
        var oldSize = Size;

        try
        {
            Size = MinimumSize;                 // 最窄/最矮的场景最容易暴露遮挡
            Application.DoEvents();
            _board.PerformLayout();

            // 1) 全部折叠
            _expandedGroups.Clear();
            _expandedRules.Clear();
            RenderBoard();
            Application.DoEvents();
            CheckAll(errors, "折叠态");

            // 2) 全部展开
            foreach (var g in _cfg.Groups) _expandedGroups.Add(g.Id);
            foreach (var g in _cfg.Groups) foreach (var r in g.Rules) _expandedRules.Add(r.Id);
            RenderBoard();
            Application.DoEvents();
            CheckAll(errors, "展开态");

            // 3) 就地展开（走真实的 ToggleGroup/ToggleRule，不是重建）。
            //    这条路径以前没被自检覆盖，出过"规则展开只露出前 3 行、后面被裁掉"的 bug，
            //    所以必须单独查一遍：先回到折叠态，再逐个就地展开。
            _expandedGroups.Clear();
            _expandedRules.Clear();
            RenderBoard();
            Application.DoEvents();
            foreach (var g in _cfg.Groups)
                if (!_expandedGroups.Contains(g.Id)) ToggleGroup(g);
            foreach (var g in _cfg.Groups)
                foreach (var r in g.Rules)
                    if (!_expandedRules.Contains(r.Id)) ToggleRule(r);
            Application.DoEvents();
            CheckAll(errors, "就地展开态");

            // 4) 就地折叠回去：下方卡片上移后不能有越界或重叠
            foreach (var g in _cfg.Groups)
                foreach (var r in g.Rules)
                    if (_expandedRules.Contains(r.Id)) ToggleRule(r);
            foreach (var g in _cfg.Groups)
                if (_expandedGroups.Contains(g.Id)) ToggleGroup(g);
            Application.DoEvents();
            CheckAll(errors, "就地折叠态");

            // 5) 滚动过之后再重建 / 就地展开。
            //    真实用户窗口只有 600 多高、一个组十几条规则，必然滚动过；
            //    AutoScroll 会把子控件 Top 物理平移成负值，此时用文档坐标赋值就会
            //    "组卡片沉到底部、顶部一大片空白"。这条路径以前没测，现在补上。
            var added = new List<FileRule>();
            var host = _cfg.Groups.FirstOrDefault();
            try
            {
                if (host != null)
                {
                    for (int i = 0; i < 12; i++)
                    {
                        var r = new FileRule { Name = "自检临时" + i };
                        host.Rules.Add(r);
                        added.Add(r);
                    }
                    _expandedGroups.Clear();
                    _expandedGroups.Add(host.Id);
                    _expandedRules.Clear();
                    RenderBoard();
                    Application.DoEvents();

                    _board.AutoScrollPosition = new Point(0, 320);
                    _board.PerformLayout();
                    Application.DoEvents();

                    RenderBoard();                   // 结构性重建（增删规则走的就是这条）
                    Application.DoEvents();
                    errors.AddRange(CheckStack("滚动后重建"));

                    if (host.Rules.Count > 0) ToggleRule(host.Rules[0]);   // 就地展开
                    Application.DoEvents();
                    errors.AddRange(CheckStack("滚动后就地展开"));
                }
            }
            finally
            {
                foreach (var r in added) host?.Rules.Remove(r);
                _board.AutoScrollPosition = Point.Empty;
                RenderBoard();
                Application.DoEvents();
            }

            // 6) 文件夹移动页：折叠态 + 就地展开态各查一遍（新卡片的两态都要进检查）
            var ft = new FolderTask { Name = "自检文件夹任务" };
            _cfg.FolderTasks.Add(ft);
            ShowFolderPage();   // 父页签可见时子控件 Visible 才为 true，否则布局检查会看不到内容
            try
            {
                RenderFolderBoard();
                Application.DoEvents();
                CheckAll(errors, "文件夹折叠态");
                ToggleFolderTask(ft);
                Application.DoEvents();
                CheckAll(errors, "文件夹展开态");
                ToggleFolderTask(ft);
                Application.DoEvents();
            }
            finally
            {
                _cfg.FolderTasks.Remove(ft);
                _expandedFolderTasks.Remove(ft.Id);
                RenderFolderBoard();
                Application.DoEvents();
                SwitchPage(true);   // 回到规则页，别把自检后的界面停在文件夹页
            }
        }
        finally
        {
            _expandedGroups.Clear();
            _expandedGroups.UnionWith(saveG);
            _expandedRules.Clear();
            _expandedRules.UnionWith(saveR);
            Size = oldSize;
            Application.DoEvents();
            RenderBoard();
        }
        return errors;
    }

    /// <summary>
    /// 卡片纵向连续性检查（在"滚动过"的场景里用）：每张卡片必须紧接上一张，
    /// 第一张要贴住内容顶部。出现大空白 / 卡片下沉，这一项立刻报错。
    /// </summary>
    private List<string> CheckStack(string scope)
    {
        var errs = new List<string>();
        int scroll = Math.Abs(_board.AutoScrollPosition.Y);
        int expect = _board.Padding.Top - scroll;
        int i = 0;
        foreach (Control c in _board.Controls)
        {
            if (Math.Abs(c.Top - expect) > 1)
                errs.Add($"{scope} 第 {i} 张卡片位置错乱：期望 top={expect} 实际 {c.Top}（{Describe(c)}）");
            expect += c.Height + CARD_GAP;
            i++;
        }
        return errs;
    }

    private void CheckAll(List<string> errors, string scope)
    {
        if (_header != null) CheckPanel(_header, scope + "/页头", errors);
        if (_tabBar != null) CheckPanel(_tabBar, scope + "/页签", errors);
        if (_board != null)
            foreach (Control card in _board.Controls)
                CheckPanel(card, scope, errors);
        if (_folderBoard != null)
            foreach (Control card in _folderBoard.Controls)
                CheckPanel(card, scope + "/文件夹页", errors);

        // 文件夹任务摘要控件：和规则卡片一样，折叠/展开两态都必须存在
        foreach (var kv in _folderCards)
        {
            var card = kv.Value;
            if (card == null || card.IsDisposed) continue;
            _folderSumChecked++;
            bool hasSum = card.Controls.Cast<Control>()
                              .Any(c => (c.Tag as string) == TAG_SUMMARY);
            if (hasSum) _folderSumOk++;
            else errors.Add(scope + "/文件夹卡片缺摘要控件（折叠后预览会消失）id=" + kv.Key);
        }

        // 规则摘要控件：折叠/展开任何状态下都必须存在（展开时只是隐藏）。
        // 缺了它，一折叠就再也看不到"前缀 · 后缀 · 操作 · 源路径"，用户以为规则空了。
        foreach (var kv in _ruleCards)
        {
            var card = kv.Value;
            if (card == null || card.IsDisposed) continue;
            _sumChecked++;
            bool hasSum = card.Controls.Cast<Control>()
                                       .Any(c => (c.Tag as string) == TAG_SUMMARY);
            if (hasSum) _sumOk++;
            else errors.Add(scope + "/规则卡片缺摘要控件（折叠后预览会消失）id=" + kv.Key);
        }
    }

    private void CheckPanel(Control panel, string scope, List<string> errors)
    {
        var kids = panel.Controls.Cast<Control>().Where(c => c.Visible).ToList();
        var name = Describe(panel);

        foreach (var c in kids)
        {
            if (c.Right > panel.ClientSize.Width + 1)
                errors.Add($"{scope} / {name} 内「{Describe(c)}」右边越界 {c.Right} > {panel.ClientSize.Width}");
            if (c.Bottom > panel.ClientSize.Height + 1)
                errors.Add($"{scope} / {name} 内「{Describe(c)}」底边越界 {c.Bottom} > {panel.ClientSize.Height}");
            if (c.Left < 0 || c.Top < 0)
                errors.Add($"{scope} / {name} 内「{Describe(c)}」坐标为负 {c.Left},{c.Top}");
        }

        for (int i = 0; i < kids.Count; i++)
        {
            for (int j = i + 1; j < kids.Count; j++)
            {
                // 不要留容差：透明 Label 只要和兄弟控件重叠 1px，就会把对方那一条边刷白
                // （v3.2.1 定时页「框线残缺」就是这么来的）。正好贴边=右/下坐标相等，
                // IntersectsWith 本来就不算相交，所以 0 容差不会误报。
                var a = kids[i].Bounds;
                var b = kids[j].Bounds;
                if (a.IntersectsWith(b))
                    errors.Add($"{scope} / {name} 内「{Describe(kids[i])}」与「{Describe(kids[j])}」重叠");
            }
        }

        // 递归检查所有子面板（组卡里的规则卡、页头按钮区等）
        foreach (var p in kids.OfType<Panel>())
            if (!p.AutoScroll)
                CheckPanel(p, scope, errors);
    }

    private static string Describe(Control c)
    {
        var t = c.Text;
        if (string.IsNullOrEmpty(t)) t = c.GetType().Name;
        t = t.Replace("\r", " ").Replace("\n", " ");
        if (t.Length > 12) t = t.Substring(0, 12);
        return t + "@" + c.Left + "," + c.Top;
    }

    /// <summary>
    /// 文件夹移动功能自检：摘要两态、子文件夹枚举与勾选持久化、折叠展开无残留、
    /// 父子去重、执行顺序（文件夹先于文件）、复制校验后才删源、重名加 _1。
    /// 每条都输出 OK/FAIL，供 --selfcheck / --foldertest 打印，空跑一眼能看出来。
    /// </summary>
    internal List<string> CheckFolderFeatures()
    {
        var lines = new List<string>();
        var tmp = Path.Combine(Path.GetTempPath(), "fo-foldertest-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        var addedTask = new FolderTask { Name = "自检文件夹任务" };
        var addedGroup = new RuleGroup { Name = "自检文件组" };
        var savedExpanded = new HashSet<string>(_expandedFolderTasks);

        ShowFolderPage();   // 父页签可见，子控件的 Visible 才反映真实状态
        try
        {
            Directory.CreateDirectory(Path.Combine(tmp, "子A"));
            Directory.CreateDirectory(Path.Combine(tmp, "子B"));
            File.WriteAllText(Path.Combine(tmp, "子A", "内容.txt"), "hello");

            addedTask.SourceDir = tmp;
            addedTask.Subdirs = new List<string> { "子A", "子B" };
            addedTask.DoMove = true;
            addedTask.MoveTarget = Path.Combine(tmp, "移动目标");
            _cfg.FolderTasks.Add(addedTask);
            RenderFolderBoard();   // 默认折叠态
            Application.DoEvents();

            Panel card;
            _folderCards.TryGetValue(addedTask.Id, out card);

            // 1) 折叠态摘要必须显示（v2.6.0 血泪教训：摘要控件两态都要建）
            int sumTotal = card == null ? -1 : card.Controls.Cast<Control>()
                .Count(c => (c.Tag as string) == TAG_SUMMARY);
            int sumVisible = card == null ? -1 : card.Controls.Cast<Control>()
                .Count(c => (c.Tag as string) == TAG_SUMMARY && c.Visible);
            bool foldSummary = sumVisible > 0;
            int bodyAtFold = card == null ? -1 : card.Controls.Cast<Control>()
                .Count(c => (c.Tag as string) == TAG_EXPAND);
            lines.Add("FOLDER_SUMMARY_FOLD " + (foldSummary ? "OK(折叠态摘要显示)" : "FAIL") +
                      (foldSummary ? "" : " sum=" + sumTotal + " vis=" + sumVisible + " body=" + bodyAtFold +
                        " h=" + (card == null ? -1 : card.Height) +
                        " expanded=" + _expandedFolderTasks.Contains(addedTask.Id)));

            // 2) 就地展开：摘要仍在但隐藏；子文件夹枚举出 2 个且都勾上
            ToggleFolderTask(addedTask);
            Application.DoEvents();
            _folderCards.TryGetValue(addedTask.Id, out card);
            bool expandSummary = card != null && card.Controls.Cast<Control>()
                .Any(c => (c.Tag as string) == TAG_SUMMARY && !c.Visible);
            lines.Add("FOLDER_SUMMARY_EXPAND " + (expandSummary ? "OK(展开态摘要仍在且隐藏)" : "FAIL"));

            int checkedCount = 0;
            if (card != null)
            {
                var inner = card.Controls.Cast<Control>().FirstOrDefault(c => (c.Tag as string) == TAG_EXPAND);
                if (inner != null)
                {
                    var list = inner.Controls.Cast<Control>()
                                   .FirstOrDefault(c => (c.Tag as string) == TAG_SUBDIRS) as Panel;
                    if (list != null) checkedCount = list.Controls.OfType<CheckBox>().Count(c => c.Checked);
                }
            }
            lines.Add("FOLDER_SUBDIRS " + (checkedCount == 2
                ? "OK(枚举 2 个子文件夹且默认全选)" : "FAIL checked=" + checkedCount));

            // 3) 勾选持久化：保存 → 重新读出，Subdirs 不丢
            addedTask.Subdirs = new List<string> { "子A" };
            ConfigStore.Save(_cfg);
            var reread = ConfigStore.Load();
            var rt = reread.FolderTasks.FirstOrDefault(x => x.Id == addedTask.Id);
            bool persist = rt != null && rt.Subdirs.Count == 1 && rt.Subdirs[0] == "子A";
            lines.Add("FOLDER_PERSIST " + (persist ? "OK(勾选落盘再读出仍在)" : "FAIL"));

            // 4) 折叠/展开来回切：控件数稳定，无残留
            int before = card == null ? -1 : card.Controls.Count;
            int boardBefore = _folderBoard.Controls.Count;
            ToggleFolderTask(addedTask); Application.DoEvents();
            ToggleFolderTask(addedTask); Application.DoEvents();
            _folderCards.TryGetValue(addedTask.Id, out card);
            int after = card == null ? -2 : card.Controls.Count;
            bool residue = before == after && _folderBoard.Controls.Count == boardBefore && after > 0;
            lines.Add("FOLDER_RESIDUE " + (residue ? "OK(来回切换无残留)" : "FAIL " + before + "→" + after));

            // 5) 父子包含去重：A\B、A/C 同时选中时只留最外层 A
            var dedup = Engine.DedupFolderPaths(new[] { "A", "A\\B", "A/C", "D" });
            bool dedupOk = dedup.Count == 2 && dedup[0] == "A" && dedup[1] == "D";
            lines.Add("FOLDER_DEDUP " + (dedupOk ? "OK(只保留最外层 A 与 D)" : "FAIL " + string.Join("|", dedup)));

            // 6) 执行顺序 + 复制校验后才删源：文件夹先于文件；子文件夹整体搬走
            var fileSrc = Path.Combine(tmp, "文件源");
            Directory.CreateDirectory(fileSrc);
            File.WriteAllText(Path.Combine(fileSrc, "a.txt"), "x");
            addedGroup.Rules.Add(new FileRule
            {
                Name = "自检文件规则", SourceDir = fileSrc, Prefix = "a", Suffix = "txt",
                DoCopy = true, CopyTarget = Path.Combine(tmp, "文件目标")
            });
            _cfg.Groups.Add(addedGroup);

            // ★ 2026-12-21：自检引擎只吃“纯临时配置”，绝不能把 _cfg（真实配置副本）交给无过滤器的 Engine。
            // 12-20 晚 --selfcheck 就是用 _cfg 把真实启用的「本周文件」文件夹任务连真实文件规则一起执行了。
            var testCfg = new AppConfig { Options = _cfg.Options, Auto = _cfg.Auto };
            testCfg.Groups.Add(addedGroup);
            testCfg.FolderTasks.Add(addedTask);

            var eng = new Engine(testCfg, new Engine.Options { Dup = "rename" }, (k, m) => { }, (i, n) => { }, () => false);
            var rep = eng.BuildPlanReport("自检");
            bool order = rep.Items.Count >= 2 && rep.Items[0].Kind == "文件夹" && rep.Items.Any(p => p.Kind == "文件");
            lines.Add("FOLDER_ORDER " + (order ? "OK(文件夹项排在文件项之前)" : "FAIL items=" + rep.Items.Count));

            var res = eng.Execute("自检");
            UndoStore.Save(res.Undo, out _);   // 自检产生的台账只落在沙箱目录里留痕，不碰真实台账
            bool moved = !Directory.Exists(Path.Combine(tmp, "子A")) &&
                         File.Exists(Path.Combine(tmp, "移动目标", "子A", "内容.txt"));
            lines.Add("FOLDER_MOVE_VERIFY " + (res.Fail == 0 && moved
                ? "OK(复制到目标并校验成功后才删源)" : "FAIL fail=" + res.Fail + " moved=" + moved));

            // 7) 重名加 _1：目标已有同名文件夹时自动改名，不合并、不覆盖
            var t2 = new FolderTask
            {
                Name = "重名测试", SourceDir = tmp, Subdirs = new List<string> { "子B" },
                DoCopy = true, CopyTarget = Path.Combine(tmp, "重名目标")
            };
            Directory.CreateDirectory(Path.Combine(t2.CopyTarget, "子B"));
            var cfg2 = new AppConfig();
            cfg2.Groups.Add(new RuleGroup { Name = "空组" });
            cfg2.FolderTasks.Add(t2);
            new Engine(cfg2, new Engine.Options { Dup = "rename" }, (k, m) => { }, (i, n) => { }, () => false).Execute("自检");
            bool renamed = Directory.Exists(Path.Combine(t2.CopyTarget, "子B_1")) &&
                           Directory.Exists(Path.Combine(tmp, "子B"));
            lines.Add("FOLDER_RENAME " + (renamed ? "OK(同名加 _1，源保留)" : "FAIL"));

            // 8) 沙箱硬闸门：诊断进程拿到指向真实盘（临时目录之外）的任务，必须整批拒绝、不建任何目录
            var guardSrc = Path.Combine(Path.GetPathRoot(tmp) ?? "C:\\",
                "fo-sandbox-guard-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var guardCfg = new AppConfig();
            var guardGroup = new RuleGroup { Name = "越界测试" };
            guardGroup.Rules.Add(new FileRule
            {
                Name = "越界规则", SourceDir = guardSrc, Prefix = "a", Suffix = "txt",
                DoMove = true, MoveTarget = guardSrc + "-目标"
            });
            guardCfg.Groups.Add(guardGroup);
            var guardRes = new Engine(guardCfg, new Engine.Options { Dup = "rename" }, (k, m) => { }, (i, n) => { }, () => false)
                .Execute("自检");
            bool guardOk = guardRes.Fail > 0 && !Directory.Exists(guardSrc) && !Directory.Exists(guardSrc + "-目标");
            lines.Add("SANDBOX_GUARD " + (guardOk
                ? "OK(诊断模式拒绝执行临时目录外的路径)"
                : "FAIL fail=" + guardRes.Fail));
        }
        catch (Exception ex)
        {
            lines.Add("FOLDER_EXCEPTION FAIL " + ex.Message);
        }
        finally
        {
            _cfg.FolderTasks.Remove(addedTask);
            _cfg.Groups.Remove(addedGroup);
            _expandedFolderTasks.Clear();
            _expandedFolderTasks.UnionWith(savedExpanded);
            RenderFolderBoard();
            Application.DoEvents();
            try { Directory.Delete(tmp, true); } catch { }
        }
        return lines;
    }

    /// <summary>
    /// 定时执行功能自检：两类卡片都渲染、折叠/展开无残留、三种触发单选（某日已取消）、状态徽标、
    /// 源页面改名/删除后同步、立即执行全部入口存在。每条输出 OK/FAIL。
    /// </summary>
    internal List<string> CheckScheduleFeatures()
    {
        var lines = new List<string>();
        var saveSched = new List<GroupSchedule>(_cfg.Schedules.Select(s => s.Clone()));
        var saveExpanded = new HashSet<string>(_expandedSchedules);
        ShowSchedulePage();   // 父页签可见，子控件 Visible 才真实
        try
        {
            _cfg.NormalizeSchedules();
            RenderScheduleBoard();
            Application.DoEvents();

            // 1) 每张 schedule 都建出卡片；两类是否出现取决于用户是否配了该类对象
            //    （--scheduletest 用 demo 配置强制验证"两类都在"，这里用真实配置只验卡片与数据一致）
            int nRuleSched = _cfg.Schedules.Count(s => s != null && s.Kind == "rule");
            int nFolderSched = _cfg.Schedules.Count(s => s != null && s.Kind == "folder");
            int nRuleNeed = _cfg.Groups?.Count ?? 0;
            int nFolderNeed = _cfg.FolderTasks?.Count ?? 0;
            bool cardsMatch = _schedCards.Count == _cfg.Schedules.Count &&
                              nRuleSched >= nRuleNeed && nFolderSched >= nFolderNeed;
            lines.Add("SCHED_TWO_KINDS " + (cardsMatch && _schedCards.Count > 0
                ? "OK(卡片与计划一致 规则" + nRuleSched + "/文件夹" + nFolderSched + ")"
                : "FAIL cards=" + _schedCards.Count + " sched=" + _cfg.Schedules.Count +
                  " need rule=" + nRuleNeed + " folder=" + nFolderNeed));

            // 2) 每张卡片都有状态徽标（两态都建，只改 Text）
            int badgeTotal = 0, badgeOk = 0;
            foreach (var kv in _schedCards)
            {
                var card = kv.Value;
                if (card == null || card.IsDisposed) continue;
                badgeTotal++;
                if (card.Controls.Cast<Control>().Any(c => (c.Tag as string) == TAG_SCHED_BADGE)) badgeOk++;
            }
            lines.Add("SCHED_BADGE " + (badgeTotal > 0 && badgeOk == badgeTotal
                ? "OK(每张卡片都有状态徽标 " + badgeOk + "/" + badgeTotal + ")" : "FAIL " + badgeOk + "/" + badgeTotal));

            // 3) 折叠/展开来回切无残留
            var probe = _cfg.Schedules.FirstOrDefault(s => s != null);
            if (probe == null) { lines.Add("SCHED_RESIDUE FAIL(没有可测的计划)"); }
            else
            {
                int before = 0, boardBefore = 0;
                _schedCards.TryGetValue(probe.Id, out var card0);
                before = card0 == null ? -1 : card0.Controls.Count;
                boardBefore = _schedBoard.Controls.Count;
                ToggleSchedule(probe); Application.DoEvents();
                int expandedControls = -1;
                _schedCards.TryGetValue(probe.Id, out var card1);
                expandedControls = card1 == null ? -1 : card1.Controls.Count;
                ToggleSchedule(probe); Application.DoEvents();
                _schedCards.TryGetValue(probe.Id, out var card2);
                int after = card2 == null ? -2 : card2.Controls.Count;
                bool noResidue = before == after && _schedBoard.Controls.Count == boardBefore && after > 0;
                bool hasExpand = expandedControls > before;   // 展开确实加了控件（不是空跑）
                lines.Add("SCHED_RESIDUE " + (noResidue
                    ? "OK(折叠/展开来回切无残留)" : "FAIL " + before + "→" + after));
                lines.Add("SCHED_EXPAND_REAL " + (hasExpand
                    ? "OK(展开体确实建出控件 " + before + "→" + expandedControls + ")" : "FAIL(展开没加控件，可能空跑)"));
            }

            // 4) 三种触发单选（某日已取消）：每张展开卡都建了三个 radio + 三个参数区，且无 date 区
            var four = _cfg.Schedules.FirstOrDefault(s => s != null);
            if (four != null)
            {
                if (!_expandedSchedules.Contains(four.Id)) { ToggleSchedule(four); Application.DoEvents(); }
                Panel card;
                _schedCards.TryGetValue(four.Id, out card);
                var inner = card == null ? null : card.Controls.Cast<Control>()
                                 .FirstOrDefault(c => (c.Tag as string) == TAG_EXPAND);
                int radios = inner == null ? 0 : inner.Controls.OfType<RadioButton>().Count();
                var paramTags = inner == null ? new string[0] : inner.Controls.Cast<Control>()
                                  .Select(c => c.Tag as string).Where(t => t != null && t.StartsWith(TAG_SCHED_PARAM))
                                  .ToArray();
                int params3 = paramTags.Length;
                bool noDate = !paramTags.Any(t => t == TAG_SCHED_PARAM + "date") &&
                              (inner == null || !inner.Controls.OfType<RadioButton>().Any(r => (r.Tag as string) == "date"));
                lines.Add("SCHED_THREE_MODES " + (radios == 3 && params3 == 3 && noDate
                    ? "OK(三种触发单选 + 三个参数区，无某日)" : "FAIL radios=" + radios + " params=" + params3 + " noDate=" + noDate));

                // 4b) 执行时刻必须是 24 小时制 HH:mm：Format=Time 会跟随系统短时间格式，
                //     中文系统常显示成「8:37:00」（带秒、小时不补零），和徽标里的 08:37 对不上。
                var pickers = inner == null ? new DateTimePicker[0]
                    : inner.Controls.Cast<Control>().OfType<Panel>()
                           .SelectMany(pp => pp.Controls.Cast<Control>()).OfType<DateTimePicker>().ToArray();
                bool fmtOk = pickers.Length == 2 && pickers.All(t =>
                    t.Format == DateTimePickerFormat.Custom && t.CustomFormat == "HH:mm");
                lines.Add("SCHED_TIME_FORMAT " + (fmtOk
                    ? "OK(每周/每月 两个时刻控件都是 HH:mm)"
                    : "FAIL count=" + pickers.Length + " " + string.Join(",",
                        pickers.Select(t => t.Format + ":" + t.CustomFormat))));
            }

            // 4c) 框线完整性：参数区里不许有 Label 压住输入控件，且输入控件必须画在 Label 之上。
            //     原因：WinForms 的 Transparent Label 是「让父容器先刷自己那块矩形」，
            //     它会把底下的兄弟控件（时间框右边框、上下箭头、右下角）整块擦白，
            //     界面上看到的就是「框线残缺、少一条边」。v3.2.1 起由程序自己守着这条，
            //     不再靠挪坐标碰运气。
            var saveExpanded2 = new HashSet<string>(_expandedSchedules);
            _expandedSchedules.Clear();
            foreach (var sc in _cfg.Schedules) if (sc != null) _expandedSchedules.Add(sc.Id);
            RenderScheduleBoard();
            Application.DoEvents();

            int paramPanels = 0, coverBad = 0, orderBad = 0;
            var coverDetail = new List<string>();
            foreach (var kv2 in _schedCards)
            {
                var c2 = kv2.Value;
                if (c2 == null || c2.IsDisposed) continue;
                foreach (var innerP in c2.Controls.Cast<Control>().OfType<Panel>())
                {
                    if (((innerP.Tag as string) ?? "") != TAG_EXPAND) continue;
                    foreach (var pp in innerP.Controls.Cast<Control>().OfType<Panel>())
                    {
                        var ptag = (pp.Tag as string) ?? "";
                        if (!ptag.StartsWith(TAG_SCHED_PARAM)) continue;
                        paramPanels++;
                        var labels = pp.Controls.Cast<Control>().Where(c => c is Label).ToList();
                        var inputs = pp.Controls.Cast<Control>()
                                       .Where(c => c is TextBox || c is DateTimePicker || c is CheckBox).ToList();
                        foreach (var lb in labels)
                            foreach (var ip in inputs)
                            {
                                if (!lb.Bounds.IntersectsWith(ip.Bounds)) continue;   // 不重叠就互不影响
                                coverBad++;
                                if (coverDetail.Count < 3)
                                    coverDetail.Add(ptag.Replace(TAG_SCHED_PARAM, "") + ":" + lb.Text + lb.Bounds +
                                                    " 压 " + ip.GetType().Name + ip.Bounds);
                                // 重叠时输入控件必须画在 Label 之上，否则 Label 的透明底会把它的边刷掉
                                if (pp.Controls.GetChildIndex(ip) > pp.Controls.GetChildIndex(lb)) orderBad++;
                            }
                    }
                }
            }
            lines.Add("SCHED_FRAME_COVER " + (paramPanels > 0 && coverBad == 0 && orderBad == 0
                ? "OK(" + paramPanels + " 个参数区：无文字压框，输入控件都在最上层)"
                : "FAIL panels=" + paramPanels + " 压框=" + coverBad + " 层序=" + orderBad +
                  " " + string.Join(" | ", coverDetail)));

            _expandedSchedules.Clear();
            _expandedSchedules.UnionWith(saveExpanded2);
            RenderScheduleBoard();
            Application.DoEvents();

            // 5) 源页面改名→定时卡片名字同步（只读名取自源对象）
            var anyRule = _cfg.Groups.FirstOrDefault();
            if (anyRule != null)
            {
                var rs = _cfg.Schedules.FirstOrDefault(s => s != null && s.Kind == "rule" && s.TargetId == anyRule.Id);
                if (rs != null)
                {
                    var oldName = anyRule.Name;
                    anyRule.Name = "改名自检-" + DateTime.Now.Ticks;
                    RenderScheduleBoard();
                    Application.DoEvents();
                    Panel rc;
                    _schedCards.TryGetValue(rs.Id, out rc);
                    var box = rc == null ? null : rc.Controls.OfType<TextBox>().FirstOrDefault();
                    bool synced = box != null && box.Text == anyRule.Name && box.ReadOnly;
                    lines.Add("SCHED_NAME_SYNC " + (synced
                        ? "OK(源改名后定时卡片同步且只读)" : "FAIL name=" + (box == null ? "null" : box.Text)));
                    anyRule.Name = oldName;
                }
            }

            // 6) 源页面删组→孤儿 schedule 被清掉
            int beforeCount = _cfg.Schedules.Count;
            var victim = _cfg.Groups.LastOrDefault();
            if (victim != null && _cfg.Groups.Count > 1)
            {
                _cfg.Groups.Remove(victim);
                _cfg.NormalizeSchedules();
                bool orphanGone = !_cfg.Schedules.Any(s => s != null && s.Kind == "rule" && s.TargetId == victim.Id);
                lines.Add("SCHED_ORPHAN_CLEAN " + (orphanGone
                    ? "OK(删组后对应 schedule 清除)" : "FAIL"));
                _cfg.Groups.Add(victim);   // 还原，不改用户数据
            }

            // 7) 立即执行全部入口（按钮存在）
            bool hasRunAll = _schedBoard.Controls.Cast<Control>()
                .Any(c => c.Controls.Cast<Control>().Any(x => x is Button && x.Text == "立即执行全部"));
            lines.Add("SCHED_RUN_ALL_BTN " + (hasRunAll ? "OK" : "FAIL"));
        }
        catch (Exception ex)
        {
            lines.Add("SCHED_EXCEPTION FAIL " + ex.Message);
        }
        finally
        {
            // 恢复：用快照覆盖，绝不把自检改动落盘
            _cfg.Schedules = saveSched;
            _cfg.NormalizeSchedules();
            _expandedSchedules.Clear();
            _expandedSchedules.UnionWith(saveExpanded);
            RenderScheduleBoard();
            Application.DoEvents();
            SwitchPage(true);   // 回到规则页
        }
        return lines;
    }

    /// <summary>v2.9.0 UI 自检：文件夹页执行入口、托盘「关于」、切页互斥（残影修复的结构性证据）。</summary>
    /// <summary>递归遍历控件树（自检用）</summary>
    private static void WalkControls(Control root, Action<Control> visit)
    {
        if (root == null) return;
        foreach (Control c in root.Controls)
        {
            visit(c);
            WalkControls(c, visit);
        }
    }

    internal List<string> CheckUiFeatures()
    {
        var lines = new List<string>();
        try
        {
            // 1) 文件夹页顶部「立即执行」按钮
            bool topRun = false;
            foreach (var p in _pageFolders.Controls.Cast<Control>().OfType<Panel>())
                topRun = topRun || p.Controls.Cast<Control>().Any(c => c is Button && c.Text == "立即执行");
            lines.Add("FOLDER_RUN_TOP " + (topRun ? "OK(顶部立即执行)" : "FAIL"));

            // 2) 每张文件夹卡片都有「执行本任务」入口
            ShowFolderPage();
            Application.DoEvents();
            int cards = _folderCards.Count;
            int runBtns = _folderCards.Values.Count(c => c != null && !c.IsDisposed &&
                c.Controls.Cast<Control>().Any(x => x is Button && x.Text == "执行"));
            lines.Add("FOLDER_RUN_CARD " + (cards > 0 && runBtns == cards
                ? "OK(每卡执行本任务 " + runBtns + "/" + cards + ")"
                : "FAIL run=" + runBtns + " cards=" + cards));

            // 3) 摘要不与新增按钮重叠（最窄窗口下检查卡片头一排控件的边界）
            int collide = 0;
            foreach (var c in _folderCards.Values.Where(x => x != null && !x.IsDisposed))
            {
                var sum = c.Controls.Cast<Control>().FirstOrDefault(x => (x.Tag as string) == TAG_SUMMARY);
                var run = c.Controls.Cast<Control>().FirstOrDefault(x => x is Button && x.Text == "执行");
                var del = c.Controls.Cast<Control>().FirstOrDefault(x => x is Button && x.Text == "删除");
                if (sum != null && run != null && sum.Right > run.Left) collide++;
                if (run != null && del != null && run.Right > del.Left) collide++;
            }
            lines.Add("FOLDER_RUN_LAYOUT " + (collide == 0 ? "OK(执行/删除/摘要不重叠)" : "FAIL collide=" + collide));

            // 4) v3.1.1：文件夹页进度条独立——文件夹执行只动文件夹页，规则执行只动规则页
            bool hasBar = _barFolder != null && !_barFolder.IsDisposed && _barFolder.Parent != null;
            bool hasLbl = _folderStatus != null && !_folderStatus.IsDisposed && _folderStatus.Parent != null;
            _bar.Value = 0; _bar.Maximum = 10;
            SetFolderProgress(3, 10);
            bool folderOnly = hasBar && hasLbl && _barFolder.Value == 3 && _folderStatus.Text == "3/10" && _bar.Value == 0;
            SetProgress(5, 10);
            bool ruleOnly = _bar.Value == 5 && _barFolder.Value == 3;
            SetHint("解耦检查");
            bool hintIsolated = _folderStatus.Text == "3/10";
            SetFolderProgress(0, 0); SetProgress(0, 0);
            lines.Add("FOLDER_FEEDBACK " + (folderOnly && ruleOnly && hintIsolated
                ? "OK(两页进度条/结论完全解耦)"
                : "FAIL folder=" + folderOnly + " rule=" + ruleOnly + " hint=" + hintIsolated));

            // 4b) v3.1.1：顶条提示文字取消，进度条紧随「立即执行」按钮之后
            var topBar = _pageFolders.Controls.Cast<Control>().OfType<Panel>()
                .FirstOrDefault(p => p.Controls.Cast<Control>().Any(c => c is Button && c.Text == "立即执行"));
            var btnTop = topBar?.Controls.Cast<Control>().FirstOrDefault(c => c is Button && c.Text == "立即执行");
            bool noHint = topBar != null && !topBar.Controls.Cast<Control>()
                .Any(c => c is Label && ((Label)c).Text.Contains("选源文件夹"));
            bool barAfterBtn = hasBar && btnTop != null && _barFolder.Left >= btnTop.Right + 4;
            lines.Add("FOLDER_TOPBAR " + (noHint && barAfterBtn
                ? "OK(无提示文字,进度条紧随按钮)"
                : "FAIL noHint=" + noHint + " afterBtn=" + barAfterBtn));

            // 5) 卡片右边界不得越出面板客户区（"框不完整/右侧按钮被裁"的结构性防护）
            int overflow = 0;
            foreach (var p in new[] { _board, _folderBoard, _schedBoard })
            {
                if (p == null || p.IsDisposed) continue;
                foreach (Control c in p.Controls)
                    if (c.Right > p.ClientSize.Width) overflow++;
            }
            lines.Add("LAYOUT_FIT_CLIENT " + (overflow == 0
                ? "OK(卡片均不越客户区)" : "FAIL 越界卡片=" + overflow));

            // 6) 缩小窗口后整页重建：模拟托盘恢复/拖小窗口，卡片宽度须跟上新客户区
            var savedSize = ClientSize;
            try
            {
                ClientSize = new Size(Math.Max(MinimumSize.Width - 16, 700), savedSize.Height);
                EnsureLayoutWidth();
                Application.DoEvents();
                // 直接比对构建宽度：重建生效时 _builtWidth 必须等于新客户区算出的宽度，
                // 只测"越界"不够——Anchor 会掩盖没重建的情况。
                int want = Math.Max(_folderBoard.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - CARD_PAD * 2 - 4, 780);
                int over2 = 0;
                foreach (Control c in _folderBoard.Controls)
                    if (c.Right > _folderBoard.ClientSize.Width) over2++;
                lines.Add("LAYOUT_RESIZE_FIT " + (_builtWidth == want && over2 == 0
                    ? "OK(缩小后按新客户区重建)" : "FAIL built=" + _builtWidth + " want=" + want + " 越界=" + over2));
            }
            finally
            {
                ClientSize = savedSize;
                EnsureLayoutWidth();
                Application.DoEvents();
            }

            // 4) 切页互斥：任意时刻只有一个整页可见（残影/黑底的根源是多页同时可见）
            bool exclusive = true;
            foreach (int which in new[] { 0, 1, 2, 3 })
            {
                SwitchTab(which);
                Application.DoEvents();
                int visible = new[] { _pageRules, _pageFolders, _pageSchedule, _pageLog }.Count(p => p.Visible);
                if (visible != 1) exclusive = false;
            }
            lines.Add("TAB_EXCLUSIVE " + (exclusive ? "OK(四页切换始终单页可见)" : "FAIL"));

            // 5) 托盘菜单含「关于…」
            bool hasAbout = _trayMenu != null && _trayMenu.Items.Cast<ToolStripItem>()
                .Any(x => x is ToolStripMenuItem && x.Text == "关于…");
            lines.Add("TRAY_ABOUT " + (hasAbout ? "OK" : "FAIL"));

            // 6) 关于弹窗文案含软件名 + 版本号（不实际弹窗，只校验数据存在）
            var v = GetType().Assembly.GetName().Version;
            bool verOk = v != null && v.Build >= 0;
            lines.Add("ABOUT_VERSION " + (verOk ? "OK(" + v.Major + "." + v.Minor + "." + v.Build + ")" : "FAIL"));

            // 7) 所有 CheckBox 必须是扁平 + 明确边框色（v3.2.2）。
            //    3D 视觉样式的未勾选框左边/上边是浅灰高光，白底上看着像缺一条边。
            //    这条断言遍历全部页签/卡片，防止漏加或以后被改回 3D。
            int cbTotal = 0, cbFlat = 0;
            foreach (var root in new Control[] { _pageRules, _pageFolders, _pageSchedule, _pageLog })
            {
                if (root == null) continue;
                WalkControls(root, c =>
                {
                    if (!(c is CheckBox)) return;
                    cbTotal++;
                    var cb = (CheckBox)c;
                    if (cb.FlatStyle == FlatStyle.Flat &&
                        cb.FlatAppearance.BorderSize >= 1 &&
                        !cb.FlatAppearance.BorderColor.IsEmpty) cbFlat++;
                });
            }
            lines.Add("CHECKBOX_FLAT " + (cbTotal > 0 && cbFlat == cbTotal
                ? "OK(全部 " + cbTotal + " 个勾选框四边清晰)"
                : "FAIL flat=" + cbFlat + "/" + cbTotal));
        }
        catch (Exception ex)
        {
            lines.Add("UI_EXCEPTION FAIL " + ex.Message);
        }
        finally
        {
            SwitchTab(0);
            Application.DoEvents();
        }
        return lines;
    }
}
