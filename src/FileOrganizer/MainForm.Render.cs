using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace FileOrganizer;

public partial class MainForm
{
    internal readonly HashSet<string> _expandedGroups = new HashSet<string>();
    internal readonly HashSet<string> _expandedRules = new HashSet<string>();
    internal readonly HashSet<string> _expandedFolderTasks = new HashSet<string>();

    // 卡片索引：就地展开/折叠要能按 Id 找到已经建好的卡片
    internal readonly Dictionary<string, Panel> _groupCards = new Dictionary<string, Panel>();
    internal readonly Dictionary<string, Panel> _ruleCards = new Dictionary<string, Panel>();
    internal readonly Dictionary<string, Panel> _folderCards = new Dictionary<string, Panel>();

    /// <summary>上次构建时的卡片宽度，窗口尺寸变化后靠它判断要不要重建</summary>
    private int _builtWidth = -1;

    private const int GROUP_HEAD = 48;
    private const int RULE_HEAD = 40;
    private const int ROW = 34;
    private const int CARD_GAP = 10;

    private const int FOLDER_HEAD = 40;
    private const int FOLDER_SUB_H = 128;                       // 子文件夹勾选区高度（内部可滚动）
    private const int FOLDER_SUB_ROW = 158;                     // 勾选区 + 下方一行小字
    private const int FOLDER_BODY = 4 * ROW + FOLDER_SUB_ROW + 8;

    // ---------- 定时执行页 ----------
    private const int SCHED_HEAD = 40;
    private const int SCHED_BODY = 132;                         // 展开体：触发方式行 + 参数区
    private const string TAG_SCHED_BODY = "sched-body";         // 展开体整块标记（折叠时摘掉）
    private const string TAG_SCHED_BADGE = "sched-badge";       // 状态徽标（两态都建，只改 Text）
    private const string TAG_SCHED_PARAM = "sched-param-";      // + mode：四种参数区

    // 「执行时刻」控件与右侧提示文字的固定几何。
    // 提示文字必须从 T_FIELD_RIGHT + 间距 起，不能写死数字——写死就会出现
    // 「提示文字压在时间框右端」的情况：WinForms 的透明 Label 会先用父容器底色
    // 刷自己那块矩形，把它下面的兄弟控件（时间框右边框、上下箭头）整块擦白，
    // 看上去就是「框线残缺、少一条边」（v3.2.1 修，见验收日志）。
    private const int T_FIELD_X = 84;                           // 三个参数区的输入控件统一左边界
    private const int T_FIELD_W = 86;
    private const int T_FIELD_RIGHT = T_FIELD_X + T_FIELD_W;    // 170
    private const int T_HINT_X = T_FIELD_RIGHT + 12;            // 182，永远留 12px 空隙

    /// <summary>
    /// 统一勾选框样式：扁平 + 明确边框色。
    /// 3D 视觉样式下未勾选的 CheckBox 左边/上边是浅灰高光(243 灰度)，
    /// 在白色/浅色卡片上几乎看不见，看着像「框线缺了一条边」（用户多次反馈）。
    /// 改成 Flat + BorderColor 后四条边始终同深可见，且勾选态的蓝色勾不变。
    /// 全程序所有 CheckBox 都走这里，保证一致。
    /// </summary>
    private static CheckBox FlatCheck(CheckBox cb)
    {
        cb.FlatStyle = FlatStyle.Flat;
        cb.FlatAppearance.BorderSize = 1;
        cb.FlatAppearance.BorderColor = Color.FromArgb(120, 120, 120);
        cb.FlatAppearance.CheckedBackColor = Color.FromArgb(235, 244, 255);
        cb.FlatAppearance.MouseOverBackColor = Color.FromArgb(240, 246, 255);
        return cb;
    }

    /// <summary>展开态那部分控件的统一标记，折叠时整块摘掉（不许残留）</summary>
    private const string TAG_EXPAND = "expand-body";

    /// <summary>折叠态摘要行的标记：展开时只隐藏不销毁，折叠时刷新文本再显示</summary>
    private const string TAG_SUMMARY = "fold-summary";

    /// <summary>子文件夹勾选面板的标记：刷新枚举时只重建这一块，不动整张卡片</summary>
    private const string TAG_SUBDIRS = "subdirs";

    private bool _subdirSyncing;   // 去重时回写勾选状态，避免事件重入

    private void RenderAll()
    {
        RenderBoard();
        RenderFolderBoard();
        RenderScheduleBoard();
    }

    /// <summary>
    /// 结构性重建（增删组/规则、导入配置、窗口尺寸变化）。展开/折叠**不走这里**，
    /// 走 ToggleGroup / ToggleRule 就地改，避免整块重建带来的残影和焦点丢失。
    /// </summary>
    private void RenderBoard()
    {
        if (_board == null || _board.IsDisposed) return;

        int scroll = Math.Abs(_board.AutoScrollPosition.Y);
        WithRedrawSuspended(() =>
        {
            // AutoScroll 面板滚动时会把子控件的 Top 物理平移成负值。
            // 重建前必须归零，否则"文档绝对坐标"和"屏幕坐标"两套体系混用 → 顶部留大空白、卡片沉底。
            if (scroll > 0) _board.AutoScrollPosition = Point.Empty;

            _board.SuspendLayout();

            var old = _board.Controls.Cast<Control>().ToArray();
            _board.Controls.Clear();
            _groupCards.Clear();
            _ruleCards.Clear();
            foreach (var c in old) c.Dispose();

            int w = CardWidth();
            // v3.0.0：以客户区为准记录构建宽度（隐藏页 Width 在缩放后可能滞后），
            // 必须与 EnsureLayoutWidth 的判断口径一致，否则重建后仍判定"宽度变了"反复重建。
            _builtWidth = Math.Max(ClientSize.Width - SystemInformation.VerticalScrollBarWidth
                                   - CARD_PAD * 2 - 4, 780);
            int y = _board.Padding.Top;

            foreach (var g in _cfg.Groups)
            {
                var card = BuildGroupCard(g, w);
                card.Location = new Point(CARD_PAD, y);
                _board.Controls.Add(card);
                y += card.Height + CARD_GAP;
            }

            var settings = BuildSettingsCard(w);
            settings.Location = new Point(CARD_PAD, y);
            _board.Controls.Add(settings);

            _board.ResumeLayout(true);
            _board.PerformLayout();
            RestoreScroll(scroll);
        });
    }

    /// <summary>恢复纵向滚动位置。设置后必须再布局一次，否则子控件不会跟着平移。</summary>
    private void RestoreScroll(int y) => RestoreScroll(_board, y);

    private void RestoreScroll(Panel board, int y)
    {
        if (board == null || board.IsDisposed || y <= 0) return;
        board.AutoScrollPosition = new Point(0, y);
        board.PerformLayout();
    }

    /// <summary>
    /// 在"滚动归零"的坐标系里执行 act，结束后恢复原滚动位置。
    /// 所有按文档坐标给 Top 赋值的地方都必须包在这里面，否则滚动过之后一定会错位。
    /// </summary>
    private void InScrollNeutral(Action act) => InScrollNeutral(_board, act);

    private void InScrollNeutral(Panel board, Action act)
    {
        int y = board == null || board.IsDisposed ? 0 : Math.Abs(board.AutoScrollPosition.Y);
        if (y > 0) board.AutoScrollPosition = Point.Empty;
        act();
        RestoreScroll(board, y);
    }

    /// <summary>
    /// 渲染期间挂起重绘，布局全部算完再一次性画。
    /// AutoScroll 面板在重建过程中滚动条会"出现/消失"两三次，客户区宽度随之变化，
    /// 中间态被画到屏幕上就是用户看到的"残留"和闪烁。
    /// </summary>
    private void WithRedrawSuspended(Action act) => WithRedrawSuspended(_board, act);

    private void WithRedrawSuspended(Panel board, Action act)
    {
        bool canSuspend = board != null && board.IsHandleCreated && !board.IsDisposed;
        if (!canSuspend) { act(); return; }
        SendMessage(board.Handle, WM_SETREDRAW, IntPtr.Zero, null);
        try
        {
            act();
        }
        finally
        {
            SendMessage(board.Handle, WM_SETREDRAW, (IntPtr)1, null);
            if (!board.IsDisposed)
            {
                board.Invalidate(true);
                board.Update();
            }
        }
    }

    /// <summary>
    /// 统一卡片宽度（与自检、卡片构建共用，避免三处各算一套）。
    /// 用 _board 的**整体宽度**并固定预留滚动条宽度：若按 ClientSize 算，
    /// 滚动条一出现/消失卡片宽度就变，会引发"重建→滚动条变化→再重建"的抖动。
    /// </summary>
    private int CardWidth() => CardWidth(_board);

    private int CardWidth(Panel board)
    {
        int w = (board ?? _board).Width - SystemInformation.VerticalScrollBarWidth - CARD_PAD * 2 - 4;
        return Math.Max(w, 780);
    }

    /// <summary>重排 _board 里所有卡片的纵向位置（就地折叠后下方卡片要跟着上下走）</summary>
    private void FitBoard()
    {
        if (_board == null || _board.IsDisposed) return;
        WithRedrawSuspended(() =>
        {
            InScrollNeutral(() =>
            {
                _board.SuspendLayout();
                int y = _board.Padding.Top;
                foreach (Control c in _board.Controls)
                {
                    c.Top = y;
                    y += c.Height + CARD_GAP;
                }
                _board.ResumeLayout(true);
                _board.PerformLayout();
            });
        });
    }

    /// <summary>文件夹移动页的结构性重建（增删任务、窗口尺寸变化）。就地折叠不走这里。</summary>
    private void RenderFolderBoard()
    {
        if (_folderBoard == null || _folderBoard.IsDisposed) return;

        int scroll = Math.Abs(_folderBoard.AutoScrollPosition.Y);
        WithRedrawSuspended(_folderBoard, () =>
        {
            if (scroll > 0) _folderBoard.AutoScrollPosition = Point.Empty;
            _folderBoard.SuspendLayout();

            var old = _folderBoard.Controls.Cast<Control>().ToArray();
            _folderBoard.Controls.Clear();
            _folderCards.Clear();
            foreach (var c in old) c.Dispose();

            int w = CardWidth(_folderBoard);
            int y = _folderBoard.Padding.Top;
            if (_cfg.FolderTasks != null)
            {
                foreach (var t in _cfg.FolderTasks)
                {
                    if (t == null) continue;
                    var card = BuildFolderTaskCard(t, w);
                    card.Location = new Point(CARD_PAD, y);
                    _folderBoard.Controls.Add(card);
                    y += card.Height + CARD_GAP;
                }
            }

            _folderBoard.ResumeLayout(true);
            _folderBoard.PerformLayout();
            RestoreScroll(_folderBoard, scroll);
        });
    }

    private void FitFolderBoardInner()
    {
        int y = _folderBoard.Padding.Top;
        foreach (Control c in _folderBoard.Controls)
        {
            c.Top = y;
            y += c.Height + CARD_GAP;
        }
        _folderBoard.Invalidate(true);
    }

    /// <summary>出包预览/自检用：把全部组和规则展开</summary>
    internal void ExpandAll()
    {
        _expandedGroups.Clear();
        _expandedRules.Clear();
        foreach (var g in _cfg.Groups)
        {
            _expandedGroups.Add(g.Id);
            foreach (var r in g.Rules) _expandedRules.Add(r.Id);
        }
        _expandedFolderTasks.Clear();
        foreach (var t in _cfg.FolderTasks) _expandedFolderTasks.Add(t.Id);
        RenderBoard();
        RenderFolderBoard();
    }

    /// <summary>出包预览/自检用：把全部定时卡片展开（三种触发方式各一张，便于看图）</summary>
    internal void ExpandAllSchedules()
    {
        _cfg.NormalizeSchedules();
        _expandedSchedules.Clear();
        foreach (var s in _cfg.Schedules) if (s != null) _expandedSchedules.Add(s.Id);
        RenderScheduleBoard();
    }

    /// <summary>折叠全部（自检用）</summary>
    internal void CollapseAll()
    {
        _expandedGroups.Clear();
        _expandedRules.Clear();
        _expandedFolderTasks.Clear();
        RenderBoard();
        RenderFolderBoard();
    }

    /// <summary>
    /// 结构性变化（增删组/规则）延迟到当前点击消息处理完再重建。
    /// 直接在按钮 Click 里重建会把事件源按钮自己 Dispose 掉，容易出异常和残影。
    /// </summary>
    internal void BeginRender()
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(new Action(() => { if (!IsDisposed) RenderAll(); }));
    }

    internal static void Toggle(HashSet<string> set, string id)
    {
        if (!set.Add(id)) set.Remove(id);
    }

    // ================= 就地展开 / 折叠 =================

    internal void ToggleGroup(RuleGroup g)
    {
        Panel card;
        if (!_groupCards.TryGetValue(g.Id, out card) || card == null || card.IsDisposed)
        {
            Toggle(_expandedGroups, g.Id);
            RenderBoard();
            return;
        }

        bool expand = !_expandedGroups.Contains(g.Id);
        if (expand) _expandedGroups.Add(g.Id); else _expandedGroups.Remove(g.Id);

        WithRedrawSuspended(() =>
        {
            InScrollNeutral(() =>
            {
                _board.SuspendLayout();
                card.SuspendLayout();

                if (expand) AddGroupBody(g, card, card.Width);
                else RemoveExpandBody(card, _ruleCards);

                card.Height = GroupCardHeight(g);
                card.ResumeLayout(true);
                _board.ResumeLayout(true);
                _board.PerformLayout();
                FitBoardInner();
            });
        });
    }

    internal void ToggleRule(FileRule r)
    {
        Panel card;
        if (!_ruleCards.TryGetValue(r.Id, out card) || card == null || card.IsDisposed)
        {
            Toggle(_expandedRules, r.Id);
            RenderBoard();
            return;
        }

        bool expand = !_expandedRules.Contains(r.Id);
        if (expand) _expandedRules.Add(r.Id); else _expandedRules.Remove(r.Id);

        WithRedrawSuspended(() =>
        {
            InScrollNeutral(() =>
            {
                _board.SuspendLayout();

                if (expand) AddRuleBody(r, card, card.Width);
                else RemoveExpandBody(card, null);

                // 摘要行：展开时藏起来，折叠时刷新文本再显示
                var sum = card.Controls.Cast<Control>()
                                      .FirstOrDefault(c => (c.Tag as string) == TAG_SUMMARY) as Label;
                if (sum != null)
                {
                    if (!expand) sum.Text = RuleSummary(r);
                    sum.Visible = !expand;
                }

                card.Height = RuleCardHeight(r);

                // 规则卡片变高/变矮后，组卡片、组内层容器、同组其他规则的位置全都要跟着重算，
                // 少改一处就会出现"展开只露出前几行、后面的被裁掉"。
                var g = _cfg.Groups.FirstOrDefault(x => x.Rules.Contains(r));
                if (g != null && _groupCards.TryGetValue(g.Id, out var gc) && gc != null && !gc.IsDisposed)
                {
                    gc.Height = GroupCardHeight(g);
                    LayoutGroupInner(g, gc);
                }

                _board.ResumeLayout(true);
                _board.PerformLayout();
                FitBoardInner();
            });
        });
    }

    /// <summary>FitBoard 的"已在挂起重绘里"版本：只重排位置，不再套一层挂起</summary>
    private void FitBoardInner()
    {
        int y = _board.Padding.Top;
        foreach (Control c in _board.Controls)
        {
            c.Top = y;
            y += c.Height + CARD_GAP;
        }
        _board.Invalidate(true);
    }

    // ================= 文件夹移动任务卡片 =================

    private int FolderTaskCardHeight(FolderTask t)
        => FOLDER_HEAD + (_expandedFolderTasks.Contains(t.Id) ? FOLDER_BODY : 0);

    /// <summary>就地展开/折叠文件夹任务卡片：整块展开体只在切换时摘挂，滚动归零后重排</summary>
    internal void ToggleFolderTask(FolderTask t)
    {
        Panel card;
        if (!_folderCards.TryGetValue(t.Id, out card) || card == null || card.IsDisposed)
        {
            Toggle(_expandedFolderTasks, t.Id);
            RenderFolderBoard();
            return;
        }

        bool expand = !_expandedFolderTasks.Contains(t.Id);
        if (expand) _expandedFolderTasks.Add(t.Id); else _expandedFolderTasks.Remove(t.Id);

        WithRedrawSuspended(_folderBoard, () =>
        {
            InScrollNeutral(_folderBoard, () =>
            {
                _folderBoard.SuspendLayout();
                card.SuspendLayout();

                if (expand) AddFolderTaskBody(t, card, card.Width);
                else RemoveExpandBody(card, null);

                var sum = card.Controls.Cast<Control>()
                              .FirstOrDefault(c => (c.Tag as string) == TAG_SUMMARY) as Label;
                if (sum != null)
                {
                    if (!expand) sum.Text = FolderSummary(t);
                    sum.Visible = !expand;
                }

                card.Height = FolderTaskCardHeight(t);
                card.ResumeLayout(true);
                _folderBoard.ResumeLayout(true);
                _folderBoard.PerformLayout();
                FitFolderBoardInner();
            });
        });
    }

    private Panel BuildFolderTaskCard(FolderTask t, int w)
    {
        int h = FolderTaskCardHeight(t);
        bool expand = _expandedFolderTasks.Contains(t.Id);

        var card = new Panel
        {
            Width = w, Height = h, BorderStyle = BorderStyle.FixedSingle,
            BackColor = t.Enabled ? Color.FromArgb(251, 252, 255) : C_OFF,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        EnableDoubleBuffer(card);
        _folderCards[t.Id] = card;

        var fold = new Button
        {
            Text = expand ? "▾" : "▸", Location = new Point(10, 10), Size = new Size(26, 26),
            FlatStyle = FlatStyle.Flat, BackColor = C_SOFT, ForeColor = C_PRI,
            Font = new Font("Microsoft YaHei UI", 10f), TabStop = false, Cursor = Cursors.Hand
        };
        fold.FlatAppearance.BorderSize = 0;
        fold.Click += (s, e) => ToggleFolderTask(t);

        var name = new TextBox
        {
            Text = t.Name, Location = new Point(42, 9), Width = 130,
            BorderStyle = BorderStyle.FixedSingle
        };
        name.TextChanged += (s, e) => { t.Name = name.Text; SaveSoon(); };

        var cbOn = FlatCheck(new CheckBox
        {
            Text = "启用", Checked = t.Enabled, AutoSize = true, Location = new Point(182, 11)
        });
        cbOn.CheckedChanged += (s, e) =>
        {
            t.Enabled = cbOn.Checked;
            SaveSoon();
            card.BackColor = t.Enabled ? Color.FromArgb(251, 252, 255) : C_OFF;   // 就地改色，不重建
        };

        // v2.9.0：「执行本任务」——只跑这一条文件夹任务（规则页每张卡也有「执行本组」）
        var run = Btn("执行", 54);
        run.ForeColor = C_PRI;
        run.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        run.Location = new Point(w - 126, 9);
        run.Click += (s, e) => RunAfterMenu(() => RunOneFolderTask(t));

        var del = Btn("删除", 54);
        del.ForeColor = C_DANGER;
        del.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        del.Location = new Point(w - 66, 9);
        del.Click += (s, e) => RunAfterMenu(() => DelFolderTask(t));

        card.Controls.Add(fold);
        card.Controls.Add(name);
        card.Controls.Add(cbOn);
        card.Controls.Add(run);
        card.Controls.Add(del);

        // 摘要控件任何状态都创建（v2.6.0 教训），只切 Visible
        // v2.9.0：右侧多了「执行/删除」两个按钮，摘要右边界让到 w-134（run 左边界 w-126 再留 8px）
        var sum = new Label
        {
            Tag = TAG_SUMMARY,
            Text = FolderSummary(t), ForeColor = C_SUB, AutoSize = false,
            Location = new Point(250, 13), Size = new Size(Math.Max(w - 134 - 250, 60), 18),
            AutoEllipsis = true, Visible = !expand,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        card.Controls.Add(sum);
        // v2.9.0：z-order 上让按钮在最前，确保任何宽度下都可见可点（摘要从控件树上层盖住过按钮）
        run.BringToFront();
        del.BringToFront();

        if (expand) AddFolderTaskBody(t, card, w);
        return card;
    }

    private void AddFolderTaskBody(FolderTask t, Panel card, int w)
    {
        int iw = Math.Max(w - 2, 100);   // FixedSingle 边框吃掉左右各 1px
        var inner = new Panel
        {
            Tag = TAG_EXPAND,
            Location = new Point(0, FOLDER_HEAD),
            Width = iw,
            Height = FOLDER_BODY - 2,   // 卡片 FixedSingle 边框上下各 1px，内层不能占满整个卡片高度
            BackColor = card.BackColor,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        EnableDoubleBuffer(inner);

        int y = 4;
        Action<string> W(Action<string> set) => v => { set(v); RefreshFolderSummaryOf(t); };

        AddFolderSourceRow(inner, t, card, iw, ref y, W(v => t.SourceDir = v));

        // 子文件夹多选区（新控件，沿用浅色卡片风格）
        inner.Controls.Add(new Label
        {
            Text = "子文件夹", ForeColor = C_SUB, AutoSize = true, Location = new Point(12, y + 9)
        });
        var list = new Panel
        {
            Tag = TAG_SUBDIRS,
            Location = new Point(90, y), Width = iw - 168, Height = FOLDER_SUB_H,
            BorderStyle = BorderStyle.FixedSingle, BackColor = Color.White, AutoScroll = true,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        var refresh = Btn("刷新", 66);
        refresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        refresh.Location = new Point(iw - 76, y);
        _tip?.SetToolTip(refresh, "重新列出源文件夹下的子文件夹");
        refresh.Click += (s, e) => RunAfterMenu(() => RefreshSubdirs(t, card));
        inner.Controls.Add(list);
        inner.Controls.Add(refresh);
        inner.Controls.Add(new Label
        {
            Text = "可多选；父子包含只留最外层", ForeColor = C_SUB, AutoSize = true,
            Location = new Point(90, y + FOLDER_SUB_H + 4)
        });
        FillSubdirPanel(t, list);
        y += FOLDER_SUB_ROW;

        AddFolderOpsRow(inner, t, iw, ref y);
        AddPathRow(inner, "移到", t.MoveTarget, iw, ref y, W(v => t.MoveTarget = v));
        AddPathRow(inner, "复制到", t.CopyTarget, iw, ref y, W(v => t.CopyTarget = v));

        card.Controls.Add(inner);
        inner.BringToFront();
    }

    /// <summary>源文件夹行：失焦后重新枚举子文件夹（只重建勾选面板，不动整张卡片）</summary>
    private void AddFolderSourceRow(Control parent, FolderTask t, Panel card, int w, ref int y, Action<string> onChanged)
    {
        parent.Controls.Add(new Label
        {
            Text = "源文件夹", ForeColor = C_SUB, AutoSize = true, Location = new Point(12, y + 9)
        });
        var tb = new TextBox
        {
            Text = t.SourceDir, Location = new Point(90, y), Width = w - 174,
            BorderStyle = BorderStyle.FixedSingle, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        SetCue(tb, "可直接粘贴路径");
        tb.TextChanged += (s, e) => { onChanged(tb.Text); SaveSoon(); };
        tb.Leave += (s, e) =>
        {
            PathCheck.PaintAsync(tb, _tip, "源文件夹");
            RunAfterMenu(() => RefreshSubdirs(t, card));
        };
        var btn = Btn("选择", 66);
        btn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btn.Location = new Point(w - 76, y);
        btn.Click += (s, e) =>
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择「源文件夹」";
                dlg.ShowNewFolderButton = true;
                try
                {
                    var cur = tb.Text.Trim();
                    if (cur.Length > 0 && Directory.Exists(cur)) dlg.SelectedPath = cur;
                }
                catch { }
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    tb.Text = dlg.SelectedPath;
                    RunAfterMenu(() => RefreshSubdirs(t, card));
                }
            }
        };
        parent.Controls.Add(tb);
        parent.Controls.Add(btn);
        PathCheck.PaintAsync(tb, _tip, "源文件夹");
        y += ROW;
    }

    private void AddFolderOpsRow(Control parent, FolderTask t, int w, ref int y)
    {
        parent.Controls.Add(new Label
        {
            Text = "操作", ForeColor = C_SUB, AutoSize = true, Location = new Point(12, y + 9)
        });
        var cbMove = FlatCheck(new CheckBox { Text = "移动", Checked = t.DoMove, Location = new Point(90, y + 5), AutoSize = true });
        cbMove.CheckedChanged += (s, e) => { t.DoMove = cbMove.Checked; SaveSoon(); RefreshFolderSummaryOf(t); };
        var cbCopy = FlatCheck(new CheckBox { Text = "复制", Checked = t.DoCopy, Location = new Point(170, y + 5), AutoSize = true });
        cbCopy.CheckedChanged += (s, e) => { t.DoCopy = cbCopy.Checked; SaveSoon(); RefreshFolderSummaryOf(t); };
        parent.Controls.Add(cbMove);
        parent.Controls.Add(cbCopy);
        parent.Controls.Add(new Label
        {
            Text = "两个都勾可以各走一个目标", ForeColor = C_SUB, AutoSize = true,
            Location = new Point(250, y + 9)
        });
        y += ROW;
    }

    /// <summary>把枚举出的子文件夹填进勾选面板；勾选状态从任务对象持久化</summary>
    private void FillSubdirPanel(FolderTask t, Panel list)
    {
        list.SuspendLayout();
        var old = list.Controls.Cast<Control>().ToArray();
        list.Controls.Clear();
        foreach (var c in old) c.Dispose();

        _subdirSyncing = true;
        try
        {
            var subs = Engine.EnumSubdirs(t.SourceDir);
            if (subs.Count == 0)
            {
                list.Controls.Add(new Label
                {
                    Text = "源文件夹下没有子文件夹", ForeColor = C_SUB, AutoSize = true,
                    Location = new Point(8, 8)
                });
            }
            else
            {
                for (int i = 0; i < subs.Count; i++)
                {
                    var cb = FlatCheck(new CheckBox
                    {
                        Text = subs[i],
                        Checked = t.Subdirs.Any(x => string.Equals(x, subs[i], StringComparison.OrdinalIgnoreCase)),
                        Location = new Point(8, 6 + i * 24), AutoSize = true
                    });
                    cb.CheckedChanged += (s, e) =>
                    {
                        if (_subdirSyncing) return;
                        var self = (CheckBox)s;
                        if (self.Checked)
                        {
                            if (!t.Subdirs.Any(x => string.Equals(x, self.Text, StringComparison.OrdinalIgnoreCase)))
                                t.Subdirs.Add(self.Text);
                        }
                        else
                        {
                            var hit = t.Subdirs.FirstOrDefault(x => string.Equals(x, self.Text, StringComparison.OrdinalIgnoreCase));
                            if (hit != null) t.Subdirs.Remove(hit);
                        }
                        SaveSoon();
                        RefreshFolderSummaryOf(t);

                        // 父子包含去重：只保留最外层，并同步勾选框
                        var dedup = Engine.DedupFolderPaths(t.Subdirs);
                        if (!dedup.SequenceEqual(t.Subdirs, StringComparer.OrdinalIgnoreCase))
                        {
                            t.Subdirs = dedup;
                            SetHint("已去掉被包含的文件夹，只保留最外层");
                            _subdirSyncing = true;
                            try
                            {
                                foreach (Control cc in list.Controls)
                                {
                                    var cbox = cc as CheckBox;
                                    if (cbox != null)
                                        cbox.Checked = dedup.Any(x => string.Equals(x, cbox.Text, StringComparison.OrdinalIgnoreCase));
                                }
                            }
                            finally { _subdirSyncing = false; }
                        }
                    };
                    list.Controls.Add(cb);
                }
            }
        }
        finally { _subdirSyncing = false; }
        list.ResumeLayout(true);
    }

    internal void RefreshSubdirs(FolderTask t, Panel card)
    {
        if (card == null || card.IsDisposed) return;
        var inner = card.Controls.Cast<Control>()
                        .FirstOrDefault(c => (c.Tag as string) == TAG_EXPAND);
        if (inner == null) return;
        var list = inner.Controls.Cast<Control>()
                       .FirstOrDefault(c => (c.Tag as string) == TAG_SUBDIRS) as Panel;
        if (list != null && !list.IsDisposed) FillSubdirPanel(t, list);
    }

    private void RefreshFolderSummaryOf(FolderTask t)
    {
        Panel card;
        if (!_folderCards.TryGetValue(t.Id, out card) || card == null || card.IsDisposed) return;
        var sum = card.Controls.Cast<Control>()
                      .FirstOrDefault(c => (c.Tag as string) == TAG_SUMMARY) as Label;
        if (sum != null) sum.Text = FolderSummary(t);
    }

    internal static string FolderSummary(FolderTask t)
    {
        int n = t.Subdirs == null ? 0 : t.Subdirs.Count;
        var op = t.DoMove && t.DoCopy ? "移动 + 复制" : t.DoMove ? "移动" : t.DoCopy ? "复制" : "未选操作";
        var src = string.IsNullOrWhiteSpace(t.SourceDir) ? "未选源文件夹" : t.SourceDir;
        return "已选 " + n + " 个子文件夹 · " + op + " · " + src;
    }

    /// <summary>摘掉展开态那一整块（连同内部子控件一起 Dispose），并清掉相关索引</summary>
    private static void RemoveExpandBody(Panel card, Dictionary<string, Panel> ruleIndex)
    {
        var bodies = card.Controls.Cast<Control>()
                          .Where(c => (c.Tag as string) == TAG_EXPAND).ToArray();
        foreach (var b in bodies)
        {
            if (ruleIndex != null)
            {
                foreach (var rc in b.Controls.Cast<Control>())
                {
                    var key = ruleIndex.Where(kv => ReferenceEquals(kv.Value, rc)).Select(kv => kv.Key).ToArray();
                    foreach (var k in key) ruleIndex.Remove(k);
                }
            }
            card.Controls.Remove(b);
            b.Dispose();
        }
    }

    // ================= 组卡片 =================

    private int GroupCardHeight(RuleGroup g)
    {
        if (!_expandedGroups.Contains(g.Id)) return GROUP_HEAD;
        int h = GROUP_HEAD;
        if (g.Rules == null || g.Rules.Count == 0) return h + 40;
        foreach (var r in g.Rules) h += RuleCardHeight(r) + 8;
        return h + 4;
    }

    private Panel BuildGroupCard(RuleGroup g, int w)
    {
        int h = GroupCardHeight(g);
        bool expand = _expandedGroups.Contains(g.Id);

        var card = new Panel
        {
            Width = w, Height = h, BorderStyle = BorderStyle.FixedSingle,
            BackColor = g.Enabled ? Color.FromArgb(251, 252, 255) : C_OFF,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        EnableDoubleBuffer(card);
        _groupCards[g.Id] = card;

        var fold = new Button
        {
            Text = expand ? "▾" : "▸", Location = new Point(10, 10), Size = new Size(28, 28),
            FlatStyle = FlatStyle.Flat, BackColor = C_SOFT, ForeColor = C_PRI,
            Font = new Font("Microsoft YaHei UI", 11f), TabStop = false, Cursor = Cursors.Hand
        };
        fold.FlatAppearance.BorderSize = 0;
        fold.Click += (s, e) => ToggleGroup(g);

        // 组也有先后：上移/下移整组，避免只能靠“删了重建”来调顺序
        var gUp = new Button
        {
            Text = "↑", Location = new Point(42, 13), Size = new Size(22, 24),
            FlatStyle = FlatStyle.Flat, BackColor = C_SOFT, ForeColor = C_SUB,
            Font = new Font("Microsoft YaHei UI", 10f), TabStop = false, Cursor = Cursors.Hand
        };
        gUp.FlatAppearance.BorderSize = 0;
        gUp.Click += (s, e) => RunAfterMenu(() => MoveGroup(g, -1));

        var gDown = new Button
        {
            Text = "↓", Location = new Point(66, 13), Size = new Size(22, 24),
            FlatStyle = FlatStyle.Flat, BackColor = C_SOFT, ForeColor = C_SUB,
            Font = new Font("Microsoft YaHei UI", 10f), TabStop = false, Cursor = Cursors.Hand
        };
        gDown.FlatAppearance.BorderSize = 0;
        gDown.Click += (s, e) => RunAfterMenu(() => MoveGroup(g, 1));

        _tip?.SetToolTip(gUp, "整个组上移");
        _tip?.SetToolTip(gDown, "整个组下移");

        var name = new TextBox
        {
            Text = g.Name, Location = new Point(92, 12), Width = 110,
            BorderStyle = BorderStyle.FixedSingle
        };
        name.TextChanged += (s, e) => { g.Name = name.Text; SaveSoon(); };

        var cbOn = FlatCheck(new CheckBox
        {
            Text = "启用", Checked = g.Enabled, AutoSize = true, Location = new Point(212, 15)
        });
        cbOn.CheckedChanged += (s, e) =>
        {
            g.Enabled = cbOn.Checked;
            SaveSoon();
            card.BackColor = g.Enabled ? Color.FromArgb(251, 252, 255) : C_OFF;   // 就地改色，不重建
        };

        var cnt = new Label
        {
            Text = g.Rules.Count + " 条规则", ForeColor = C_SUB, AutoSize = true, Location = new Point(268, 16)
        };

        var add = Btn("＋规则", 72);
        add.ForeColor = C_PRI;
        add.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        add.Location = new Point(w - 242, 10);
        add.Click += (s, e) => RunAfterMenu(() => AddRule(g));

        var run = Btn("执行本组", 84);
        run.ForeColor = C_PRI;
        run.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        run.Location = new Point(w - 162, 10);
        run.Click += (s, e) => RunGroup(g);

        var del = Btn("删组", 56);
        del.ForeColor = C_DANGER;
        del.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        del.Location = new Point(w - 70, 10);
        del.Click += (s, e) => RunAfterMenu(() => DelGroup(g));

        card.Controls.Add(fold);
        card.Controls.Add(gUp);
        card.Controls.Add(gDown);
        card.Controls.Add(name);
        card.Controls.Add(cbOn);
        card.Controls.Add(cnt);
        card.Controls.Add(add);
        card.Controls.Add(run);
        card.Controls.Add(del);

        if (expand) AddGroupBody(g, card, w);
        return card;
    }

    /// <summary>把"展开态内容"整块塞进一个内层 Panel，折叠时一次性摘掉</summary>
    private void AddGroupBody(RuleGroup g, Panel card, int w)
    {
        var inner = new Panel
        {
            Tag = TAG_EXPAND,
            Location = new Point(14, GROUP_HEAD),
            Width = w - 28,
            BackColor = card.BackColor,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        EnableDoubleBuffer(inner);

        if (g.Rules == null || g.Rules.Count == 0)
        {
            inner.Controls.Add(new Label
            {
                Text = "这个组还没有规则，点右上角「＋规则」添加。",
                ForeColor = C_SUB, AutoSize = true, Location = new Point(6, 10)
            });
        }
        else
        {
            foreach (var r in g.Rules)
                inner.Controls.Add(BuildRuleCard(r, w - 28));
        }

        card.Controls.Add(inner);
        LayoutGroupInner(g, card);   // 高度与各规则位置统一由这一处算，避免两套逻辑对不上
        inner.BringToFront();
    }

    /// <summary>
    /// 组内层容器的高度 + 组内所有规则卡片的纵向位置，统一在这里算。
    /// 规则卡片就地展开/折叠后必须调它，否则容器不跟着长高，后面的字段会被裁掉。
    /// </summary>
    private void LayoutGroupInner(RuleGroup g, Panel groupCard)
    {
        var inner = groupCard.Controls.Cast<Control>()
                             .FirstOrDefault(c => (c.Tag as string) == TAG_EXPAND);
        if (inner == null) return;

        inner.Height = Math.Max(GroupCardHeight(g) - GROUP_HEAD - 4, 40);

        int y = 0;
        foreach (var r in g.Rules)
        {
            Panel rc;
            if (!_ruleCards.TryGetValue(r.Id, out rc) || rc == null || rc.IsDisposed) continue;
            if (!ReferenceEquals(rc.Parent, inner)) continue;
            rc.Top = y;
            y += rc.Height + 8;
        }
    }

    // ================= 规则卡片 =================

    internal int RuleCardHeight(FileRule r)
    {
        // 展开体本身 6*ROW+4，卡片留 2px 余量；两者必须同步改（自检会卡住）
        return RULE_HEAD + (_expandedRules.Contains(r.Id) ? 6 * ROW + 6 : 0);
    }

    private Panel BuildRuleCard(FileRule r, int w)
    {
        int h = RuleCardHeight(r);
        bool expand = _expandedRules.Contains(r.Id);

        var card = new Panel
        {
            Width = w, Height = h, BorderStyle = BorderStyle.FixedSingle,
            BackColor = r.Enabled ? Color.White : C_OFF,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        EnableDoubleBuffer(card);
        _ruleCards[r.Id] = card;

        var fold = new Button
        {
            Text = expand ? "▾" : "▸", Location = new Point(8, 8), Size = new Size(26, 26),
            FlatStyle = FlatStyle.Flat, BackColor = C_SOFT, ForeColor = C_PRI,
            Font = new Font("Microsoft YaHei UI", 10f), TabStop = false, Cursor = Cursors.Hand
        };
        fold.FlatAppearance.BorderSize = 0;
        fold.Click += (s, e) => ToggleRule(r);

        var name = new TextBox
        {
            Text = r.Name, Location = new Point(40, 9), Width = 130,
            BorderStyle = BorderStyle.FixedSingle
        };
        name.TextChanged += (s, e) => { r.Name = name.Text; SaveSoon(); };

        var cbOn = FlatCheck(new CheckBox
        {
            Text = "启用", Checked = r.Enabled, AutoSize = true, Location = new Point(180, 11)
        });
        cbOn.CheckedChanged += (s, e) =>
        {
            r.Enabled = cbOn.Checked;
            SaveSoon();
            card.BackColor = r.Enabled ? Color.White : C_OFF;   // 就地改色，不重建
        };

        card.Controls.Add(fold);
        card.Controls.Add(name);
        card.Controls.Add(cbOn);

        var del = Btn("删除", 54);
        del.ForeColor = C_DANGER;
        del.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        del.Location = new Point(w - 66, 9);
        del.Click += (s, e) => RunAfterMenu(() => DelRule(r));

        var dup = Btn("复制", 54);
        dup.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        dup.Location = new Point(w - 126, 9);
        // 复制到其他组从「移到」菜单里搬到这里：点「复制」= 本组副本或跨组复制，绝不会误触成移动
        dup.Click += (s, e) => ShowCopyMenu(dup, r);

        var move = Btn("移到", 54);
        move.ForeColor = C_PRI;
        move.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        move.Location = new Point(w - 186, 9);
        move.Click += (s, e) => ShowMoveMenu(move, r);

        card.Controls.Add(move);
        card.Controls.Add(dup);
        card.Controls.Add(del);

        // 摘要控件**任何状态下都要创建**（展开时只是 Visible=false）。
        // 以前只在折叠态创建，导致：新建规则默认是展开态 → 没有摘要控件 →
        // 之后一折叠，ToggleRule 里找不到它就什么都不做 → 摘要永远不出现，
        // 看起来就是"新建后规则预览没了"。这类"某个状态才建控件"的写法不许再出现。
        var sum = new Label
        {
            Tag = TAG_SUMMARY,
            Text = RuleSummary(r), ForeColor = C_SUB, AutoSize = false,
            Location = new Point(232, 13), Size = new Size(Math.Max(w - 428, 40), 18),
            AutoEllipsis = true, Visible = !expand,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        card.Controls.Add(sum);

        if (expand) AddRuleBody(r, card, w);
        return card;
    }

    /// <summary>规则展开体：6 行字段整块放进内层 Panel</summary>
    private void AddRuleBody(FileRule r, Panel card, int w)
    {
        // FixedSingle 边框吃掉左右各 1px，内层容器不能直接用卡片外宽，否则右边越界
        int iw = Math.Max(w - 2, 100);
        var inner = new Panel
        {
            Tag = TAG_EXPAND,
            Location = new Point(0, RULE_HEAD),
            Width = iw,
            Height = 6 * ROW + 4,
            BackColor = card.BackColor,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        EnableDoubleBuffer(inner);

        int y = 4;
        // 就地折叠后摘要不会重建，字段一改就得同步刷新，否则折叠回去看到的是旧内容
        Action<string> W(Action<string> set) => v => { set(v); RefreshSummaryOf(r); };
        AddPathRow(inner, "源文件夹", r.SourceDir, iw, ref y, W(v => r.SourceDir = v));
        AddPrefixRow(inner, r, iw, ref y);
        AddTextRow(inner, "后缀", r.Suffix, "多个用 ; 分隔，如 docx;pdf", iw, ref y, W(v => r.Suffix = v));
        AddOpsRow(inner, r, iw, ref y);
        AddPathRow(inner, "移到", r.MoveTarget, iw, ref y, W(v => r.MoveTarget = v));
        AddPathRow(inner, "复制到", r.CopyTarget, iw, ref y, W(v => r.CopyTarget = v));

        card.Controls.Add(inner);
        inner.BringToFront();
    }

    /// <summary>路径行：短标签 + 可粘贴输入框 + 选择按钮（互不重叠）</summary>
    private void AddPathRow(Control parent, string label, string value, int w, ref int y, Action<string> onChanged)
    {
        parent.Controls.Add(new Label
        {
            Text = label, ForeColor = C_SUB, AutoSize = true, Location = new Point(12, y + 9)
        });

        var tb = new TextBox
        {
            Text = value, Location = new Point(90, y), Width = w - 174,
            BorderStyle = BorderStyle.FixedSingle, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        SetCue(tb, "可直接粘贴路径");
        tb.TextChanged += (s, e) => { onChanged(tb.Text); SaveSoon(); };
        // 离开输入框时检查路径（本地/网络/WebDAV），结果用底色 + 悬停提示显示，不占布局
        tb.Leave += (s, e) => PathCheck.PaintAsync(tb, _tip, label);

        var btn = Btn("选择", 66);
        btn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btn.Location = new Point(w - 76, y);
        btn.Click += (s, e) =>
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择「" + label + "」文件夹";
                dlg.ShowNewFolderButton = true;
                try
                {
                    var cur = tb.Text.Trim();
                    if (cur.Length > 0 && Directory.Exists(cur)) dlg.SelectedPath = cur;
                }
                catch { }
                if (dlg.ShowDialog(this) == DialogResult.OK) tb.Text = dlg.SelectedPath;
            }
        };

        parent.Controls.Add(tb);
        parent.Controls.Add(btn);
        PathCheck.PaintAsync(tb, _tip, label);   // 建好先染一次，已有路径直接能看出通不通
        y += ROW;
    }

    /// <summary>
    /// 前缀行：输入框可填多个关键词（; , | 分隔），右边下拉决定「任意一个(OR) / 全部满足(AND)」。
    /// 后缀不放下拉：一个文件名只可能有一个扩展名，多个后缀天然是"任一命中"。
    /// </summary>
    private void AddPrefixRow(Control parent, FileRule r, int w, ref int y)
    {
        parent.Controls.Add(new Label
        {
            Text = "前缀", ForeColor = C_SUB, AutoSize = true, Location = new Point(12, y + 9)
        });

        var tb = new TextBox
        {
            Text = r.Prefix, Location = new Point(90, y), Width = w - 202,
            BorderStyle = BorderStyle.FixedSingle,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        SetCue(tb, "多个用 ; 分隔，如 文白;白话");
        tb.TextChanged += (s, e) => { r.Prefix = tb.Text; SaveSoon(); RefreshSummaryOf(r); };

        var cmb = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(w - 98, y), Width = 94,
            Font = new Font("Microsoft YaHei UI", 9.5f),
            Anchor = AnchorStyles.Top | AnchorStyles.Right
        };
        cmb.Items.AddRange(new object[] { "任意一个", "全部满足" });
        cmb.SelectedIndex = Engine.IsAndMode(r) ? 1 : 0;
        cmb.SelectedIndexChanged += (s, e) =>
        {
            r.PrefixMode = cmb.SelectedIndex == 1 ? "and" : "or";
            SaveSoon();
            RefreshSummaryOf(r);
        };

        parent.Controls.Add(tb);
        parent.Controls.Add(cmb);
        y += ROW;
    }

    /// <summary>文本行：短标签 + 输入框（整行宽，无按钮）</summary>
    private void AddTextRow(Control parent, string label, string value, string placeholder, int w, ref int y, Action<string> onChanged)
    {
        parent.Controls.Add(new Label
        {
            Text = label, ForeColor = C_SUB, AutoSize = true, Location = new Point(12, y + 9)
        });

        var tb = new TextBox
        {
            Text = value, Location = new Point(90, y), Width = w - 102,
            BorderStyle = BorderStyle.FixedSingle, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        SetCue(tb, placeholder);
        tb.TextChanged += (s, e) => { onChanged(tb.Text); SaveSoon(); };

        parent.Controls.Add(tb);
        y += ROW;
    }

    /// <summary>操作行：移动 / 复制两个勾选（可同时选，目标可不同）</summary>
    private void AddOpsRow(Control parent, FileRule r, int w, ref int y)
    {
        parent.Controls.Add(new Label
        {
            Text = "操作", ForeColor = C_SUB, AutoSize = true, Location = new Point(12, y + 9)
        });

        var cbMove = FlatCheck(new CheckBox { Text = "移动", Checked = r.DoMove, Location = new Point(90, y + 5), AutoSize = true });
        cbMove.CheckedChanged += (s, e) => { r.DoMove = cbMove.Checked; SaveSoon(); RefreshSummaryOf(r); };

        var cbCopy = FlatCheck(new CheckBox { Text = "复制", Checked = r.DoCopy, Location = new Point(170, y + 5), AutoSize = true });
        cbCopy.CheckedChanged += (s, e) => { r.DoCopy = cbCopy.Checked; SaveSoon(); RefreshSummaryOf(r); };

        parent.Controls.Add(cbMove);
        parent.Controls.Add(cbCopy);
        parent.Controls.Add(new Label
        {
            Text = "两个都勾可以各走一个目标", ForeColor = C_SUB, AutoSize = true,
            Location = new Point(250, y + 9)
        });
        y += ROW;
    }

    /// <summary>改字段时同步刷新折叠态摘要（就地折叠不会重建，摘要必须手动更新）</summary>
    private void RefreshSummaryOf(FileRule r)
    {
        Panel card;
        if (!_ruleCards.TryGetValue(r.Id, out card) || card == null || card.IsDisposed) return;
        var sum = card.Controls.Cast<Control>()
                              .FirstOrDefault(c => (c.Tag as string) == TAG_SUMMARY) as Label;
        if (sum != null) sum.Text = RuleSummary(r);
    }

    internal static string RuleSummary(FileRule r)
    {
        var op = r.DoMove && r.DoCopy ? "移动 + 复制" : r.DoMove ? "移动" : r.DoCopy ? "复制" : "未选操作";
        var src = string.IsNullOrWhiteSpace(r.SourceDir) ? "未选源文件夹" : r.SourceDir;
        var pre = string.IsNullOrWhiteSpace(r.Prefix)
            ? "不限前缀"
            : r.Prefix.Trim() + (Engine.IsAndMode(r) ? "（全部）" : "");
        var suf = string.IsNullOrWhiteSpace(r.Suffix) ? "不限后缀" : r.Suffix.Trim();
        return pre + " · " + suf + " · " + op + " · " + src;
    }

    // ================= 选项与执行卡片 =================

    internal Panel BuildSettingsCard(int w)
    {
        // v2.8.0：删掉整行定时控件、删掉「预览」按钮，卡片由 196 变矮一截
        var card = NewCard(144, w);   // 三行：选项 / 执行按钮 / 结论（删定时行后重排，结论不与按钮重叠）
        card.Controls.Add(CardTitle("选项与执行"));

        // --- 第1行：扫描/匹配/重名/撤销上次（撤销的是文件操作，不是配置） ---
        var cbRec = FlatCheck(new CheckBox
        {
            Text = "扫描子文件夹", Checked = _cfg.Options.Recursive, AutoSize = true, Location = new Point(16, 44)
        });
        cbRec.CheckedChanged += (s, e) => { _cfg.Options.Recursive = cbRec.Checked; SaveSoon(); };

        var cbContain = FlatCheck(new CheckBox
        {
            Text = "包含匹配", Checked = _cfg.Options.Contains, AutoSize = true, Location = new Point(156, 44)
        });
        cbContain.CheckedChanged += (s, e) => { _cfg.Options.Contains = cbContain.Checked; SaveSoon(); };

        var lblDup = new Label { Text = "重名时", ForeColor = C_SUB, AutoSize = true, Location = new Point(272, 47) };

        var cmbDup = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(336, 41), Width = 110,
            Font = new Font("Microsoft YaHei UI", 9.5f)
        };
        cmbDup.Items.AddRange(new object[] { "自动改名", "跳过", "覆盖" });
        cmbDup.SelectedIndex = _cfg.Options.Dup == "skip" ? 1 : _cfg.Options.Dup == "overwrite" ? 2 : 0;
        cmbDup.SelectedIndexChanged += (s, e) =>
        {
            if (cmbDup.SelectedIndex == 2)
            {
                if (MessageBox.Show(this, "覆盖会替换目标处的同名文件，确定允许覆盖？\n\n" +
                        "强烈建议：覆盖前备份被替换的文件，这样以后点「撤销上次」能还原。",
                        "二次确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                {
                    cmbDup.SelectedIndex = _cfg.Options.Dup == "skip" ? 1 : 0;
                    return;
                }
                // v3.3.5：授权写进配置，重启后仍然生效（以前只写内存字段，重启就静默改名）
                // 用户选择"覆盖"时明确问一句是否留备份；不备份则撤销时无法还原被覆盖的文件
                _cfg.Options.BackupOverwritten = MessageBox.Show(this,
                    "覆盖前是否为被替换的文件留一份备份？\n\n" +
                    "留备份（推荐）：撤销时能把原文件还原回去。\n" +
                    "不留：被覆盖的文件无法找回。",
                    "覆盖备份", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button1) == DialogResult.Yes;
            }
            _cfg.Options.Dup = cmbDup.SelectedIndex == 1 ? "skip" : cmbDup.SelectedIndex == 2 ? "overwrite" : "rename";
            // 只有当前选的是「覆盖」才算已授权；切回改名/跳过（含取消二次确认后的回退）立即清掉
            _cfg.Options.OverwriteConfirmed = cmbDup.SelectedIndex == 2;
            SaveSoon();
        };

        var bRestore = Btn("撤销上次", 84);
        bRestore.Location = new Point(470, 40);
        bRestore.Click += (s, e) => UndoLast();
        bRestore.ForeColor = C_SUB;   // 兜底：虽是回退入口，也不是主操作，别抢「开始」的视觉

        card.Controls.Add(cbRec);
        card.Controls.Add(cbContain);
        card.Controls.Add(lblDup);
        card.Controls.Add(cmbDup);
        card.Controls.Add(bRestore);

        // --- 第2行：执行（删掉原来的「预览」按钮，其余按钮左移补空位） ---
        var bStart = new Button
        {
            Text = "开始", FlatStyle = FlatStyle.Flat, BackColor = C_PRI, ForeColor = Color.White,
            Size = new Size(88, 28), Location = new Point(16, 86),
            Font = new Font("Microsoft YaHei UI", 9f), UseVisualStyleBackColor = false, Cursor = Cursors.Hand
        };
        bStart.FlatAppearance.BorderSize = 0;
        bStart.Click += (s, e) => DoStart();

        var bCancel = Btn("取消", 64);
        bCancel.Location = new Point(112, 86);
        bCancel.Click += (s, e) => CancelRun();

        // 路径连通性检查：本地盘 / 映射的网络盘（含 WebDAV 挂载）/ UNC 统一查存在性和可写性
        var bCheck = Btn("检查路径", 84);
        bCheck.Location = new Point(184, 86);
        _tip?.SetToolTip(bCheck, "检查所有启用规则里填的路径：是否存在、能不能写、是本地还是网络盘");
        bCheck.Click += (s, e) => CheckAllPaths();

        // 进度条与标签只创建一次：重建卡片时复用同一个实例，
        // 否则执行中途一次重建就会把进度条换掉，看起来像"进度条不动"。
        if (_bar == null || _bar.IsDisposed)
        {
            _bar = new ProgressBar
            {
                Style = ProgressBarStyle.Continuous, Minimum = 0, Maximum = 100, Value = 0
            };
        }
        _bar.Location = new Point(280, 92);
        _bar.Size = new Size(Math.Max(w - 430, 120), 18);
        _bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        if (_lblProgress == null || _lblProgress.IsDisposed)
        {
            _lblProgress = new Label
            {
                Text = "就绪", ForeColor = C_SUB, AutoSize = false,
                TextAlign = ContentAlignment.MiddleLeft
            };
        }
        _lblProgress.Size = new Size(128, 20);
        _lblProgress.Location = new Point(w - 140, 91);
        _lblProgress.Anchor = AnchorStyles.Top | AnchorStyles.Right;

        // --- 第3行：结论（0 项时要在这里说人话） ---
        if (_lblHint == null || _lblHint.IsDisposed)
        {
            _lblHint = new Label
            {
                Text = "移动 = 复制校验成功后删除源文件；定时执行请到「定时执行」页设置。",
                ForeColor = C_SUB, AutoSize = false, AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
        }
        _lblHint.Location = new Point(16, 118);   // 执行按钮行 y=86 高 28 → 底 114，结论下移到 118 避免重叠
        _lblHint.Size = new Size(Math.Max(w - 32, 200), 20);
        _lblHint.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _lblHint.ForeColor = C_SUB;

        card.Controls.Add(bStart);
        card.Controls.Add(bCancel);
        card.Controls.Add(bCheck);
        card.Controls.Add(_bar);
        card.Controls.Add(_lblProgress);
        card.Controls.Add(_lblHint);

        return card;
    }

    // ================= 定时执行页 =================

    private int ScheduleCardHeight(GroupSchedule s)
        => SCHED_HEAD + (_expandedSchedules.Contains(s.Id) ? SCHED_BODY : 0);

    /// <summary>
    /// 定时页结构性重建：分「文件规则组」「文件夹移动 / 复制」两类，各列定时卡片。
    /// 两类卡片样式完全一致；名字只读，随源页面改名/删除同步（靠 NormalizeSchedules 清孤儿/补缺）。
    /// </summary>
    internal void RenderScheduleBoard()
    {
        if (_schedBoard == null || _schedBoard.IsDisposed) return;

        // 先规整：清掉指向已删组/任务的孤儿，给新组/任务补默认计划
        _cfg.NormalizeSchedules();

        int scroll = Math.Abs(_schedBoard.AutoScrollPosition.Y);
        WithRedrawSuspended(_schedBoard, () =>
        {
            if (scroll > 0) _schedBoard.AutoScrollPosition = Point.Empty;
            _schedBoard.SuspendLayout();

            var old = _schedBoard.Controls.Cast<Control>().ToArray();
            _schedBoard.Controls.Clear();
            _schedCards.Clear();
            foreach (var c in old) c.Dispose();

            int w = CardWidth(_schedBoard);
            int y = _schedBoard.Padding.Top;

            // ---- 第一类：文件规则组 ----
            var ruleScheds = _cfg.Schedules.Where(s => s != null && s.Kind == "rule").ToList();
            AddScheduleCategory(_schedBoard, w, ref y, "文件规则组", ruleScheds.Count, "按「整理规则」页的组同步");
            foreach (var s in ruleScheds)
            {
                var g = _cfg.Groups.FirstOrDefault(x => x != null && x.Id == s.TargetId);
                if (g == null) continue;
                var card = BuildScheduleCard(s, g.Name, w);
                card.Location = new Point(CARD_PAD, y);
                _schedBoard.Controls.Add(card);
                y += card.Height + CARD_GAP;
            }

            // ---- 第二类：文件夹移动 / 复制 ----
            var folderScheds = _cfg.Schedules.Where(s => s != null && s.Kind == "folder").ToList();
            AddScheduleCategory(_schedBoard, w, ref y, "文件夹移动 / 复制", folderScheds.Count, "按「文件夹移动」页的任务同步");
            foreach (var s in folderScheds)
            {
                var t = _cfg.FolderTasks.FirstOrDefault(x => x != null && x.Id == s.TargetId);
                if (t == null) continue;
                var card = BuildScheduleCard(s, t.Name, w);
                card.Location = new Point(CARD_PAD, y);
                _schedBoard.Controls.Add(card);
                y += card.Height + CARD_GAP;
            }

            // ---- 底部：立即执行全部 / 全部保存 / 统计 ----
            AddScheduleFooter(_schedBoard, w, ref y);

            _schedBoard.ResumeLayout(true);
            _schedBoard.PerformLayout();
            RestoreScroll(_schedBoard, scroll);
        });
    }

    private void AddScheduleCategory(Panel board, int w, ref int y, string title, int count, string tip)
    {
        if (y > board.Padding.Top) y += 8;
        var bar = new Panel { Location = new Point(CARD_PAD, y), Width = w, Height = 28, BackColor = C_BG };
        var stripe = new Panel
        {
            Location = new Point(0, 7), Size = new Size(4, 15), BackColor = C_PRI
        };
        bar.Controls.Add(stripe);
        bar.Controls.Add(new Label
        {
            Text = title, Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(15, 23, 42), AutoSize = true, Location = new Point(12, 4)
        });
        bar.Controls.Add(new Label
        {
            Text = count + " 组", ForeColor = C_SUB, AutoSize = true, Location = new Point(20 + title.Length * 15, 7)
        });
        bar.Controls.Add(new Label
        {
            Text = tip, ForeColor = C_SUB, AutoSize = true,
            Location = new Point(36 + title.Length * 15, 7), Anchor = AnchorStyles.Top | AnchorStyles.Left
        });
        board.Controls.Add(bar);
        y += 34;
    }

    private Panel BuildScheduleCard(GroupSchedule s, string name, int w)
    {
        int h = ScheduleCardHeight(s);
        bool expand = _expandedSchedules.Contains(s.Id);
        // 启用/停用两种卡片底色；名称框要跟卡片同色，否则浅蓝卡片上会凸出一块白底（v3.2.0 修）
        var cardBg = s.Enabled ? Color.FromArgb(248, 251, 255) : C_OFF;

        var card = new Panel
        {
            Width = w, Height = h, BorderStyle = BorderStyle.FixedSingle,
            BackColor = cardBg,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        EnableDoubleBuffer(card);
        _schedCards[s.Id] = card;

        // 折叠箭头
        var fold = new Button
        {
            Text = expand ? "▾" : "▸", Location = new Point(10, 7), Size = new Size(26, 26),
            FlatStyle = FlatStyle.Flat, BackColor = C_SOFT, ForeColor = C_PRI,
            Font = new Font("Microsoft YaHei UI", 10f), TabStop = false, Cursor = Cursors.Hand
        };
        fold.FlatAppearance.BorderSize = 0;
        fold.Click += (s2, e) => ToggleSchedule(s);
        card.Controls.Add(fold);

        // 名称（只读，取对应的组名 / 任务名；底色与卡片一致，不做成"白框输入框"）
        var nameBox = new TextBox
        {
            Text = name, Location = new Point(42, 8), Width = 170, ReadOnly = true,
            BorderStyle = BorderStyle.None, BackColor = cardBg,
            Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold)
        };
        card.Controls.Add(nameBox);

        // 启用定时
        var cbOn = FlatCheck(new CheckBox
        {
            Text = "启用定时", Checked = s.Enabled, AutoSize = true, Location = new Point(222, 11)
        });
        cbOn.CheckedChanged += (s2, e) =>
        {
            s.Enabled = cbOn.Checked;
            SaveSoon();
            var bg = s.Enabled ? Color.FromArgb(248, 251, 255) : C_OFF;
            card.BackColor = bg;
            nameBox.BackColor = bg;      // 名称框跟着卡片走，避免留一块旧底色
            RefreshScheduleBadge(s);
        };
        card.Controls.Add(cbOn);

        // 状态徽标（两态都建，只改 Text）
        var badge = new Label
        {
            Tag = TAG_SCHED_BADGE, Text = Scheduler.BadgeText(s, DateTime.Now),
            ForeColor = BadgeColor(s),
            AutoSize = false, Size = new Size(Math.Max(w - 380, 80), 22),
            Location = new Point(320, 10), TextAlign = ContentAlignment.MiddleLeft,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        card.Controls.Add(badge);

        if (expand) AddScheduleBody(s, card, w);
        return card;
    }

    private void AddScheduleBody(GroupSchedule s, Panel card, int w)
    {
        int iw = Math.Max(w - 2, 100);
        var inner = new Panel
        {
            Tag = TAG_EXPAND,   // 复用通用展开体标记，折叠时 RemoveExpandBody 一次性摘掉
            Location = new Point(0, SCHED_HEAD),
            Width = iw, Height = SCHED_BODY - 2,
            BackColor = card.BackColor,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        EnableDoubleBuffer(inner);

        // --- 触发方式：三个单选（某日已取消，老配置的 date 仍由 Scheduler 兼容） ---
        inner.Controls.Add(new Label
        {
            Text = "触发方式", ForeColor = C_SUB, AutoSize = true, Location = new Point(12, 12)
        });
        var modes = new[]
        {
            new { Key = "week", Text = "每周", X = 90 },
            new { Key = "monthday", Text = "每月", X = 168 },
            new { Key = "daily", Text = "每天", X = 246 }
        };
        // 老配置里 Mode=date 的计划已在 NormalizeSchedules 统一转成 daily，这里只渲染三种。
        var radios = new List<RadioButton>();
        foreach (var m in modes)
        {
            var rb = new RadioButton
            {
                Text = m.Text, Checked = s.Mode == m.Key, AutoSize = true,
                Location = new Point(m.X, 9), Tag = m.Key
            };
            rb.CheckedChanged += (s2, e) =>
            {
                if (!rb.Checked) return;
                s.Mode = m.Key;
                SaveSoon();
                ShowScheduleParam(inner, m.Key);
                RefreshScheduleBadge(s);
            };
            radios.Add(rb);
            inner.Controls.Add(rb);
        }

        // --- 三种参数区（全部建，切换只改 Visible）---
        BuildWeekParam(inner, s, iw);
        BuildMonthParam(inner, s, iw);
        BuildDailyParam(inner, s, iw);
        ShowScheduleParam(inner, s.Mode);

        card.Controls.Add(inner);
        inner.BringToFront();
    }

    private void ShowScheduleParam(Panel inner, string mode)
    {
        foreach (Control c in inner.Controls)
        {
            var tag = c.Tag as string;
            if (tag != null && tag.StartsWith(TAG_SCHED_PARAM))
                c.Visible = tag == TAG_SCHED_PARAM + mode;
        }
    }

    private Panel MakeParamPanel(Panel inner, string mode, int iw)
    {
        var p = new Panel
        {
            Tag = TAG_SCHED_PARAM + mode, Location = new Point(12, 40),
            Width = iw - 24, Height = 82, BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        inner.Controls.Add(p);
        return p;
    }

    private static TimeSpan FirstTimeOf(string times)
    {
        var list = Scheduler.ParseTimes(times);
        return list.Count > 0 ? list[0] : new TimeSpan(8, 30, 0);
    }

    private void BuildWeekParam(Panel inner, GroupSchedule s, int iw)
    {
        var p = MakeParamPanel(inner, "week", iw);
        p.Controls.Add(new Label { Text = "每周", ForeColor = C_SUB, AutoSize = true, Location = new Point(12, 13) });
        var selected = Scheduler.ParseInts(s.Weekdays);
        string[] names = { "一", "二", "三", "四", "五", "六", "日" };
        var boxes = new List<CheckBox>();
        for (int i = 0; i < 7; i++)
        {
            int dow = i + 1;
            var cb = FlatCheck(new CheckBox
            {
                // 3D 视觉样式下未勾选框的左边/上边是浅灰高光(243)，白底上几乎看不见，
                // 看着像"缺了一条边"。改为扁平 + 明确边框色，四条边始终同深可见。
                Text = names[i], Checked = selected.Contains(dow), AutoSize = true,
                Location = new Point(72 + i * 38, 10)   // 38 而不是 34：给方框与字之间留气，别挤成一排竖线
            });
            cb.CheckedChanged += (s2, e) =>
            {
                s.Weekdays = string.Join(",", boxes.Where(b => b.Checked)
                    .Select(b => b.Tag.ToString()));
                SaveSoon(); RefreshScheduleBadge(s);
            };
            cb.Tag = dow.ToString();
            boxes.Add(cb);
            p.Controls.Add(cb);
        }

        var tm = MakeTimePicker(s, new Point(T_FIELD_X, 44));
        tm.ValueChanged += (s2, e) => { s.Times = tm.Value.ToString("HH:mm"); SaveSoon(); RefreshScheduleBadge(s); };
        p.Controls.Add(new Label { Text = "执行时刻", ForeColor = C_SUB, AutoSize = true, Location = new Point(12, 49) });
        p.Controls.Add(tm);
        p.Controls.Add(new Label { Text = "可多选周几，到点各跑一次", ForeColor = C_SUB, AutoSize = true, Location = new Point(T_HINT_X, 49) });
        tm.BringToFront();   // 输入控件永远画在最上层，透明 Label 擦不到它的边框
    }

    private void BuildMonthParam(Panel inner, GroupSchedule s, int iw)
    {
        var p = MakeParamPanel(inner, "monthday", iw);
        var tb = new TextBox { Text = s.MonthDays, Location = new Point(T_FIELD_X, 8), Width = 190, BorderStyle = BorderStyle.FixedSingle };
        SetCue(tb, "1, 15");
        tb.TextChanged += (s2, e) => { s.MonthDays = tb.Text; SaveSoon(); RefreshScheduleBadge(s); };
        p.Controls.Add(new Label { Text = "每月", ForeColor = C_SUB, AutoSize = true, Location = new Point(12, 13) });
        p.Controls.Add(tb);
        p.Controls.Add(new Label { Text = "填 1–31，多个用逗号分隔", ForeColor = C_SUB, AutoSize = true, Location = new Point(T_FIELD_X + 190 + 12, 13) });

        var tm = MakeTimePicker(s, new Point(T_FIELD_X, 44));
        tm.ValueChanged += (s2, e) => { s.Times = tm.Value.ToString("HH:mm"); SaveSoon(); RefreshScheduleBadge(s); };
        p.Controls.Add(new Label { Text = "执行时刻", ForeColor = C_SUB, AutoSize = true, Location = new Point(12, 49) });
        p.Controls.Add(tm);
        tb.BringToFront();
        tm.BringToFront();
    }

    /// <summary>
    /// 统一的执行时刻选择器：24 小时制 HH:mm。
    /// 不能用 Format=Time——它跟随系统短时间格式，中文系统常是 H:mm:ss，
    /// 界面上就成了「8:37:00」（带秒、小时不补零），和徽标里的 08:37 对不上。
    /// </summary>
    private DateTimePicker MakeTimePicker(GroupSchedule s, Point at) => new DateTimePicker
    {
        Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm",
        ShowUpDown = true, Location = at, Width = T_FIELD_W,
        Value = DateTime.Today.Add(FirstTimeOf(s.Times))
    };

    private void BuildDailyParam(Panel inner, GroupSchedule s, int iw)
    {
        var p = MakeParamPanel(inner, "daily", iw);
        var tb = new TextBox { Text = s.Times, Location = new Point(T_FIELD_X, 13), Width = 236, BorderStyle = BorderStyle.FixedSingle };
        SetCue(tb, "08:30; 20:00");
        tb.TextChanged += (s2, e) => { s.Times = tb.Text; SaveSoon(); RefreshScheduleBadge(s); };
        p.Controls.Add(new Label { Text = "每天时刻", ForeColor = C_SUB, AutoSize = true, Location = new Point(12, 18) });
        p.Controls.Add(tb);
        p.Controls.Add(new Label { Text = "多个用 ; 分隔", ForeColor = C_SUB, AutoSize = true, Location = new Point(T_FIELD_X + 236 + 12, 18) });
        p.Controls.Add(new Label
        {
            Text = "小提示：以上时刻都只在程序打开（含托盘）时有效。",
            ForeColor = C_SUB, AutoSize = true, Location = new Point(12, 52)
        });
        tb.BringToFront();
    }

    private void AddScheduleFooter(Panel board, int w, ref int y)
    {
        y += 6;
        var bar = new Panel
        {
            Location = new Point(CARD_PAD, y), Width = w, Height = 48,
            BackColor = C_BG, BorderStyle = BorderStyle.None
        };
        var run = new Button
        {
            Text = "立即执行全部", FlatStyle = FlatStyle.Flat, BackColor = C_PRI, ForeColor = Color.White,
            Size = new Size(112, 30), Location = new Point(0, 8), Cursor = Cursors.Hand
        };
        run.FlatAppearance.BorderSize = 0;
        run.Click += (s, e) => RunAllSchedulesNow();
        bar.Controls.Add(run);

        var save = Btn("全部保存", 88);
        save.Location = new Point(120, 8);
        save.Click += (s, e) => { Save(); SetHint("已保存全部定时设置"); };
        bar.Controls.Add(save);

        int nRule = _cfg.Schedules.Count(s => s != null && s.Kind == "rule");
        int nFolder = _cfg.Schedules.Count(s => s != null && s.Kind == "folder");
        int nOn = _cfg.Schedules.Count(s => s != null && s.Enabled);
        var stat = new Label
        {
            Text = $"共 {nRule + nFolder} 组（文件 {nRule} · 文件夹 {nFolder}）· {nOn} 组已启用定时 · 修改后自动保存",
            ForeColor = C_SUB, AutoSize = true, Location = new Point(216, 15),
            Anchor = AnchorStyles.Top | AnchorStyles.Left
        };
        bar.Controls.Add(stat);
        board.Controls.Add(bar);
        y += 54;
    }

    /// <summary>就地展开/折叠定时卡片：整块展开体只在切换时摘挂，滚动归零后重排</summary>
    internal void ToggleSchedule(GroupSchedule s)
    {
        Panel card;
        if (!_schedCards.TryGetValue(s.Id, out card) || card == null || card.IsDisposed)
        {
            Toggle(_expandedSchedules, s.Id);
            RenderScheduleBoard();
            return;
        }

        bool expand = !_expandedSchedules.Contains(s.Id);
        if (expand) _expandedSchedules.Add(s.Id); else _expandedSchedules.Remove(s.Id);

        WithRedrawSuspended(_schedBoard, () =>
        {
            InScrollNeutral(_schedBoard, () =>
            {
                _schedBoard.SuspendLayout();
                card.SuspendLayout();

                if (expand) AddScheduleBody(s, card, card.Width);
                else RemoveExpandBody(card, null);

                card.Height = ScheduleCardHeight(s);
                card.ResumeLayout(true);
                _schedBoard.ResumeLayout(true);
                _schedBoard.PerformLayout();
                FitScheduleBoardInner();
            });
        });
    }

    private void FitScheduleBoardInner()
    {
        int y = _schedBoard.Padding.Top;
        foreach (Control c in _schedBoard.Controls)
        {
            c.Top = y;
            y += c.Height + CARD_GAP;
        }
        _schedBoard.Invalidate(true);
    }

    /// <summary>
    /// 徽标颜色：未启用=灰；启用且能算出下次=绿；勾了启用但参数没填全=红（不能用绿色，
    /// 否则和"未启用"文字叠在一起会让人以为已经生效）。
    /// </summary>
    private static Color BadgeColor(GroupSchedule s)
    {
        if (s == null || !s.Enabled) return C_SUB;
        return Scheduler.NeedsAttention(s, DateTime.Now) ? C_DANGER : Color.FromArgb(22, 163, 74);
    }

    /// <summary>刷新某条计划的状态徽标（字段改动/重算下次时刻后调用）</summary>
    internal void RefreshScheduleBadge(GroupSchedule s)
    {
        if (s == null) return;
        Panel card;
        if (!_schedCards.TryGetValue(s.Id, out card) || card == null || card.IsDisposed) return;
        var badge = card.Controls.Cast<Control>()
                        .FirstOrDefault(c => (c.Tag as string) == TAG_SCHED_BADGE) as Label;
        if (badge == null) return;
        badge.Text = Scheduler.BadgeText(s, DateTime.Now);
        badge.ForeColor = BadgeColor(s);
    }

    /// <summary>刷新所有定时卡片徽标（定时器 tick 后调用一次）</summary>
    internal void RefreshAllScheduleBadges()
    {
        foreach (var s in _cfg.Schedules) RefreshScheduleBadge(s);
    }
}
