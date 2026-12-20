using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FileOrganizer;

public partial class MainForm
{
    internal void Save()
    {
        ConfigStore.Save(_cfg);
    }

    // ================= 组 / 规则 增删改 =================

    private void AddGroup()
    {
        var g = new RuleGroup { Name = "组 " + (_cfg.Groups.Count + 1) };
        g.Rules.Add(new FileRule { Name = "规则 1" });
        _cfg.Groups.Add(g);
        _expandedGroups.Add(g.Id);
        Save();
        BeginRender();
        Log(LogKind.Info, "已新建组「" + g.Name + "」");
    }

    private void DelGroup(RuleGroup g)
    {
        if (_cfg.Groups.Count <= 1)
        {
            MessageBox.Show(this, "至少要保留一个组。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var msg = g.Rules.Count > 0
            ? "删除组「" + g.Name + "」及其中 " + g.Rules.Count + " 条规则？"
            : "删除组「" + g.Name + "」？";
        if (MessageBox.Show(this, msg, "确认删除", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        _cfg.Groups.Remove(g);
        _expandedGroups.Remove(g.Id);
        foreach (var r in g.Rules) _expandedRules.Remove(r.Id);
        Save();
        BeginRender();
        Log(LogKind.Info, "已删除组「" + g.Name + "」");
    }

    private void AddRule(RuleGroup g)
    {
        var r = new FileRule { Name = "规则 " + (g.Rules.Count + 1) };
        g.Rules.Add(r);
        _expandedRules.Add(r.Id);
        Save();
        BeginRender();
        Log(LogKind.Info, "已在「" + g.Name + "」下添加规则「" + r.Name + "」");
    }

    private void DuplicateRule(FileRule r)
    {
        var g = _cfg.Groups.FirstOrDefault(x => x.Rules.Contains(r));
        if (g == null) return;
        var copy = r.Clone();
        copy.Name = r.Name + " 副本";
        g.Rules.Insert(g.Rules.IndexOf(r) + 1, copy);
        _expandedRules.Add(copy.Id);
        Save();
        BeginRender();
        Log(LogKind.Info, "已复制规则「" + r.Name + "」");
    }

    private void DelRule(FileRule r)
    {
        var g = _cfg.Groups.FirstOrDefault(x => x.Rules.Contains(r));
        if (g == null) return;
        if (MessageBox.Show(this, "删除规则「" + r.Name + "」？", "确认删除",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        g.Rules.Remove(r);
        _expandedRules.Remove(r.Id);
        Save();
        BeginRender();
        Log(LogKind.Info, "已删除规则「" + r.Name + "」");
    }

    // ================= 文件夹任务 增 / 删 =================

    private void AddFolderTask()
    {
        var t = new FolderTask { Name = "文件夹任务 " + (_cfg.FolderTasks.Count + 1) };
        _cfg.FolderTasks.Add(t);
        _expandedFolderTasks.Add(t.Id);
        Save();
        BeginRender();
        Log(LogKind.Info, "已新建文件夹任务「" + t.Name + "」");
    }

    private void DelFolderTask(FolderTask t)
    {
        if (MessageBox.Show(this, "删除文件夹任务「" + t.Name + "」？\n（只删任务，不会动你的文件）",
                "确认删除", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _cfg.FolderTasks.Remove(t);
        _expandedFolderTasks.Remove(t.Id);
        Save();
        BeginRender();
        Log(LogKind.Info, "已删除文件夹任务「" + t.Name + "」");
    }

    // ================= 规则在组之间移动 =================

    /// <summary>
    /// 规则标题栏「移到」按钮的下拉菜单：列出其他组（点击即移动），
    /// 附带本组内上移/下移、新建组并移入。
    /// </summary>
    private void ShowMoveMenu(Control anchor, FileRule r)
    {
        var menu = BuildMoveMenu(r);
        if (menu == null) return;
        menu.Show(anchor, new Point(0, anchor.Height));
    }

    /// <summary>构建"移到"菜单（与显示分离，便于自检直接验菜单项）。
    /// 这里只放"移动"：跨组移动、本组内上下移、新建组并移入。
    /// 复制绝不混进来 —— 旧版把"复制到其他组"也塞在这个菜单里，两个区块的组名、
    /// 序号完全一样（都是 1./2./3. 加同名组），用户想"移到"却点到了下面那块的
    /// "复制到"，于是原组还在、目标组又多一份，看起来就像"移动变成了复制"。</summary>
    internal ContextMenuStrip BuildMoveMenu(FileRule r)
    {
        var from = _cfg.Groups.FirstOrDefault(x => x.Rules.Contains(r));
        if (from == null) return null;

        var menu = new ContextMenuStrip { ShowImageMargin = false };

        // 菜单关闭后再销毁自己：在 Closed 事件里同步 Dispose，WinForms 收尾时还会访问自身，
        // 抛「无法访问已释放的对象。对象名：ContextMenuStrip」。
        menu.Closed += (s, e) => RunAfterMenu(() => { if (!menu.IsDisposed) menu.Dispose(); });

        // 菜单里的每一项都会触发整块重建（卡片、按钮全被 Dispose），
        // 而 anchor 就是规则卡片里的按钮 —— 同步执行的话，菜单还没收尾，owner 已经没了，
        // 于是崩在 ContextMenuStrip 上。必须等菜单彻底关闭后再动界面。
        Action<Action> act = a => RunAfterMenu(a);

        var others = _cfg.Groups.Where(x => !ReferenceEquals(x, from)).ToList();
        menu.Items.Add(new ToolStripMenuItem("移到其他组") { Enabled = false });
        if (others.Count == 0)
            menu.Items.Add(new ToolStripMenuItem("（还没有其他组）") { Enabled = false });
        foreach (var t in others)
        {
            var target = t;
            // 明确写"移到 →"：即使组名重复、组很多，也不会和别的操作看串
            var item = new ToolStripMenuItem($"移到 → {target.Name}（{target.Rules.Count} 条）"
                                             + (target.Enabled ? "" : "  · 已停用"));
            item.Click += (s, e) => act(() => MoveRuleTo(r, target));
            menu.Items.Add(item);
        }

        menu.Items.Add(new ToolStripSeparator());
        int idx = from.Rules.IndexOf(r);
        var up = new ToolStripMenuItem("在本组内上移") { Enabled = idx > 0 };
        up.Click += (s, e) => act(() => ShiftRule(r, -1));
        var down = new ToolStripMenuItem("在本组内下移") { Enabled = idx >= 0 && idx < from.Rules.Count - 1 };
        down.Click += (s, e) => act(() => ShiftRule(r, 1));
        menu.Items.Add(up);
        menu.Items.Add(down);

        menu.Items.Add(new ToolStripSeparator());
        var toNew = new ToolStripMenuItem("新建组并移入…");
        toNew.Click += (s, e) => act(() =>
        {
            var g = new RuleGroup { Name = "组 " + (_cfg.Groups.Count + 1) };
            _cfg.Groups.Add(g);
            MoveRuleTo(r, g);
        });
        menu.Items.Add(toNew);
        return menu;
    }

    /// <summary>显示"复制"菜单：本组复制一份 + 复制到其他组，只放复制相关操作。</summary>
    private void ShowCopyMenu(Control anchor, FileRule r)
    {
        var menu = BuildCopyMenu(r);
        if (menu == null) return;
        menu.Show(anchor, new Point(0, anchor.Height));
    }

    /// <summary>构建"复制"菜单（与显示分离，便于自检直接验菜单项）。</summary>
    internal ContextMenuStrip BuildCopyMenu(FileRule r)
    {
        var from = _cfg.Groups.FirstOrDefault(x => x.Rules.Contains(r));
        if (from == null) return null;

        var menu = new ContextMenuStrip { ShowImageMargin = false };
        menu.Closed += (s, e) => RunAfterMenu(() => { if (!menu.IsDisposed) menu.Dispose(); });
        Action<Action> act = a => RunAfterMenu(a);

        var here = new ToolStripMenuItem("在本组复制一份");
        here.Click += (s, e) => act(() => DuplicateRule(r));
        menu.Items.Add(here);

        var others = _cfg.Groups.Where(x => !ReferenceEquals(x, from)).ToList();
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("复制到其他组") { Enabled = false });
        if (others.Count == 0)
            menu.Items.Add(new ToolStripMenuItem("（还没有其他组）") { Enabled = false });
        foreach (var t in others)
        {
            var target = t;
            var item = new ToolStripMenuItem($"复制到 ⇉ {target.Name}（{target.Rules.Count} 条）"
                                             + (target.Enabled ? "" : "  · 已停用"));
            item.Click += (s, e) => act(() => CopyRuleTo(r, target));
            menu.Items.Add(item);
        }
        return menu;
    }

    /// <summary>
    /// 把动作推迟到当前消息（菜单收尾）之后执行。
    /// 事件里同步重建界面 = 正在处理事件的控件被 Dispose，是最常见的崩溃源；
    /// 统一走这里，别在按钮/菜单项的 Click 里直接调会重建界面的方法。
    /// </summary>
    private void RunAfterMenu(Action a)
    {
        if (a == null) return;
        try
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() =>
            {
                try { a(); }
                catch (Exception ex) { Log(LogKind.Error, "操作失败：" + ex.Message); }
            }));
            else a();
        }
        catch { try { a(); } catch { } }
    }

    internal void MoveRuleTo(FileRule r, RuleGroup target)
    {
        var from = _cfg.Groups.FirstOrDefault(x => x.Rules.Contains(r));
        if (from == null || ReferenceEquals(from, target)) return;

        from.Rules.Remove(r);
        target.Rules.Add(r);
        // 目标组自动展开 + 滚动过去，否则"点了没反应"（移过去了但看不见）
        _expandedGroups.Add(target.Id);
        Save();
        BeginRender();
        Log(LogKind.Info, $"已把规则「{r.Name}」从「{from.Name}」移到「{target.Name}」");
        if (!target.Enabled)
        {
            Log(LogKind.Info, $"注意：目标组「{target.Name}」当前是停用状态，执行时会整组跳过，需要的话记得勾上「启用」");
            SetHint($"规则已移到「{target.Name}」，但该组是停用状态，执行时会被跳过", true);
        }
        BeginInvoke(new Action(() => ScrollToGroup(target)));
    }

    /// <summary>复制一条规则到别的组（原组保留），用于同一条规则要往两个地方各走一份</summary>
    internal void CopyRuleTo(FileRule r, RuleGroup target)
    {
        var from = _cfg.Groups.FirstOrDefault(x => x.Rules.Contains(r));
        if (from == null || target == null) return;

        var copy = r.Clone();          // Clone 自带新 Id
        copy.Name = r.Name + "（副本）";
        target.Rules.Add(copy);
        _expandedGroups.Add(target.Id);
        Save();
        BeginRender();
        Log(LogKind.Info, $"已把规则「{r.Name}」复制到「{target.Name}」（该组现有 {target.Rules.Count} 条）");
        if (!target.Enabled)
        {
            Log(LogKind.Info, $"注意：目标组「{target.Name}」当前是停用状态，执行时会整组跳过");
            SetHint($"已复制到「{target.Name}」，但该组是停用状态，执行时会被跳过", true);
        }
        BeginInvoke(new Action(() => ScrollToGroup(target)));
    }

    /// <summary>
    /// 一键检查所有启用规则用到的路径：是否存在、能不能写、是本地盘还是网络盘（含 WebDAV 挂载）。
    /// 网络盘断开时 Directory.Exists 会阻塞几秒，所以整个检查放后台，界面不卡。
    /// </summary>
    internal void CheckAllPaths()
    {
        // 先在 UI 线程把要查的路径快照下来，后台只做 IO，避免和界面编辑打架
        var jobs = new List<(string where, string label, string path)>();
        foreach (var g in _cfg.Groups)
        {
            if (!g.Enabled) continue;
            foreach (var r in g.Rules)
            {
                if (!r.Enabled) continue;
                var where = g.Name + " / " + r.Name;
                jobs.Add((where, "源文件夹", PathCheck.Clean(r.SourceDir)));
                if (r.DoMove) jobs.Add((where, "移到", PathCheck.Clean(r.MoveTarget)));
                if (r.DoCopy) jobs.Add((where, "复制到", PathCheck.Clean(r.CopyTarget)));
            }
        }
        foreach (var t in _cfg.FolderTasks)
        {
            if (!t.Enabled) continue;
            var where = "文件夹任务 / " + t.Name;
            jobs.Add((where, "源文件夹", PathCheck.Clean(t.SourceDir)));
            if (t.DoMove) jobs.Add((where, "移到", PathCheck.Clean(t.MoveTarget)));
            if (t.DoCopy) jobs.Add((where, "复制到", PathCheck.Clean(t.CopyTarget)));
        }

        if (jobs.Count == 0)
        {
            SetHint("没有启用的规则或文件夹任务，没什么可检查的", true);
            return;
        }

        SetHint("正在检查路径（网络盘可能要等几秒）…");

        Task.Run(() =>
        {
            var issues = new List<string>();
            int ok = 0;
            foreach (var j in jobs)
            {
                if (j.path.Length == 0) { issues.Add($"「{j.where}」{j.label} 没填"); continue; }
                var res = PathCheck.Check(j.path);
                if (res.Usable && res.Writable) ok++;
                else issues.Add($"「{j.where}」{j.label}：{res.Summary}");
            }
            return new { ok, total = jobs.Count, issues };
        }).ContinueWith(t =>
        {
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (t.IsFaulted || t.Result == null) { SetHint("路径检查失败", true); return; }
                    var r = t.Result;
                    foreach (var s in r.issues) Log(LogKind.Info, "路径检查 — " + s);
                    if (r.issues.Count == 0)
                    {
                        Log(LogKind.Info, $"路径检查通过：{r.ok} 个路径都可读可写");
                        SetHint($"路径检查通过：{r.ok} 个路径都可读可写");
                    }
                    else
                    {
                        Log(LogKind.Info, $"路径检查：{r.ok}/{r.total} 个可用，{r.issues.Count} 个有问题（见上）");
                        SetHint($"路径检查：{r.issues.Count} 个路径有问题，详见运行日志", true);
                    }
                }));
            }
            catch { }
        });
    }

    /// <summary>整个组上移/下移（只改顺序，不动内容）</summary>
    internal void MoveGroup(RuleGroup g, int dir)
    {
        int i = _cfg.Groups.IndexOf(g), j = i + dir;
        if (i < 0 || j < 0 || j >= _cfg.Groups.Count) return;
        _cfg.Groups.RemoveAt(i);
        _cfg.Groups.Insert(j, g);
        Save();
        BeginRender();
        Log(LogKind.Info, $"组「{g.Name}」已{(dir < 0 ? "上" : "下")}移到第 {j + 1} 位");
    }

    private void ShiftRule(FileRule r, int dir)
    {
        var g = _cfg.Groups.FirstOrDefault(x => x.Rules.Contains(r));
        if (g == null) return;
        int i = g.Rules.IndexOf(r), j = i + dir;
        if (i < 0 || j < 0 || j >= g.Rules.Count) return;
        g.Rules.RemoveAt(i);
        g.Rules.Insert(j, r);
        Save();
        BeginRender();
        Log(LogKind.Info, $"规则「{r.Name}」在「{g.Name}」内{(dir < 0 ? "上" : "下")}移一位");
    }

    /// <summary>滚动到指定组卡片顶部。card.Top 里含当前滚动偏移，必须换算回文档坐标。</summary>
    private void ScrollToGroup(RuleGroup g)
    {
        if (_board == null || _board.IsDisposed) return;
        if (!_groupCards.TryGetValue(g.Id, out var card) || card == null || card.IsDisposed) return;
        int docTop = card.Top + Math.Abs(_board.AutoScrollPosition.Y);
        _board.AutoScrollPosition = new Point(0, Math.Max(docTop - _board.Padding.Top, 0));
        _board.PerformLayout();
    }

    /// <summary>
    /// 「撤销上次」：把最近一次「开始」执行造成的移动/复制整批回退。
    /// 与「恢复规则备份」完全无关——那个是配置，这个是真实文件。
    /// </summary>
    private void UndoLast()
    {
        if (_running || _preflighting) { MessageBox.Show(this, "正在执行中，请稍候。", "提示"); return; }

        var rec = UndoStore.Load();
        if (rec == null || !rec.HasEntries)
        {
            MessageBox.Show(this, "没有可撤销的操作。\n\n先点「开始」执行一次整理，之后才能撤销。",
                "撤销上次", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (rec.Undone)
        {
            MessageBox.Show(this, "上一次操作已经撤销过了，不会重复撤销。",
                "撤销上次", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        int moves = rec.Entries.Count(e => e != null && e.Op == "移动");
        int copies = rec.Entries.Count(e => e != null && e.Op == "复制");
        int backed = rec.Entries.Count(e => e != null && !string.IsNullOrEmpty(e.BackupPath));
        var ask = "撤销上一次执行（" + rec.Time + "，" + rec.Source + "）：\n\n" +
                  "• 移动 " + moves + " 项 → 搬回原位置\n" +
                  "• 复制 " + copies + " 项 → 删除副本\n" +
                  (backed > 0 ? "• 其中 " + backed + " 项有覆盖备份 → 一并还原\n" : "") +
                  "\n只回退台账里记录的文件，源文件夹里其它内容不会动。\n确定撤销？";
        if (MessageBox.Show(this, ask, "撤销上次",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        Log(LogKind.Info, "撤销上次：开始回退 " + rec.Entries.Count + " 项（" + rec.Time + "）");
        var result = UndoEngine.Run(rec, Log);

        // 有任何失败/跳过就保留台账待撤销状态，让用户看到报告后自己决定；全部成功才标记已撤销。
        if (result.Fail == 0 && result.Skip == 0)
        {
            string m;
            if (UndoStore.MarkUndone(rec, out m))
                Log(LogKind.Info, "撤销完成：" + result + "；" + m);
            else
                Log(LogKind.Error, "撤销完成但标记失败：" + m);
        }
        else
        {
            Log(LogKind.Info, "撤销结束（有跳过/失败，台账保留）：" + result);
        }

        var detail = "撤销结果：" + result + "\n\n";
        foreach (var it in result.Items.Take(12))
            detail += "• " + it.Name + " — " + it.Message + "\n";
        if (result.Items.Count > 12) detail += "…其余 " + (result.Items.Count - 12) + " 项详见运行日志\n";
        if (result.Fail > 0 || result.Skip > 0)
            detail += "\n有项目未能回退，台账仍保留。请按上面的说明手动处理，或查看运行日志。";
        MessageBox.Show(this, detail, "撤销上次", MessageBoxButtons.OK,
            result.Fail > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    private void RestoreBackup()
    {
        var cfg = ConfigStore.LoadBackup();
        if (cfg == null)
        {
            MessageBox.Show(this, "没有可恢复的上一份配置。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show(this, "恢复到上次打开程序（或上次导入）前的配置？\n当前的改动会被覆盖。",
                "确认恢复", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        _cfg = cfg;
        _expandedGroups.Clear();
        _expandedRules.Clear();
        _expandedFolderTasks.Clear();
        Save();
        RenderAll();
        SetupTimer();
        Log(LogKind.Info, "已恢复上一份配置");
        MessageBox.Show(this, "已恢复。", "完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    // ================= 日志 / 进度 =================

    internal void Log(LogKind kind, string msg)
    {
        if (InvokeRequired) { BeginInvoke(new Action(() => Log(kind, msg))); return; }
        if (_logBox == null || _logBox.IsDisposed) return;

        string tag;
        switch (kind)
        {
            case LogKind.Ok: tag = "[完成]"; break;
            case LogKind.Skip: tag = "[跳过]"; break;
            case LogKind.Error: tag = "[失败]"; break;
            case LogKind.Plan: tag = "[计划]"; break;
            default: tag = "[提示]"; break;
        }
        _logBox.Items.Add(DateTime.Now.ToString("HH:mm:ss") + " " + tag + " " + msg);
        while (_logBox.Items.Count > 2000) _logBox.Items.RemoveAt(0);
        _logBox.TopIndex = _logBox.Items.Count - 1;
    }

    internal void SetProgress(int i, int n)
    {
        if (InvokeRequired) { BeginInvoke(new Action(() => SetProgress(i, n))); return; }
        // v3.1.1：只管规则页——文件夹页进度条解耦，由 SetFolderProgress 单独驱动，两边不再联动
        if (_bar != null && !_bar.IsDisposed)
        {
            if (n <= 0)
            {
                if (_bar.Value > 0) _bar.Value = 0;
            }
            else
            {
                // 必须先把 Value 压到新上限以下再改 Maximum，否则 ProgressBar 会抛异常
                if (_bar.Value > n) _bar.Value = 0;
                if (_bar.Maximum != n) _bar.Maximum = n;
                _bar.Value = Math.Min(Math.Max(i, 0), n);
            }
        }
        if (_lblProgress != null && !_lblProgress.IsDisposed) _lblProgress.Text = n <= 0 ? "" : i + "/" + n;
    }

    /// <summary>v3.1.1：文件夹页进度条独立驱动——只在执行文件夹任务时更新，规则页进度条不受影响</summary>
    internal void SetFolderProgress(int i, int n)
    {
        if (InvokeRequired) { BeginInvoke(new Action(() => SetFolderProgress(i, n))); return; }
        if (_barFolder == null || _barFolder.IsDisposed) return;
        if (n <= 0)
        {
            if (_barFolder.Value > 0) _barFolder.Value = 0;
            SetFolderStatus("");
            return;
        }
        if (_barFolder.Value > n) _barFolder.Value = 0;
        if (_barFolder.Maximum != n) _barFolder.Maximum = n;
        _barFolder.Value = Math.Min(Math.Max(i, 0), n);
        SetFolderStatus(i + "/" + n);
    }

    /// <summary>v3.1.0：文件夹页状态标签——与规则页进度标签/结论同步（执行中…、i/n、完成、本次完成：…）</summary>
    internal void SetFolderStatus(string text, bool warn = false)
    {
        if (_folderStatus == null || _folderStatus.IsDisposed) return;
        _folderStatus.Text = text ?? "";
        _folderStatus.ForeColor = warn ? C_DANGER : C_SUB;
    }

    // ================= 执行 =================

    /// <summary>
    /// v3.3.4：规则页「开始」与托盘「立即整理文件」共用的过滤器。
    /// 只跑文件规则；文件夹任务走文件夹页的独立入口，不再跟着文件一起执行。
    /// TargetId 留空 = 不限制具体组，所有启用组都参与。
    /// </summary>
    internal static EngineFilter ManualFileFilter() => new EngineFilter("rule", null);

    /// <summary>v3.1.1：本次执行是否纯文件夹任务（无文件规则）——决定进度/结论写到哪一页</summary>
    private static bool IsFolderOnlyRun(AppConfig cfg)
    {
        return (cfg.Groups == null || cfg.Groups.Count == 0)
            && cfg.FolderTasks != null && cfg.FolderTasks.Count > 0;
    }

    private Engine MakeEngine(AppConfig cfg)
    {
        var opt = new Engine.Options
        {
            Recursive = _cfg.Options.Recursive,
            Contains = _cfg.Options.Contains,
            Dup = _cfg.Options.Dup,
            OverwriteConfirmed = _cfg.Options.OverwriteConfirmed,
            BackupOverwritten = _cfg.Options.BackupOverwritten
        };
        // v3.1.1：进度回调按本次执行内容分流——纯文件夹任务走文件夹页进度条，
        // 有文件规则参与（含定时全量）走规则页进度条，两页不再同时显示进度
        _folderRunMode = IsFolderOnlyRun(cfg);
        return new Engine(cfg, opt, Log, _folderRunMode ? (Action<int, int>)SetFolderProgress : SetProgress,
            () => _cts != null && _cts.IsCancellationRequested);
    }

    // v2.8.0：取消「预览」——DoPreview / PreviewAsync 已移除，日志链路一并去掉。

    private void DoStart()
    {
        if (_running || _preflighting) { MessageBox.Show(this, "正在执行中，请稍候。", "提示"); return; }

        int rules = _cfg.Groups.Where(g => g.Enabled).Sum(g => g.Rules.Count(r => r.Enabled));
        int groups = _cfg.Groups.Count(g => g.Enabled);
        int folderTasks = _cfg.FolderTasks.Count(t => t.Enabled && t.Subdirs != null && t.Subdirs.Count > 0 &&
            ((t.DoMove && !string.IsNullOrWhiteSpace(t.MoveTarget)) ||
             (t.DoCopy && !string.IsNullOrWhiteSpace(t.CopyTarget))));
        // v3.3.4：这里只整理文件。文件夹任务与文件规则各走各的入口，不再一起执行。
        if (rules == 0)
        {
            MessageBox.Show(this,
                folderTasks > 0
                    ? "当前没有可执行的整理规则。\n\n你有 " + folderTasks + " 条启用的文件夹任务，\n请到「文件夹移动」页点「立即执行」单独处理。"
                    : "当前没有可执行的整理规则。\n\n检查：\n• 组 / 规则是否勾了「启用」\n• 源文件夹和「移到/复制到」是否都填了",
                "没有可执行的任务", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            SetHint("没有可执行的整理规则（文件夹任务请到「文件夹移动」页执行）", true);
            return;
        }

        var tip = "开始整理文件？\n\n参与本次：启用组 " + groups + " 个、启用规则 " + rules +
                  " 条。\n只处理文件规则，不搬文件夹。";
        if (folderTasks > 0)
            tip += "\n\n当前 " + folderTasks + " 条文件夹任务本次不会执行，请到「文件夹移动」页单独执行。";
        if (MessageBox.Show(this, tip,
                "确认执行", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        // scoped 只带文件规则：预检也不去碰文件夹任务的路径，避免无关网络盘误报
        var scoped = new AppConfig { Options = _cfg.Options, Auto = _cfg.Auto, Groups = _cfg.Groups };
        // 执行前先探一遍路径（含网络盘 / WebDAV 挂载盘），断了或不存在就先说清，不要跑到一半才失败
        RunPreflightThen(() => RunCore("手动", scoped, false, ManualFileFilter()), scoped);
    }

    /// <summary>执行前路径预检：后台线程查，跑完再决定是否继续。网络盘断开会阻塞几秒，不能放 UI 线程。</summary>
    private void RunPreflightThen(Action next, AppConfig cfg = null)
    {
        // v3.3.4：只检查本次真正参与的任务；两类入口各传各的 scoped，互不干扰
        var use = cfg ?? _cfg;
        var jobs = new List<(string where, string label, string path)>();
        foreach (var g in use.Groups.Where(x => x.Enabled))
            foreach (var r in g.Rules.Where(x => x.Enabled))
            {
                var where = g.Name + " / " + r.Name;
                if (PathCheck.Clean(r.SourceDir).Length > 0) jobs.Add((where, "源文件夹", PathCheck.Clean(r.SourceDir)));
                if (r.DoMove && PathCheck.Clean(r.MoveTarget).Length > 0) jobs.Add((where, "移到", PathCheck.Clean(r.MoveTarget)));
                if (r.DoCopy && PathCheck.Clean(r.CopyTarget).Length > 0) jobs.Add((where, "复制到", PathCheck.Clean(r.CopyTarget)));
            }
        foreach (var t in use.FolderTasks.Where(x => x.Enabled))
        {
            var where = "文件夹任务 / " + t.Name;
            if (PathCheck.Clean(t.SourceDir).Length > 0) jobs.Add((where, "源文件夹", PathCheck.Clean(t.SourceDir)));
            if (t.DoMove && PathCheck.Clean(t.MoveTarget).Length > 0) jobs.Add((where, "移到", PathCheck.Clean(t.MoveTarget)));
            if (t.DoCopy && PathCheck.Clean(t.CopyTarget).Length > 0) jobs.Add((where, "复制到", PathCheck.Clean(t.CopyTarget)));
        }

        if (jobs.Count == 0) { next(); return; }

        // 2026-12-21：预检在后台跑的这段时间也算“执行中”，否则两个入口能前后脚都挤进来
        if (_running || _preflighting) { MessageBox.Show(this, "正在执行中，请稍候。", "提示"); return; }
        _preflighting = true;
        SetHint("执行前检查路径…");
        try
        {
            Task.Run(() =>
            {
                var bad = new List<string>();
                foreach (var j in jobs)
                {
                    var res = PathCheck.Check(j.path);
                    if (!res.Usable) bad.Add($"「{j.where}」{j.label}：{res.Summary}");
                }
                return bad;
            }).ContinueWith(t =>
            {
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        _preflighting = false;
                        var bad = (t.IsFaulted || t.Result == null) ? new List<string>() : t.Result;
                        if (bad.Count == 0) { next(); return; }

                        foreach (var s in bad) Log(LogKind.Info, "预检 — " + s);
                        var msg = string.Join("\n", bad.Take(8));
                        if (bad.Count > 8) msg += $"\n…还有 {bad.Count - 8} 处";

                        if (MessageBox.Show(this,
                                "这些路径现在访问不到（网络盘断开、目录被移走、或没有权限）：\n\n" + msg +
                                "\n\n继续执行会跳过这些路径对应的操作，确定开始？",
                                "执行前路径检查", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                            next();
                        else
                            SetHint("已取消：" + bad.Count + " 个路径访问不到", true);
                    }));
                }
                catch { _preflighting = false; }
            });
        }
        catch
        {
            _preflighting = false;
            throw;
        }
    }

    private void RunGroup(RuleGroup g)
    {
        if (_running || _preflighting) { MessageBox.Show(this, "正在执行中，请稍候。", "提示"); return; }

        var tip = g.Enabled
            ? "只执行组「" + g.Name + "」里的规则？（其他组不参与）"
            : "组「" + g.Name + "」当前是停用状态，仍要单独执行吗？";
        if (MessageBox.Show(this, tip, "确认执行", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        // 2026-12-21：给引擎一份“临时启用”的克隆，不在原对象上来回改 Enabled——
        // 以前 finally 在后台线程读 Enabled 之前就把它还原成 false，停用组单跑可能直接空跑。
        var runGroup = g.Clone();
        runGroup.Enabled = true;      // 用户明确点了执行，临时放开组开关；规则自身开关仍然生效
        var scoped = new AppConfig
        {
            Options = _cfg.Options,
            Auto = _cfg.Auto,
            Groups = new List<RuleGroup> { runGroup }
        };
        RunCore("单组[" + g.Name + "]", scoped);
    }

    private void RunNow()
    {
        if (_running || _preflighting) { Log(LogKind.Skip, "定时：上次还没执行完，本次跳过"); return; }
        // v3.3.4：托盘「立即整理文件」同样只跑文件规则，文件夹任务不跟着执行
        RunCore("手动·文件", null, true, ManualFileFilter());
    }

    private void RunCore(string source, AppConfig scoped = null, bool silent = false, EngineFilter filter = null, Action onDone = null)
    {
        if (_running) { if (onDone != null) onDone(); return; }
        _running = true;
        _cts = new CancellationTokenSource();
        // v3.1.1：先按本次执行内容定好 _folderRunMode，结论/进度各写各的页，不再互相联动
        _folderRunMode = IsFolderOnlyRun(scoped ?? _cfg);
        if (_folderRunMode)
        {
            SetFolderProgress(0, 0);
            SetFolderStatus(source + "：正在扫描源文件夹…");
        }
        else
        {
            SetProgress(0, 0);
            if (_lblProgress != null && !_lblProgress.IsDisposed) _lblProgress.Text = "执行中…";
            SetHint(source + "：正在扫描源文件夹…");
        }

        var eng = MakeEngine(scoped ?? _cfg);
        RunEngineAsync(eng, source, silent, filter, onDone);
    }

    private async void RunEngineAsync(Engine eng, string source, bool silent, EngineFilter filter = null, Action onDone = null)
    {
        ExecResult result = new ExecResult();
        try
        {
            result = await Task.Run(() => eng.Execute(source, filter));
        }
        catch (Exception ex)
        {
            Log(LogKind.Error, source + " 执行异常：" + ex.Message);
        }
        finally
        {
            _running = false;
            if (_cts != null) { _cts.Dispose(); _cts = null; }
        }

        try
        {
            var rep = result.Report;
            Log(LogKind.Info, "本次结果：" + result);

            // 执行结束即落盘"撤销台账"：只保留最近一次，覆盖前自动轮转留档。
            // 下一次执行会替换它，所以这里不做追加。
            if (result.Undo != null && result.Undo.HasEntries)
            {
                string umsg;
                if (UndoStore.Save(result.Undo, out umsg))
                    Log(LogKind.Info, "撤销台账：" + umsg + "（点「撤销上次」可整批回退）");
                else
                    Log(LogKind.Error, "撤销台账：" + umsg);
            }

            // v3.1.1：结论按页显示——文件夹任务执行写到文件夹页状态标签，规则执行写到规则页结论栏
            if (rep != null && rep.Items.Count == 0)
            {
                // 0 个文件被处理时，以前只写日志（在另一个页签里），用户看到的就是"没反应"
                if (_folderRunMode)
                {
                    // 先清进度条（会顺带清状态标签），再写结论，顺序不能反
                    SetFolderProgress(0, 0);
                    SetFolderStatus(rep.Describe() + "（详见运行日志）", true);
                }
                else
                {
                    if (_lblProgress != null && !_lblProgress.IsDisposed) _lblProgress.Text = "0 个";
                    SetHint(rep.Describe() + "（详见运行日志）", true);
                }
                if (silent) TrayBalloon("定时执行：没有文件被处理", rep.Describe());
                else MessageBox.Show(this, ExplainEmpty(rep), "没有文件被处理",
                         MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (_folderRunMode)
            {
                SetFolderStatus("本次完成：" + result + (result.Fail > 0 ? "（有失败项，详见运行日志）" : ""), result.Fail > 0);
            }
            else
            {
                if (_lblProgress != null && !_lblProgress.IsDisposed) _lblProgress.Text = "完成";
                SetHint("本次完成：" + result + (result.Fail > 0 ? "（有失败项，详见运行日志）" : ""), result.Fail > 0);
            }
            if (silent) TrayBalloon("定时执行完成", result.ToString());
        }
        finally
        {
            if (onDone != null) onDone();   // 队列串行：这一条跑完再跑下一条
        }
    }

    /// <summary>把"为什么一个都没处理"逐条讲清楚</summary>
    private static string ExplainEmpty(PlanReport rep)
    {
        var sb = new StringBuilder();
        sb.AppendLine(rep.Describe());
        sb.AppendLine();

        int shown = 0;
        foreach (var st in rep.Stats)
        {
            if (shown >= 8) { sb.AppendLine("…（其余规则略，详见运行日志）"); break; }
            shown++;

            if (!string.IsNullOrEmpty(st.SkipReason))
            {
                sb.AppendLine("• " + st.Head + " 没参与：" + st.SkipReason);
                continue;
            }
            if (st.Matched > 0)
            {
                sb.AppendLine("• " + st.Head + " 匹配 " + st.Matched + " 个");
                continue;
            }

            sb.AppendLine("• " + st.Head + " 扫描 " + st.Scanned + " 个文件，0 个匹配");
            if (st.NearMiss.Count > 0)
            {
                sb.AppendLine("    目录里有文件名含你填的前缀，例如：");
                sb.AppendLine("    " + st.NearMiss[0]);
                if (!string.IsNullOrEmpty(st.SuggestPrefix))
                    sb.AppendLine("    建议：把前缀改成「" + st.SuggestPrefix + "」，或勾选「包含匹配」");
                else
                    sb.AppendLine("    建议：勾选「包含匹配」");
            }
            else if (st.Scanned > 0)
            {
                sb.AppendLine("    目录里的文件名都不含你填的前缀，确认是否写错。");
            }
        }

        sb.AppendLine();
        sb.AppendLine("详细过程见「运行日志」页。");
        return sb.ToString();
    }

    private void TrayBalloon(string title, string text)
    {
        if (_tray == null) return;
        try { _tray.ShowBalloonTip(3000, title, text, ToolTipIcon.Info); } catch { }
    }

    private void CancelRun()
    {
        if (!_running) { MessageBox.Show(this, "当前没有正在执行的任务。", "提示"); return; }
        if (_cts != null) _cts.Cancel();
        SetHint("已请求取消：当前这一项做完后停止");
        Log(LogKind.Info, "已请求取消：当前这一项做完后停止");
    }

    // ================= 定时执行（单一定时器轮询 + Scheduler 判定） =================

    /// <summary>诊断用：定时器是否真的在跑（为 false 就永远不会到点执行）</summary>
    internal bool TimerRunning => _timer != null && _timer.Enabled;

    /// <summary>诊断用：当前是否有任务正在执行（含队列中未开始）</summary>
    internal bool ScheduleBusy => _running || _preflighting || _queueRunning;

    /// <summary>诊断用：日志快照（断言"真的跑过、来源标了定时"）</summary>
    internal string[] LogSnapshot()
        => _logBox == null ? new string[0] : _logBox.Items.Cast<object>().Select(x => x?.ToString() ?? "").ToArray();

    /// <summary>诊断用：手动跑一次"到点判定"，与 Timer.Tick 走同一条链路，不是另写一套</summary>
    internal void TickForTest() => TickSchedules();

    // 执行队列：同一时刻多条命中时串行跑，避免并发；先文件夹后文件在入队时排好序
    private readonly Queue<GroupSchedule> _runQueue = new Queue<GroupSchedule>();
    private bool _queueRunning;

    /// <summary>
    /// v2.8.0：单一定时器轮询（15s），旧的全局 Auto 定时不再使用。
    /// 定时器只负责"定期叫醒"，四种模式的判定/去重/下次时刻全在 Scheduler 里。
    /// </summary>
    private void SetupTimer()
    {
        if (_timer != null) { _timer.Stop(); _timer.Dispose(); _timer = null; }
        _timer = new System.Windows.Forms.Timer { Interval = Scheduler.TICK_MS };
        _timer.Tick += (s, e) => TickSchedules();
        _timer.Start();
        RefreshAllScheduleBadges();
    }

    private void TickSchedules()
    {
        try
        {
            if (_cfg == null || _cfg.Schedules == null) return;
            var now = DateTime.Now;
            var fired = new List<GroupSchedule>();

            foreach (var s in _cfg.Schedules)
            {
                if (s == null || !s.Enabled) continue;
                try
                {
                    DateTime at;
                    if (_schedTracker.ShouldFire(s, now, out at)) fired.Add(s);
                }
                catch (Exception ex)
                {
                    Log(LogKind.Error, "定时计算异常：" + ScheduleName(s) + " " + ex.Message);
                }
            }

            if (fired.Count == 0) { RefreshAllScheduleBadges(); return; }

            if (_running || _preflighting || _queueRunning)
            {
                // 重入保护：上一批还没跑完（或还在预检），本轮到点的项跳过并写清楚日志，不并发
                foreach (var s in fired)
                    Log(LogKind.Skip, "定时：「" + ScheduleName(s) + "」到点，但上一批还没执行完，本次跳过");
                RefreshAllScheduleBadges();
                return;
            }

            // 先文件夹任务、后文件规则组（沿用总执行顺序）
            foreach (var s in fired.OrderBy(x => x.Kind == "folder" ? 0 : 1))
                _runQueue.Enqueue(s);
            PumpRunQueue("定时·");
            RefreshAllScheduleBadges();
        }
        catch (Exception ex)
        {
            Log(LogKind.Error, "定时轮询异常：" + ex.Message);   // 异常隔离：不影响定时器本身
        }
    }

    /// <summary>按队列串行执行到下一条；来源前缀区分「定时·」与「手动·」。</summary>
    private void PumpRunQueue(string sourcePrefix)
    {
        if (_queueRunning || _running || _preflighting) return;
        if (_runQueue.Count == 0) { _queueRunning = false; return; }
        _queueRunning = true;

        var s = _runQueue.Dequeue();
        var name = ScheduleName(s);
        if (!IsScheduleTargetActive(s))
        {
            Log(LogKind.Skip, "定时：「" + name + "」到点，但对应的组/任务本身未启用，跳过");
            _queueRunning = false;
            PumpRunQueue(sourcePrefix);
            return;
        }

        var source = sourcePrefix + name;
        RunCore(source, null, sourcePrefix == "定时·",
                new EngineFilter(s.Kind, s.TargetId),
                () => { _queueRunning = false; PumpRunQueue(sourcePrefix); });
    }

    private bool IsScheduleTargetActive(GroupSchedule s)
    {
        if (s == null) return false;
        if (s.Kind == "folder")
        {
            var t = _cfg.FolderTasks.FirstOrDefault(x => x != null && x.Id == s.TargetId);
            return t != null && t.Enabled;
        }
        var g = _cfg.Groups.FirstOrDefault(x => x != null && x.Id == s.TargetId);
        return g != null && g.Enabled;
    }

    private string ScheduleName(GroupSchedule s)
    {
        if (s == null) return "(已删除)";
        if (s.Kind == "folder")
        {
            var t = _cfg.FolderTasks.FirstOrDefault(x => x != null && x.Id == s.TargetId);
            return t == null ? "(已删除)" : t.Name;
        }
        var g = _cfg.Groups.FirstOrDefault(x => x != null && x.Id == s.TargetId);
        return g == null ? "(已删除)" : g.Name;
    }

    /// <summary>「立即执行全部」：手动触发两类所有启用定时的项，来源标「手动」。</summary>
    internal void RunAllSchedulesNow()
    {
        if (_running || _preflighting || _queueRunning) { MessageBox.Show(this, "正在执行中，请稍候。", "提示"); return; }
        var enabled = _cfg.Schedules.Where(s => s != null && s.Enabled).ToList();
        if (enabled.Count == 0)
        {
            MessageBox.Show(this, "还没有勾「启用定时」的项，先去上面勾一个吧。", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        foreach (var s in enabled.OrderBy(x => x.Kind == "folder" ? 0 : 1))
            _runQueue.Enqueue(s);
        PumpRunQueue("手动·");
    }

    /// <summary>v2.9.0：文件夹页「立即执行」——只跑所有启用的文件夹任务，不碰文件规则。</summary>
    internal void RunAllFolderTasksNow()
    {
        if (_running || _preflighting || _queueRunning) { MessageBox.Show(this, "正在执行中，请稍候。", "提示"); return; }

        var usable = _cfg.FolderTasks.Where(t => t != null && t.Enabled && t.Subdirs != null && t.Subdirs.Count > 0 &&
            ((t.DoMove && !string.IsNullOrWhiteSpace(t.MoveTarget)) ||
             (t.DoCopy && !string.IsNullOrWhiteSpace(t.CopyTarget)))).ToList();
        if (usable.Count == 0)
        {
            MessageBox.Show(this,
                "没有可执行的文件夹任务。\n\n检查：\n• 任务是否勾了「启用」\n• 源文件夹和「移到/复制到」是否都填了\n• 是否勾选了子文件夹",
                "没有可执行的任务", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            SetHint("没有可执行的文件夹任务（未启用、没填路径、或没选子文件夹）", true);
            return;
        }

        if (MessageBox.Show(this, "执行文件夹任务？\n\n参与本次：" + usable.Count +
                                  " 条。\n只搬文件夹，不处理文件规则。",
                "确认执行", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        // scoped 只带文件夹任务：Engine 里 Groups 为空 → 规则一条不跑
        var scoped = new AppConfig { Options = _cfg.Options, Auto = _cfg.Auto, FolderTasks = usable };
        RunPreflightThen(() => RunCore("手动·文件夹", scoped), scoped);
    }

    /// <summary>v2.9.0：文件夹卡片「执行本任务」——临时放开开关，只跑这一条文件夹任务。</summary>
    internal void RunOneFolderTask(FolderTask t)
    {
        if (t == null) return;
        if (_running || _preflighting || _queueRunning) { MessageBox.Show(this, "正在执行中，请稍候。", "提示"); return; }

        var tip = t.Enabled
            ? "只执行文件夹任务「" + t.Name + "」？（其他任务不参与）"
            : "文件夹任务「" + t.Name + "」当前是停用状态，仍要单独执行吗？";
        if (MessageBox.Show(this, tip, "确认执行", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        // 2026-12-21：给引擎一份“临时启用”的克隆，不在原对象上来回改 Enabled——
        // 以前 finally 在后台线程开始扫描前就把它还原成 false，停用任务单跑会空跑。
        var runTask = t.Clone();
        runTask.Enabled = true;   // 用户明确点了执行，临时放开任务开关
        var scoped = new AppConfig
        {
            Options = _cfg.Options, Auto = _cfg.Auto,
            FolderTasks = new List<FolderTask> { runTask }
        };
        RunCore("单任务[" + t.Name + "]", scoped);
    }

    // ================= CSV 导入导出 =================

    private void ExportCsv()
    {
        using (var sfd = new SaveFileDialog())
        {
            sfd.Filter = "CSV 文件|*.csv";
            sfd.FileName = "文件自动整理器规则.csv";
            if (sfd.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                CsvRules.ExportToFile(_cfg, sfd.FileName);
                MessageBox.Show(this, "已导出到：\n" + sfd.FileName +
                    "\n\n可用 Excel / WPS / 记事本编辑后再导入。", "导出完成",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "导出失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    private void ImportCsv()
    {
        using (var ofd = new OpenFileDialog())
        {
            ofd.Filter = "CSV 文件|*.csv|所有文件|*.*";
            if (ofd.ShowDialog(this) != DialogResult.OK) return;

            try
            {
                var text = ReadText(ofd.FileName);
                var parsed = CsvRules.Import(text);

                var ask = "导入会用文件里的内容替换当前全部规则。\n当前规则配置已自动留档，可从托盘菜单「恢复上一份规则配置」找回。\n\n"
                          + parsed.note + "\n\n继续导入？";
                if (MessageBox.Show(this, ask, "确认导入", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;

                ConfigStore.BackupCurrent();
        _cfg = parsed.cfg;
        _expandedGroups.Clear();
        _expandedRules.Clear();
        _expandedFolderTasks.Clear();
        Save();
        RenderAll();
                SetupTimer();
                SwitchPage(true);
                Log(LogKind.Info, parsed.note.Replace("\n", " "));
                MessageBox.Show(this, parsed.note, "导入完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "导入失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    /// <summary>读文本：优先 UTF-8（含 BOM），出现乱码则按系统 ANSI（中文 GBK）重读</summary>
    private static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        var s = new UTF8Encoding(false, false).GetString(bytes);
        if (s.IndexOf('\uFFFD') >= 0) return Encoding.Default.GetString(bytes);
        return s;
    }

    /// <summary>
    /// 修复任务栏图标：清 Windows 图标缓存并重启资源管理器。
    /// 只在用户主动点「修复任务栏图标…」时执行。
    /// </summary>
    internal void FixTaskbarIcon()
    {
        int n = IconFix.CountCacheFiles();
        var msg = "任务栏图标显示成系统默认图标时，用这个清一次缓存就能恢复。\r\n\r\n"
                + "会做三步：结束资源管理器 → 删除 " + n + " 个图标/缩略图缓存 → 重新启动资源管理器。\r\n"
                + "过程中任务栏和桌面会消失约 2 秒，属正常现象；不影响任何文件，也不改你的规则。\r\n\r\n"
                + "现在执行吗？";
        if (MessageBox.Show(this, msg, "修复任务栏图标", MessageBoxButtons.YesNo, MessageBoxIcon.Question)
            != DialogResult.Yes) return;

        string detail;
        bool ok = IconFix.TryFix(out detail);
        Log(LogKind.Info, "图标修复：" + detail);

        if (ok)
        {
            ReapplyIcon(true);
            MessageBox.Show(this, "已清理图标缓存。\r\n\r\n" + detail +
                                  "\r\n\r\n如果任务栏按钮还是旧图标，把程序关掉重开一次即可。",
                "修复完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            MessageBox.Show(this, "这次没能清掉缓存。\r\n\r\n" + detail +
                                  "\r\n\r\n可以关掉程序再重开一次，或注销/重启 Windows 后再试。",
                "没能修复", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
