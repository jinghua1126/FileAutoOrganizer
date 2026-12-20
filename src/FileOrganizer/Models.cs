using System;
using System.Collections.Generic;
using System.Linq;

namespace FileOrganizer;

/// <summary>
/// 一条文件规则。前缀、后缀都支持多个关键词（用 ; , | 分隔）：
/// 前缀多个时按 PrefixMode 组合（or = 任一命中，and = 全部命中）；
/// 后缀多个时固定「任一命中」（一个文件名只有一个扩展名，and 没有意义）。
/// </summary>
public class FileRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";   // 空则由 Normalize/AddRule 补「规则 N」
    public bool Enabled { get; set; } = true;
    public string SourceDir { get; set; } = "";
    public string Prefix { get; set; } = "";       // 多个用 ; , | 分隔，如 文白;白话
    public string PrefixMode { get; set; } = "or"; // or = 任意一个，and = 全部满足
    public string Suffix { get; set; } = "";       // 多个用 ; , | 分隔，如 docx;pdf
    public bool DoMove { get; set; } = false;
    public bool DoCopy { get; set; } = true;
    public string MoveTarget { get; set; } = "";
    public string CopyTarget { get; set; } = "";

    public FileRule Clone() => new()
    {
        Name = Name, Enabled = Enabled, SourceDir = SourceDir,
        Prefix = Prefix, PrefixMode = PrefixMode, Suffix = Suffix,
        DoMove = DoMove, DoCopy = DoCopy, MoveTarget = MoveTarget, CopyTarget = CopyTarget
    };
}

/// <summary>
/// 一条文件夹整体任务：把源文件夹下选中的子文件夹（连同全部内容）整体搬走。
/// 与文件规则并列、互不干扰；子文件夹从 SourceDir 枚举得到，勾选结果存在 Subdirs 里。
/// </summary>
public class FolderTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";   // 空则由 Normalize 补「文件夹任务 N」
    public bool Enabled { get; set; } = true;
    public string SourceDir { get; set; } = "";
    public List<string> Subdirs { get; set; } = new();   // 勾选的子文件夹名（持久化）
    public bool DoMove { get; set; } = false;
    public bool DoCopy { get; set; } = true;
    public string MoveTarget { get; set; } = "";
    public string CopyTarget { get; set; } = "";

    public FolderTask Clone() => new()
    {
        Name = Name, Enabled = Enabled, SourceDir = SourceDir,
        Subdirs = new List<string>(Subdirs ?? new List<string>()),
        DoMove = DoMove, DoCopy = DoCopy, MoveTarget = MoveTarget, CopyTarget = CopyTarget
    };
}

/// <summary>规则组：可单独启用、可重命名、可折叠</summary>
public class RuleGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";   // 空则由 Normalize/AddGroup 补「组 N」
    public bool Enabled { get; set; } = true;
    public List<FileRule> Rules { get; set; } = new();

    public RuleGroup Clone()
    {
        var g = new RuleGroup { Name = Name, Enabled = Enabled };
        g.Rules = Rules.Select(r => r.Clone()).ToList();
        return g;
    }
}

/// <summary>全局选项</summary>
public class AppOptions
{
    public bool Recursive { get; set; } = false;   // 扫描子文件夹
    public bool Contains { get; set; } = true;     // 包含匹配（默认勾选）
    public string Dup { get; set; } = "rename";    // rename / skip / overwrite
    public bool BackupOverwritten { get; set; } = true;   // 覆盖模式：是否备份被替换文件（供撤销还原）
    // v3.3.5：覆盖授权随配置持久化。默认 true 是为了兼容老配置——老版本只存了 Dup="overwrite"，
    // 没存这个字段，但用户当时已经做过二次确认，升级后必须继续真覆盖，不能悄悄退化成改名。
    // 切回「自动改名/跳过」时由界面置 false。
    public bool OverwriteConfirmed { get; set; } = true;
}

/// <summary>定时执行（旧的全局定时配置：字段保留兼容老配置，界面已移除，不再使用）</summary>
public class AutoConfig
{
    public bool Enabled { get; set; } = false;
    public string Mode { get; set; } = "interval";   // interval / daily
    public int Value { get; set; } = 30;
    public string Unit { get; set; } = "minute";     // minute / hour
    public string Time { get; set; } = "08:30";
}

/// <summary>
/// 一条「按组/任务独立定时」的计划。用 Kind + TargetId 关联到两类对象：
///   Kind="rule"   → TargetId 指向 RuleGroup.Id
///   Kind="folder" → TargetId 指向 FolderTask.Id
/// Mode: date / week / monthday / daily。
/// NextText 仅界面显示用，可不落盘（每次启动由 Scheduler 重算）。
/// </summary>
public class GroupSchedule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "rule";       // rule / folder
    public string TargetId { get; set; } = "";
    public bool Enabled { get; set; } = false;       // 默认不启用定时
    public string Mode { get; set; } = "daily";      // date / week / monthday / daily
    public string Date { get; set; } = "";           // yyyy-MM-dd（date 模式）
    public bool Yearly { get; set; } = false;        // 每年重复（date 模式）
    public string Weekdays { get; set; } = "";       // 选中的周几，如 "1,3,5"（0 或 7 均表示周日，统一按 7 存）
    public string MonthDays { get; set; } = "";      // "1,15"（monthday 模式）
    public string Times { get; set; } = "08:30";     // "08:30;20:00"
    public string NextText { get; set; } = "";       // 界面显示用，可不落盘

    public GroupSchedule Clone() => new()
    {
        Kind = Kind, TargetId = TargetId, Enabled = Enabled, Mode = Mode,
        Date = Date, Yearly = Yearly, Weekdays = Weekdays, MonthDays = MonthDays,
        Times = Times, NextText = NextText
    };
}

/// <summary>完整配置（持久化到 JSON）</summary>
public class AppConfig
{
    public List<RuleGroup> Groups { get; set; } = new();
    public List<FolderTask> FolderTasks { get; set; } = new();   // 文件夹整体任务（与文件规则并列）
    public AppOptions Options { get; set; } = new();
    public AutoConfig Auto { get; set; } = new();                // 保留兼容老配置，不再使用
    public List<GroupSchedule> Schedules { get; set; } = new();  // 按组/任务独立定时

    public static AppConfig Fresh()
    {
        var c = new AppConfig();
        c.Groups.Add(new RuleGroup { Name = "默认组", Rules = new List<FileRule> { new FileRule { Name = "规则 1" } } });
        return c;
    }

    public AppConfig Clone()
    {
        var c = new AppConfig { Options = Options, Auto = Auto };
        c.Groups = Groups.Select(g => g.Clone()).ToList();
        c.FolderTasks = FolderTasks.Select(t => t.Clone()).ToList();
        c.Schedules = Schedules.Select(s => s.Clone()).ToList();
        return c;
    }

    /// <summary>补全缺失字段：空 Id / 空名字 / 空规则列表（导入、读取旧配置后都要过一遍）</summary>
    public AppConfig Normalize()
    {
        Groups ??= new List<RuleGroup>();
        if (Groups.Count == 0) Groups.Add(new RuleGroup { Name = "默认组" });

        for (int i = 0; i < Groups.Count; i++)
        {
            var g = Groups[i];
            if (string.IsNullOrEmpty(g.Id)) g.Id = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(g.Name)) g.Name = "组 " + (i + 1);
            g.Rules ??= new List<FileRule>();
            for (int j = 0; j < g.Rules.Count; j++)
            {
                var r = g.Rules[j];
                if (string.IsNullOrEmpty(r.Id)) r.Id = Guid.NewGuid().ToString("N");
                if (string.IsNullOrWhiteSpace(r.Name)) r.Name = "规则 " + (j + 1);
                r.SourceDir ??= ""; r.Prefix ??= ""; r.Suffix ??= "";
                if (string.IsNullOrEmpty(r.PrefixMode)) r.PrefixMode = "or";   // 老配置没有这个字段
                r.MoveTarget ??= ""; r.CopyTarget ??= "";
            }
        }
        FolderTasks ??= new List<FolderTask>();
        for (int i = 0; i < FolderTasks.Count; i++)
        {
            var t = FolderTasks[i];
            if (t == null) { FolderTasks[i] = t = new FolderTask(); }
            if (string.IsNullOrEmpty(t.Id)) t.Id = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(t.Name)) t.Name = "文件夹任务 " + (i + 1);
            t.Subdirs ??= new List<string>();
            t.SourceDir ??= ""; t.MoveTarget ??= ""; t.CopyTarget ??= "";
        }
        Options ??= new AppOptions();
        Auto ??= new AutoConfig();
        NormalizeSchedules();
        return this;
    }

    /// <summary>
    /// 定时计划规整：
    ///  - 老配置无 Schedules 字段 → 视为空列表，全部默认不启用（行为与旧版一致）；
    ///  - 为文件规则组、文件夹任务两类里缺失的计划各补一条默认（Enabled=false）；
    ///  - 清理指向已删除组/任务的孤儿条目（按 Kind + TargetId 核对）；
    ///  - 空 Id / 空字段补全。
    /// 注意：改名/删除组或任务后调用本方法即可让定时页自动同步。
    /// </summary>
    public AppConfig NormalizeSchedules()
    {
        Schedules ??= new List<GroupSchedule>();

        // 1) 清孤儿 + 空 Id / 字段补全
        var validRule = new HashSet<string>(Groups.Where(g => g != null && !string.IsNullOrEmpty(g.Id))
                                                 .Select(g => g.Id), StringComparer.OrdinalIgnoreCase);
        var validFolder = new HashSet<string>(FolderTasks.Where(t => t != null && !string.IsNullOrEmpty(t.Id))
                                                       .Select(t => t.Id), StringComparer.OrdinalIgnoreCase);
        var kept = new List<GroupSchedule>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in Schedules)
        {
            if (s == null) continue;
            s.Id = string.IsNullOrEmpty(s.Id) ? Guid.NewGuid().ToString("N") : s.Id;
            s.Kind = string.IsNullOrEmpty(s.Kind) ? "rule" : s.Kind;
            s.TargetId ??= "";
            bool valid = (s.Kind == "rule" && validRule.Contains(s.TargetId)) ||
                         (s.Kind == "folder" && validFolder.Contains(s.TargetId));
            if (!valid) continue;                       // 指向已删对象 → 孤儿，丢弃
            var key = s.Kind + ":" + s.TargetId;
            if (!seen.Add(key)) continue;               // 同 Kind+TargetId 去重
            s.Mode = string.IsNullOrEmpty(s.Mode) ? "daily" : s.Mode;
            // 「某日」已取消：老配置里的 date 计划归到 daily（沿用原 Times 时刻），
            // 界面不再提供该选项，Scheduler 的 date 分支仅留作极端兼容不再触发。
            if (s.Mode == "date") s.Mode = "daily";
            s.Date ??= ""; s.Weekdays ??= ""; s.MonthDays ??= "";
            s.Times = string.IsNullOrWhiteSpace(s.Times) ? "08:30" : s.Times;
            s.NextText ??= "";
            kept.Add(s);
        }
        Schedules = kept;
        seen.Clear();
        foreach (var s in Schedules) seen.Add(s.Kind + ":" + s.TargetId);

        // 2) 为两类里缺失的组/任务各补一条默认计划
        foreach (var g in Groups)
        {
            if (g == null || string.IsNullOrEmpty(g.Id)) continue;
            if (!seen.Add("rule:" + g.Id)) continue;
            Schedules.Add(new GroupSchedule { Kind = "rule", TargetId = g.Id });
        }
        foreach (var t in FolderTasks)
        {
            if (t == null || string.IsNullOrEmpty(t.Id)) continue;
            if (!seen.Add("folder:" + t.Id)) continue;
            Schedules.Add(new GroupSchedule { Kind = "folder", TargetId = t.Id });
        }
        return this;
    }
}

/// <summary>执行计划中的一项</summary>
public class PlanItem
{
    public string Op { get; set; } = "复制";      // 复制 / 移动
    public string Kind { get; set; } = "文件";    // 文件 / 文件夹（日志区分两类，统一计入进度）
    public string SourcePath { get; set; } = "";
    public string Name { get; set; } = "";
    public string TargetDir { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string RuleName { get; set; } = "";
    public string TaskName { get; set; } = "";    // 文件夹任务名（Kind=文件夹 时用）
    public string Relative { get; set; } = "";
}

/// <summary>
/// 一次执行里某个文件/文件夹的实际落盘记录，供「撤销上次」逆序回退。
/// 关键：DestPath 必须是 UniqueName/UniqueFolderName 之后真正写盘的路径，
/// 否则自动改名的文件撤销时会找错目标。
/// </summary>
public class UndoEntry
{
    public string Id { get; set; } = "";              // Guid，撤销时按 id 逐条定位
    public string Op { get; set; } = "复制";          // 复制 / 移动
    public string Kind { get; set; } = "文件";        // 文件 / 文件夹
    public string SourcePath { get; set; } = "";      // 执行前的原始路径（完整）
    public string DestPath { get; set; } = "";        // 实际落盘路径（含自动改名）
    public string BackupPath { get; set; } = "";      // 被覆盖文件的备份路径（空 = 无覆盖备份）
    public string BackupTarget { get; set; } = "";    // 被覆盖文件原来的完整路径
    public string Note { get; set; } = "";            // 例如"改名为 xxx"
}

/// <summary>一次执行的完整撤销台账；落盘在 undo.json，只保留最近一次</summary>
public class UndoRecord
{
    public string Id { get; set; } = "";
    public string Time { get; set; } = "";
    public string Source { get; set; } = "";          // 手动 / 定时 / 单组…
    public List<UndoEntry> Entries { get; set; } = new();
    public int Ok { get; set; }
    public int Skip { get; set; }
    public int Fail { get; set; }
    public bool Undone { get; set; } = false;
    public string UndoneTime { get; set; } = "";

    public bool HasEntries => Entries != null && Entries.Count > 0;
}

/// <summary>日志类型</summary>
public enum LogKind { Info, Ok, Skip, Error, Plan }
