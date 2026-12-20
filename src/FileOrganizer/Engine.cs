using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FileOrganizer;

/// <summary>一条规则的扫描/匹配统计，用来在"什么都没发生"时讲清原因</summary>
public class RuleStat
{
    public string GroupName = "";
    public string RuleName = "";
    public int Scanned;                 // 这条规则扫描到的文件数
    public int Matched;                 // 匹配数
    public string SkipReason = "";      // 非空 = 这条规则根本没参与（附原因）
    public List<string> NearMiss = new();   // 近似候选文件名（含前缀但不在开头）
    public string SuggestPrefix = "";   // 近似候选的共同开头，可直接当前缀用
    public bool SuffixOnlyMismatch;     // 前缀都过、被后缀挡住

    public string Head => "[" + GroupName + " / " + RuleName + "]";
}

/// <summary>一次计划构建的完整结果：要处理的项 + 每条规则为什么没命中</summary>
public class PlanReport
{
    public List<PlanItem> Items = new();
    public List<RuleStat> Stats = new();
    public int ScannedTotal;            // 所有参与规则扫描到的文件总数
    public int ActiveRules;             // 真正参与匹配的规则数
    public int SkippedRules;            // 因未启用/未填路径而跳过的规则数

    public bool IsEmpty => Items.Count == 0;

    /// <summary>给界面用的一句话结论（0 项时必须说明原因，不能只说"完成"）</summary>
    public string Describe()
    {
        if (Items.Count > 0)
        {
            int folders = Items.Count(p => p.Kind == "文件夹");
            int files = Items.Count - folders;
            return "共 " + Items.Count + " 项待处理（文件夹 " + folders + " 个、文件 " + files + " 个）";
        }
        if (ActiveRules == 0) return "没有可执行的规则：检查组/规则是否启用、源文件夹与目标是否都填了";
        if (ScannedTotal == 0) return "源文件夹里没扫到任何文件：确认路径是否正确，或勾选「扫描子文件夹」";
        return "扫到 " + ScannedTotal + " 个文件，但没有一个匹配当前前缀/后缀";
    }
}

public class ExecResult
{
    public int Ok, Skip, Fail;
    public PlanReport Report;
    /// <summary>本次执行的撤销台账（只有真正改过文件才有条目）</summary>
    public UndoRecord Undo;
    public override string ToString() => $"成功 {Ok}，跳过 {Skip}，失败 {Fail}";
}

/// <summary>
/// 执行过滤：定时到点时只跑命中的那一条（Kind + TargetId）。
///   Kind="rule"   → 只跑 Id == TargetId 的文件规则组；
///   Kind="folder" → 只跑 Id == TargetId 的文件夹任务；
///   null          → 全跑（手动执行/旧调用，向后兼容）。
/// 同一时刻两类都命中时，调用方传两次（各写各的日志），先后由调用方保证文件夹在前。
/// </summary>
public class EngineFilter
{
    public string Kind;
    public string TargetId;
    public EngineFilter(string kind, string targetId) { Kind = kind; TargetId = targetId; }
}

/// <summary>
/// 执行引擎：扫描源文件夹 → 按「前缀 + 后缀」匹配 → 复制 / 移动。
/// 只看启用的组和启用的规则；复制先于移动；移动 = 复制 + 校验成功后删源。
/// </summary>
public class Engine
{
    public class Options
    {
        public bool Recursive;
        public bool Contains;
        public string Dup = "rename";
        public bool OverwriteConfirmed;
        /// <summary>覆盖模式下，用户是否确认要为被覆盖的目标文件留一份备份（供撤销还原）</summary>
        public bool BackupOverwritten;
    }

    private readonly AppConfig _cfg;
    private readonly Options _opt;
    private readonly Action<LogKind, string> _log;
    private readonly Action<int, int> _progress;
    private readonly Func<bool> _isCancelled;
    private readonly List<string> _targetDirs = new();   // 目标目录：递归扫描时不得扫进来
    private string _currentUndoId = "";                  // 本次执行的台账 id，覆盖备份按它分目录

    public Engine(AppConfig cfg, Options opt, Action<LogKind, string> log,
                  Action<int, int> progress, Func<bool> isCancelled)
    {
        _cfg = cfg;
        _opt = opt ?? new Options();
        _log = log ?? ((k, m) => { });
        _progress = progress ?? ((i, n) => { });
        _isCancelled = isCancelled ?? (() => false);
        CollectTargets(cfg);
    }

    /// <summary>
    /// 目标目录常常就放在源文件夹下面（例如源 MobileFile、目标 MobileFile\某书\白话对照）。
    /// 勾了「扫描子文件夹」后如果不排除，刚移进去的文件下一轮又会被扫到，越整理越乱。
    /// </summary>
    private void CollectTargets(AppConfig cfg)
    {
        _targetDirs.Clear();
        if (cfg == null) return;
        if (cfg.Groups != null)
        {
            foreach (var g in cfg.Groups)
            {
                if (g?.Rules == null) continue;
                foreach (var r in g.Rules)
                {
                    AddTarget(r?.MoveTarget);
                    AddTarget(r?.CopyTarget);
                }
            }
        }
        // 文件夹任务的目标也要排除：文件规则递归扫描时不能把刚搬进去的内容又扫一遍
        if (cfg.FolderTasks != null)
        {
            foreach (var t in cfg.FolderTasks)
            {
                AddTarget(t?.MoveTarget);
                AddTarget(t?.CopyTarget);
            }
        }
    }

    private void AddTarget(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        var t = Trim(dir);
        if (t.Length == 0) return;
        if (!_targetDirs.Any(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase)))
            _targetDirs.Add(t);
    }

    private static string Trim(string p) => (p ?? "").Trim().TrimEnd('\\', '/');

    private bool IsTargetDir(string dir)
    {
        var d = Trim(dir);
        return _targetDirs.Any(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>枚举源文件夹下的直接子文件夹名（按名称排序），供界面多选勾选</summary>
    internal static List<string> EnumSubdirs(string sourceDir)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir)) return result;
        try
        {
            foreach (var d in Directory.EnumerateDirectories(sourceDir))
            {
                var name = Path.GetFileName(Trim(d));
                if (name.Length > 0 && !result.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)))
                    result.Add(name);
            }
        }
        catch { }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    /// <summary>
    /// 父子包含去重：选中的文件夹若有包含关系，只保留最外层。
    /// 统一按「\」比较（/ 也换成 \），大小写不敏感；如 A 与 A\B 同时选中 → 只留 A。
    /// 返回按原顺序去重后的列表。
    /// </summary>
    internal static List<string> DedupFolderPaths(IEnumerable<string> paths)
    {
        var list = (paths ?? Enumerable.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Trim(p).Replace('/', '\\'))
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var keep = new List<string>();
        foreach (var p in list)
        {
            // 已被某个更外层的目录包含 → 丢掉
            if (keep.Any(k => p.StartsWith(k + "\\", StringComparison.OrdinalIgnoreCase))) continue;
            // 新加入的是更外层 → 剔除已保留的它的子项
            keep.RemoveAll(k => k.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase));
            keep.Add(p);
        }
        return keep;
    }

    /// <summary>
    /// 关键词拆分：一个输入框里可以写多个关键词，用 ; , ， ； | 或换行分隔。
    /// 故意不把空格当分隔符 —— 关键词本身可能含空格（如「【文白对照】 」）。
    /// </summary>
    internal static string[] SplitKeywords(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        return raw.Split(new[] { ';', ',', '，', '；', '|', '｜', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                  .Select(x => x.Trim())
                  .Where(x => x.Length > 0)
                  .Distinct(StringComparer.OrdinalIgnoreCase)
                  .ToArray();
    }

    internal static bool IsAndMode(FileRule r) =>
        string.Equals((r?.PrefixMode ?? "").Trim(), "and", StringComparison.OrdinalIgnoreCase);

    private bool PrefixOk(string fileName, string[] prefixes, bool andMode)
    {
        if (prefixes.Length == 0) return true;
        var low = fileName.ToLowerInvariant();
        bool Hit(string p)
        {
            var k = p.ToLowerInvariant();
            return _opt.Contains ? low.Contains(k) : low.StartsWith(k);
        }
        return andMode ? prefixes.All(Hit) : prefixes.Any(Hit);
    }

    /// <summary>后缀多个时固定「任一命中」：一个文件名只可能有一个扩展名，AND 无意义</summary>
    private bool SuffixOk(string fileName, string[] suffixes)
    {
        if (suffixes.Length == 0) return true;
        var low = fileName.ToLowerInvariant();
        return suffixes.Any(s => low.EndsWith("." + s.TrimStart('.').ToLowerInvariant()));
    }

    /// <summary>日志/提示里展示用：「文白|白话（任一）」</summary>
    private static string Show(string[] keys, bool andMode)
    {
        if (keys.Length == 0) return "不限";
        if (keys.Length == 1) return keys[0];
        return string.Join(andMode ? " + " : " | ", keys) + (andMode ? "（全部）" : "（任一）");
    }

    private List<(string path, string rel)> Scan(string dir, string baseDir = null)
    {
        baseDir ??= dir;
        var list = new List<(string, string)>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
                list.Add((f, RelativeTo(baseDir, f)));
        }
        catch (Exception ex) { _log(LogKind.Error, "读取文件夹失败 " + dir + "：" + ex.Message); }

        if (_opt.Recursive)
        {
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (IsTargetDir(sub))
                    {
                        _log(LogKind.Skip, "扫描子文件夹时跳过目标目录自身：" + sub);
                        continue;
                    }
                    list.AddRange(Scan(sub, baseDir));
                }
            }
            catch (Exception ex) { _log(LogKind.Error, "读取子文件夹失败 " + dir + "：" + ex.Message); }
        }
        return list;
    }

    /// <summary>NET4.8 没有 Path.GetRelativePath，这里自己算（只用于日志显示）</summary>
    private static string RelativeTo(string baseDir, string full)
    {
        var b = baseDir.TrimEnd('\\', '/');
        if (full.Length > b.Length + 1 && full.StartsWith(b, StringComparison.OrdinalIgnoreCase))
        {
            var rest = full.Substring(b.Length).TrimStart('\\', '/');
            if (rest.Length > 0) return rest;
        }
        return Path.GetFileName(full);
    }

    // ================= 计划构建 =================

    public PlanReport BuildPlanReport(string source, bool verbose = false, EngineFilter filter = null)
    {
        var rep = new PlanReport();

        // v3.3.4：界面上文件与文件夹已彻底分开执行——
        // · 规则页「开始」/托盘「立即整理文件」传 EngineFilter("rule", null)：文件夹任务完全不参与；
        // · 文件夹页入口传 scoped（Groups 为空）或 EngineFilter("folder", id)：文件规则完全不参与。
        // 无 filter 时仍保留「先文件夹、后文件」的混合排布，仅供内部自检/兼容，正常界面入口不再触发。
        // rep.Items 里的顺序就是执行顺序。
        bool onlyRules = filter != null && filter.Kind == "rule";
        bool onlyFolders = filter != null && filter.Kind == "folder";
        if (!onlyRules) BuildFolderPlans(rep, source, filter);

        if (onlyFolders) return rep;   // 本次只执行指定的文件夹任务

        if (_cfg?.Groups == null || _cfg.Groups.Count == 0)
        {
            if (_cfg?.FolderTasks == null || _cfg.FolderTasks.Count == 0)
                _log(LogKind.Error, source + " 配置里没有任何规则组");
            return rep;
        }

        for (int gi = 0; gi < _cfg.Groups.Count; gi++)
        {
            var g = _cfg.Groups[gi];
            if (g == null) continue;
            // TargetId 留空 = 不挑组，所有启用组都参与（规则页「开始」走这条）
            if (onlyRules && !string.IsNullOrEmpty(filter.TargetId) &&
                !string.Equals(g.Id, filter.TargetId, StringComparison.OrdinalIgnoreCase)) continue;
            g.Rules ??= new List<FileRule>();

            // 组没启用 = 整组不参与。以前是静默 continue，用户完全不知道为什么"没反应"
            if (!g.Enabled)
            {
                rep.SkippedRules += g.Rules.Count;
                _log(LogKind.Info, $"{source} 组「{g.Name}」未启用，整组 {g.Rules.Count} 条规则跳过");
                foreach (var rr in g.Rules)
                    rep.Stats.Add(new RuleStat
                    {
                        GroupName = g.Name, RuleName = rr?.Name ?? "",
                        SkipReason = "所在组未启用"
                    });
                continue;
            }

            if (g.Rules.Count == 0)
            {
                _log(LogKind.Info, $"{source} 组「{g.Name}」里没有规则");
                continue;
            }

            for (int ri = 0; ri < g.Rules.Count; ri++)
            {
                var r = g.Rules[ri];
                if (r == null) continue;

                var st = new RuleStat { GroupName = g.Name, RuleName = r.Name };
                rep.Stats.Add(st);

                if (!r.Enabled)
                {
                    st.SkipReason = "规则未启用";
                    rep.SkippedRules++;
                    _log(LogKind.Skip, $"{source} {st.Head} 未启用，跳过");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(r.SourceDir))
                {
                    st.SkipReason = "没填源文件夹";
                    rep.SkippedRules++;
                    _log(LogKind.Error, $"{source} {st.Head} 没填源文件夹，整条跳过");
                    continue;
                }
                if (!Directory.Exists(r.SourceDir))
                {
                    st.SkipReason = "源文件夹不存在：" + r.SourceDir;
                    rep.SkippedRules++;
                    _log(LogKind.Error, $"{source} {st.Head} 源文件夹不存在，整条跳过：{r.SourceDir}");
                    continue;
                }

                var doCopy = r.DoCopy && !string.IsNullOrWhiteSpace(r.CopyTarget);
                var doMove = r.DoMove && !string.IsNullOrWhiteSpace(r.MoveTarget);
                if (r.DoCopy && !doCopy) _log(LogKind.Error, $"{source} {st.Head} 勾了复制但没填「复制到」，跳过复制");
                if (r.DoMove && !doMove) _log(LogKind.Error, $"{source} {st.Head} 勾了移动但没填「移到」，跳过移动");
                if (!doCopy && !doMove)
                {
                    st.SkipReason = "没选操作或没填目标文件夹";
                    rep.SkippedRules++;
                    _log(LogKind.Error, $"{source} {st.Head} 没选操作或没填目标文件夹，整条跳过");
                    continue;
                }

                rep.ActiveRules++;
                var prefixes = SplitKeywords(r.Prefix);
                var suffixes = SplitKeywords(r.Suffix);
                bool andMode = IsAndMode(r);
                var probe = prefixes.Length > 0 ? prefixes[0] : "";   // 近似提示用第一个关键词探路

                var files = Scan(r.SourceDir);
                st.Scanned = files.Count;
                rep.ScannedTotal += files.Count;

                int matched = 0, prefixPass = 0;
                var nearMiss = new List<string>();
                foreach (var f in files)
                {
                    var name = Path.GetFileName(f.path);
                    bool pOk = PrefixOk(name, prefixes, andMode);
                    if (pOk) prefixPass++;
                    bool sOk = SuffixOk(name, suffixes);

                    if (!pOk)
                    {
                        // 文件名里含前缀但不在开头 —— 用户最常见的"填少了书名号/编号"场景
                        if (probe.Length > 0 && nearMiss.Count < 5 &&
                            name.IndexOf(probe, StringComparison.OrdinalIgnoreCase) >= 0)
                            nearMiss.Add(name);
                        if (verbose) _log(LogKind.Skip, $"{source} {st.Head} 前缀不匹配：{f.rel}");
                        continue;
                    }
                    if (!sOk)
                    {
                        if (verbose) _log(LogKind.Skip, $"{source} {st.Head} 后缀不匹配：{f.rel}");
                        continue;
                    }

                    matched++;
                    var targetName = Path.Combine(r.SourceDir ?? "", f.rel);
                    if (doCopy)
                        plan_add(rep, new PlanItem
                        {
                            Op = "复制", SourcePath = targetName, Name = name,
                            TargetDir = r.CopyTarget.Trim(), GroupName = g.Name, RuleName = r.Name, Relative = f.rel
                        });
                    if (doMove)
                        plan_add(rep, new PlanItem
                        {
                            Op = "移动", SourcePath = targetName, Name = name,
                            TargetDir = r.MoveTarget.Trim(), GroupName = g.Name, RuleName = r.Name, Relative = f.rel
                        });
                }
                st.Matched = matched;

                if (matched == 0)
                {
                    st.SuffixOnlyMismatch = prefixPass > 0;
                    st.NearMiss = nearMiss.Take(3).ToList();
                    st.SuggestPrefix = CommonPrefix(nearMiss);
                    _log(LogKind.Info, $"{source} {st.Head} 没有匹配到文件（扫描 {st.Scanned} 个；前缀 {Show(prefixes, andMode)}，后缀 {Show(suffixes, false)}）");
                    if (nearMiss.Count > 0)
                    {
                        var sample = string.Join(" | ", nearMiss.Take(2));
                        if (!string.IsNullOrEmpty(st.SuggestPrefix) && st.SuggestPrefix.Length >= probe.Length + 1)
                            _log(LogKind.Info, $"{source} {st.Head} 但目录里有 {nearMiss.Count} 个文件名里含「{probe}」，如：{sample}；" +
                                $"它们的共同开头是「{st.SuggestPrefix}」，把前缀改成它，或勾选「包含匹配」");
                        else
                            _log(LogKind.Info, $"{source} {st.Head} 但目录里有文件名含「{probe}」，如：{sample}；勾选「包含匹配」即可命中");
                    }
                    else if (st.Scanned > 0)
                    {
                        _log(LogKind.Info, $"{source} {st.Head} 目录里 {st.Scanned} 个文件都不含「{probe}」，确认前缀是否写错");
                    }
                }
            }
        }
        return rep;
    }

    /// <summary>
    /// 文件夹任务计划：排在文件规则之前。每条任务独立校验，单条失败不影响其他条。
    /// 只处理勾选的子文件夹；父子包含关系只保留最外层；重名在执行阶段加 _1。
    /// </summary>
    private void BuildFolderPlans(PlanReport rep, string source, EngineFilter filter = null)
    {
        if (_cfg?.FolderTasks == null) return;
        bool onlyFolders = filter != null && filter.Kind == "folder";
        foreach (var t in _cfg.FolderTasks)
        {
            if (t == null) continue;
            if (onlyFolders && !string.IsNullOrEmpty(filter.TargetId) &&
                !string.Equals(t.Id, filter.TargetId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!t.Enabled)
            {
                _log(LogKind.Skip, $"{source} 文件夹任务「{t.Name}」未启用，跳过");
                continue;
            }
            if (string.IsNullOrWhiteSpace(t.SourceDir) || !Directory.Exists(t.SourceDir))
            {
                _log(LogKind.Error, $"{source} 文件夹任务「{t.Name}」源文件夹不存在，整条跳过：{t.SourceDir}");
                continue;
            }

            var selected = DedupFolderPaths(t.Subdirs);
            if (selected.Count == 0)
            {
                _log(LogKind.Error, $"{source} 文件夹任务「{t.Name}」没选子文件夹，整条跳过");
                continue;
            }

            bool doMove = t.DoMove && !string.IsNullOrWhiteSpace(t.MoveTarget);
            bool doCopy = t.DoCopy && !string.IsNullOrWhiteSpace(t.CopyTarget);
            if (t.DoMove && !doMove) _log(LogKind.Error, $"{source} 文件夹任务「{t.Name}」勾了移动但没填「移到」，跳过移动");
            if (t.DoCopy && !doCopy) _log(LogKind.Error, $"{source} 文件夹任务「{t.Name}」勾了复制但没填「复制到」，跳过复制");
            if (!doMove && !doCopy)
            {
                _log(LogKind.Error, $"{source} 文件夹任务「{t.Name}」没选操作或没填目标文件夹，整条跳过");
                continue;
            }

            string srcRoot;
            try { srcRoot = Path.GetFullPath(t.SourceDir).TrimEnd('\\', '/'); } catch { srcRoot = Trim(t.SourceDir); }
            string prefix = srcRoot + Path.DirectorySeparatorChar;
            int added = 0;
            foreach (var name in selected)
            {
                string full;
                try { full = Path.GetFullPath(Path.Combine(srcRoot, name)); }
                catch { full = Path.Combine(srcRoot, name); }

                // 防止手填/导入的路径跳出源文件夹（..、绝对路径等）
                if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    _log(LogKind.Error, $"{source} 文件夹任务「{t.Name}」子文件夹不在源文件夹下，跳过：{name}");
                    continue;
                }
                if (!Directory.Exists(full))
                {
                    _log(LogKind.Error, $"{source} 文件夹任务「{t.Name}」子文件夹已不存在，跳过：{name}");
                    continue;
                }
                // 目标目录自身不能当成要搬的内容（否则刚搬进去的又会被扫进来）
                if (IsTargetDir(full))
                {
                    _log(LogKind.Skip, $"{source} 文件夹任务「{t.Name}」子文件夹是目标目录自身，跳过：{name}");
                    continue;
                }

                var child = Path.GetFileName(full);
                if (doCopy)
                    plan_add(rep, new PlanItem
                    {
                        Kind = "文件夹", Op = "复制", Name = child, SourcePath = full,
                        TargetDir = t.CopyTarget.Trim(), TaskName = t.Name
                    });
                if (doMove)
                    plan_add(rep, new PlanItem
                    {
                        Kind = "文件夹", Op = "移动", Name = child, SourcePath = full,
                        TargetDir = t.MoveTarget.Trim(), TaskName = t.Name
                    });
                added++;
            }
            if (added > 0)
                _log(LogKind.Info, $"{source} 文件夹任务「{t.Name}」计划处理 {added} 个子文件夹" +
                    (doMove ? "（含移动）" : "") + (doCopy ? "（含复制）" : ""));
        }
    }

    private static void plan_add(PlanReport rep, PlanItem p) => rep.Items.Add(p);

    /// <summary>取一组文件名的共同开头（用于建议前缀），最多 24 字符</summary>
    private static string CommonPrefix(List<string> names)
    {
        if (names == null || names.Count == 0) return "";
        var first = names[0];
        int len = first.Length;
        foreach (var n in names.Skip(1))
        {
            int i = 0;
            int max = Math.Min(len, n.Length);
            while (i < max && char.ToLowerInvariant(first[i]) == char.ToLowerInvariant(n[i])) i++;
            len = i;
            if (len == 0) break;
        }
        if (len == 0) return "";
        if (len > 24) len = 24;
        return first.Substring(0, len);
    }

    public List<PlanItem> BuildPlan(string source) => BuildPlanReport(source).Items;

    // ================= 预览 / 执行 =================

    public PlanReport Preview(string source = "手动")
    {
        _log(LogKind.Info, source + " 预览开始（不改动任何文件）");
        var rep = BuildPlanReport(source);

        if (rep.Items.Count == 0)
        {
            _log(LogKind.Info, "预览结果：" + rep.Describe());
            ExplainEmpty(rep, source);
            return rep;
        }
        _log(LogKind.Info, $"共 {rep.Items.Count} 项待处理：");
        foreach (var p in rep.Items)
        {
            var tag = p.Kind == "文件夹"
                ? "[文件夹 / " + p.TaskName + "]"
                : "[" + p.GroupName + " / " + p.RuleName + "]";
            _log(LogKind.Plan, tag + " " + p.Op + " " + p.Name + "  →  " + p.TargetDir);
        }
        return rep;
    }

    /// <summary>
    /// 2026-12-21：列出启用的任务里所有落在诊断沙箱（临时目录）之外的路径。
    /// 诊断/自检进程里只要返回非空，Execute 直接整批拒绝——绝不按真实配置的 D:\... 路径动文件。
    /// </summary>
    private List<string> FindSandboxOutsidePaths()
    {
        var list = new List<string>();
        if (_cfg == null) return list;
        if (_cfg.Groups != null)
        {
            foreach (var g in _cfg.Groups)
            {
                if (g == null || !g.Enabled || g.Rules == null) continue;
                foreach (var r in g.Rules)
                {
                    if (r == null || !r.Enabled) continue;
                    AddIfOutside(list, r.SourceDir);
                    if (r.DoMove) AddIfOutside(list, r.MoveTarget);
                    if (r.DoCopy) AddIfOutside(list, r.CopyTarget);
                }
            }
        }
        if (_cfg.FolderTasks != null)
        {
            foreach (var t in _cfg.FolderTasks)
            {
                if (t == null || !t.Enabled) continue;
                AddIfOutside(list, t.SourceDir);
                if (t.DoMove) AddIfOutside(list, t.MoveTarget);
                if (t.DoCopy) AddIfOutside(list, t.CopyTarget);
            }
        }
        return list;
    }

    private static void AddIfOutside(List<string> list, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!ConfigStore.IsPathInSandbox(path)) list.Add(path);
    }

    public ExecResult Execute(string source = "手动", EngineFilter filter = null)
    {
        var result = new ExecResult();
        result.Undo = new UndoRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Source = source
        };
        _currentUndoId = result.Undo.Id;

        // ★ 2026-12-21：诊断沙箱硬闸门。自检/诊断只在临时目录里干活；配置里只要有一条启用的
        // 任务/规则指向真实磁盘路径（如 D:\...），连扫描都不做，整批拒绝。
        if (ConfigStore.Sandboxed)
        {
            var outside = FindSandboxOutsidePaths();
            if (outside.Count > 0)
            {
                foreach (var s in outside.Take(10))
                    _log(LogKind.Error, "诊断沙箱拒绝：路径不在临时目录内 — " + s);
                _log(LogKind.Error, "诊断沙箱拒绝执行：共 " + outside.Count + " 条沙箱外路径，未做任何改动");
                result.Fail = outside.Count;
                _progress(0, 0);
                return result;
            }
        }

        _log(LogKind.Info, source + " 开始执行（复制先于移动；移动校验成功后才删源）");

        var rep = BuildPlanReport(source, false, filter);
        result.Report = rep;

        if (rep.Items.Count == 0)
        {
            _log(LogKind.Info, "本次未做任何改动：" + rep.Describe());
            ExplainEmpty(rep, source);
            _progress(0, 0);
            return result;
        }
        _progress(0, rep.Items.Count);

        for (int i = 0; i < rep.Items.Count; i++)
        {
            if (_isCancelled()) { _log(LogKind.Info, "已取消，停止在 " + i + "/" + rep.Items.Count); break; }
            var p = rep.Items[i];
            // 日志标注类型（文件夹 / 文件）与来源（source = 手动 / 定时 / 单组…）
            var tag = p.Kind == "文件夹"
                ? "[文件夹 / " + p.TaskName + "] "
                : "[文件]" + (string.IsNullOrEmpty(p.RuleName) ? "" : "[" + p.GroupName + " / " + p.RuleName + "] ");
            try
            {
                var entry = new UndoEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Op = p.Op, Kind = p.Kind, SourcePath = p.SourcePath
                };
                var extra = p.Kind == "文件夹" ? DoFolder(p, entry) : DoOne(p, entry);
                if (extra != null && extra.StartsWith("跳过"))
                {
                    result.Skip++;
                    _log(LogKind.Skip, $"{source} {tag}{p.Op} {p.Name} {extra}");
                }
                else
                {
                    result.Ok++;
                    // 只有真正落盘的路径才进台账；空路径宁可不记，也不能让撤销去猜
                    if (!string.IsNullOrWhiteSpace(entry.DestPath))
                    {
                        entry.Note = extra ?? "";
                        result.Undo.Entries.Add(entry);
                    }
                    _log(LogKind.Ok, $"{source} {tag}{p.Op} {p.Name} → {p.TargetDir}" +
                        (string.IsNullOrEmpty(extra) ? "" : "（" + extra + "）"));
                }
            }
            catch (Exception ex)
            {
                result.Fail++;
                _log(LogKind.Error, $"{source} {tag}{p.Op} {p.Name} 失败：{ex.Message}");
            }
            _progress(i + 1, rep.Items.Count);   // 真实进度：每完成一项推一格
        }
        result.Undo.Ok = result.Ok;
        result.Undo.Skip = result.Skip;
        result.Undo.Fail = result.Fail;
        _log(LogKind.Info, $"{source} 执行完成：{result}（可撤销 {result.Undo.Entries.Count} 项）");
        return result;
    }

    /// <summary>0 项时把每条规则的具体原因再说一遍（日志里，便于回溯）</summary>
    private void ExplainEmpty(PlanReport rep, string source)
    {
        foreach (var st in rep.Stats)
        {
            if (!string.IsNullOrEmpty(st.SkipReason))
                _log(LogKind.Info, $"{source} {st.Head} 未参与：{st.SkipReason}");
            else if (st.Matched == 0)
                _log(LogKind.Info, $"{source} {st.Head} 未命中：扫描 {st.Scanned} 个文件，0 个匹配");
        }
    }

    private string DoOne(PlanItem p, UndoEntry entry)
    {
        // 2026-12-21：第二道闸（纵深防御）——沙箱模式下任何一条落盘动作都必须落在临时目录内
        if (!ConfigStore.IsPathInSandbox(p.SourcePath) || !ConfigStore.IsPathInSandbox(p.TargetDir))
            throw new InvalidOperationException("诊断沙箱拒绝操作临时目录之外的路径");
        var destDir = p.TargetDir.Trim();
        if (!File.Exists(p.SourcePath)) throw new FileNotFoundException("源文件已不存在");

        // 目标就是源文件所在目录：复制到自身会抛异常，移动更是没意义
        try
        {
            var srcDir = Path.GetDirectoryName(p.SourcePath) ?? "";
            if (string.Equals(Path.GetFullPath(srcDir), Path.GetFullPath(destDir), StringComparison.OrdinalIgnoreCase))
                return "跳过（目标就是原目录）";
        }
        catch { }

        if (!Directory.Exists(destDir)) Directory.CreateDirectory(destDir);

        var name = UniqueName(destDir, p.Name);
        if (name == null) return "跳过（目标已有同名文件）";
        var destFile = Path.Combine(destDir, name);

        var overwrite = _opt.Dup == "overwrite" && _opt.OverwriteConfirmed;
        // 覆盖会替换目标处的同名文件：按用户确认结果留备份，供「撤销上次」还原
        if (overwrite && _opt.BackupOverwritten && File.Exists(destFile))
        {
            var backupDir = UndoStore.BackupDir(_currentUndoId);
            Directory.CreateDirectory(backupDir);
            var backupFile = Path.Combine(backupDir, Guid.NewGuid().ToString("N") + "_" + Path.GetFileName(destFile));
            File.Copy(destFile, backupFile, false);
            entry.BackupPath = backupFile;
            entry.BackupTarget = destFile;
            _log(LogKind.Info, "覆盖前已备份原文件：" + destFile);
        }

        File.Copy(p.SourcePath, destFile, overwrite);

        if (p.Op == "移动")
        {
            if (!VerifyCopy(p.SourcePath, destFile)) throw new Exception("复制校验未通过，源文件已保留");
            File.Delete(p.SourcePath);
        }

        entry.DestPath = destFile;
        return name != p.Name ? "改名为 " + name : null;
    }

    private string UniqueName(string dir, string name)
    {
        var full = Path.Combine(dir, name);
        if (_opt.Dup == "skip" && (File.Exists(full) || Directory.Exists(full))) return null;
        if (_opt.Dup == "overwrite" && _opt.OverwriteConfirmed) return name;
        if (!File.Exists(full) && !Directory.Exists(full)) return name;

        var idx = name.LastIndexOf('.');
        var baseName = idx > 0 ? name.Substring(0, idx) : name;
        var ext = idx > 0 ? name.Substring(idx) : "";
        int n = 1;
        while (File.Exists(Path.Combine(dir, $"{baseName}_{n}{ext}")) ||
               Directory.Exists(Path.Combine(dir, $"{baseName}_{n}{ext}"))) n++;
        return $"{baseName}_{n}{ext}";
    }

    private static bool VerifyCopy(string src, string dest)
    {
        try
        {
            var a = new FileInfo(src);
            var b = new FileInfo(dest);
            return a.Exists && b.Exists && a.Length == b.Length;
        }
        catch { return false; }
    }

    // ================= 文件夹整体移动 / 复制 =================

    /// <summary>
    /// 整体搬一个子文件夹：先递归复制到目标并校验（文件数 + 总大小），
    /// 校验通过才删源；删除失败则保留源并标记「已复制，源未删除」，不回滚。
    /// </summary>
    private string DoFolder(PlanItem p, UndoEntry entry)
    {
        // 2026-12-21：第二道闸（纵深防御）——沙箱模式下文件夹搬移/复制同样只许在临时目录内
        if (!ConfigStore.IsPathInSandbox(p.SourcePath) || !ConfigStore.IsPathInSandbox(p.TargetDir))
            throw new InvalidOperationException("诊断沙箱拒绝操作临时目录之外的路径");
        var src = p.SourcePath;
        var destRoot = p.TargetDir.Trim();
        if (!Directory.Exists(src)) return "跳过（源子文件夹已不存在）";

        string destFull;
        try { destFull = Path.GetFullPath(destRoot); } catch { destFull = destRoot; }
        string srcFull;
        try { srcFull = Path.GetFullPath(src).TrimEnd('\\', '/'); } catch { srcFull = Trim(src); }

        // 目标就是源本身、或落在源文件夹内部：整体搬会自我嵌套，直接跳过
        if (string.Equals(srcFull, destFull.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) ||
            destFull.StartsWith(srcFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return "跳过（目标在源文件夹内部）";

        if (!Directory.Exists(destRoot)) Directory.CreateDirectory(destRoot);

        // 文件夹一律加序号，不合并、不覆盖（与文件规则的重名选项无关）
        var name = UniqueFolderName(destRoot, p.Name);
        var dest = Path.Combine(destRoot, name);

        var before = FolderStats(srcFull);
        CopyTree(srcFull, dest, dest);   // 跳过目标目录自身，避免把刚复制进去的又扫进来
        var after = FolderStats(dest);

        if (before.Count != after.Count || before.Bytes != after.Bytes)
            throw new Exception("复制校验未通过（文件数 " + before.Count + "→" + after.Count +
                                "，大小 " + before.Bytes + "→" + after.Bytes + "），源文件夹已保留");

        if (p.Op == "移动")
        {
            try { Directory.Delete(srcFull, true); }
            catch (Exception ex)
            {
                // 删源失败：源还在、目标也在，不回滚，明确标记让用户知道
                entry.DestPath = dest;
                return "已复制，源未删除：" + ex.Message;
            }
        }

        entry.DestPath = dest;
        return name != p.Name ? "改名为 " + name : null;
    }

    /// <summary>目标下同名文件夹自动加 _1、_2…，不合并、不覆盖</summary>
    private static string UniqueFolderName(string dir, string name)
    {
        var full = Path.Combine(dir, name);
        if (!Directory.Exists(full) && !File.Exists(full)) return name;
        int n = 1;
        while (Directory.Exists(Path.Combine(dir, name + "_" + n)) || File.Exists(Path.Combine(dir, name + "_" + n))) n++;
        return name + "_" + n;
    }

    /// <summary>递归复制文件夹；skipDir 是目标根目录，遇到就跳过（防止自我嵌套）</summary>
    private static void CopyTree(string src, string dst, string skipDir)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), false);
        foreach (var d in Directory.EnumerateDirectories(src))
        {
            var full = Path.GetFullPath(d);
            if (skipDir != null && string.Equals(full.TrimEnd('\\', '/'), skipDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(full.TrimEnd('\\', '/'), src.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) continue;
            CopyTree(d, Path.Combine(dst, Path.GetFileName(Trim(d))), skipDir);
        }
    }

    /// <summary>统计文件夹里的文件数和总字节数（用于复制校验）</summary>
    private static (int Count, long Bytes) FolderStats(string dir)
    {
        int count = 0;
        long bytes = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                count++;
                try { bytes += new FileInfo(f).Length; } catch { }
            }
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                var s = FolderStats(d);
                count += s.Count;
                bytes += s.Bytes;
            }
        }
        catch { }
        return (count, bytes);
    }
}
