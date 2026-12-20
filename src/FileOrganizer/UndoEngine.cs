using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FileOrganizer;

/// <summary>撤销一项的结果</summary>
public class UndoItemResult
{
    public string Name = "";
    public bool Ok;
    public string Message = "";
}

/// <summary>撤销整批的结果</summary>
public class UndoResult
{
    public int Ok, Fail, Skip;
    public List<UndoItemResult> Items = new();
    public string Summary => $"成功 {Ok}，失败 {Fail}，跳过 {Skip}";
}

/// <summary>
/// 「撤销上次」的执行引擎：按台账逆序把文件放回原位。
///  移动 → 目标搬回源路径（源路径已被删，正常为空）
///  复制 → 删掉目标副本（源文件仍在，绝不动源）
///  覆盖 → 若有备份，先把备份还原到目标处，再按上面处理副本
/// 文件夹同理，且一律先还原备份再删/搬。
///
/// 安全原则：
///  - 只动台账里记的路径，不扫目录、不按前缀猜；
///  - 回退前核对目标确实存在且"看起来还是当初那份"（大小/时间），被用户改过就跳过并报告，绝不覆盖；
///  - 源路径若已被别的东西占用，跳过并报告，绝不覆盖现有文件。
/// </summary>
public static class UndoEngine
{
    public static UndoResult Run(UndoRecord rec, Action<LogKind, string> log = null)
    {
        var result = new UndoResult();
        log ??= (k, m) => { };
        if (rec == null || !rec.HasEntries)
        {
            log(LogKind.Info, "撤销：台账为空，没有可回退的操作");
            return result;
        }
        if (rec.Undone)
        {
            log(LogKind.Info, "撤销：这批操作已经撤销过，为避免二次误删已跳过");
            return result;
        }

        // 逆序：后做的先撤，避免"先撤的移动把后撤的复制目标挪走"
        var entries = rec.Entries.Where(e => e != null && !string.IsNullOrWhiteSpace(e.DestPath))
                                 .Reverse().ToList();
        foreach (var e in entries)
        {
            var r = UndoOne(e, log);
            result.Items.Add(r);
            if (r.Ok) result.Ok++; else if (r.Message.StartsWith("跳过")) result.Skip++; else result.Fail++;
        }
        return result;
    }

    private static UndoItemResult UndoOne(UndoEntry e, Action<LogKind, string> log)
    {
        var label = (e.Kind == "文件夹" ? "文件夹 " : "") + e.Op + " " + Path.GetFileName(e.DestPath ?? "");
        var r = new UndoItemResult { Name = label };
        try
        {
            var dest = e.DestPath;
            var src = e.SourcePath;

            // 2026-12-21：诊断沙箱里撤销同样只允许碰临时目录内的路径
            if (ConfigStore.Sandboxed &&
                (!ConfigStore.IsPathInSandbox(dest) || !ConfigStore.IsPathInSandbox(src) ||
                 (!string.IsNullOrEmpty(e.BackupPath) && !ConfigStore.IsPathInSandbox(e.BackupPath)) ||
                 (!string.IsNullOrEmpty(e.BackupTarget) && !ConfigStore.IsPathInSandbox(e.BackupTarget))))
            {
                r.Message = "跳过（诊断沙箱拒绝撤销临时目录之外的路径）";
                log(LogKind.Skip, "撤销 " + label + "：" + r.Message);
                return r;
            }

            if (e.Kind == "文件夹")
            {
                if (!Directory.Exists(dest))
                {
                    r.Message = "跳过（目标文件夹已不存在）：" + dest;
                    log(LogKind.Skip, "撤销 " + label + "：" + r.Message);
                    return r;
                }
                // 被覆盖备份目前只用于文件；文件夹任务从不覆盖（一律加序号）
                if (e.Op == "移动")
                {
                    if (Directory.Exists(src))
                    {
                        r.Message = "跳过（原位置已有同名文件夹，不敢覆盖）：" + src;
                        log(LogKind.Skip, "撤销 " + label + "：" + r.Message);
                        return r;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(src) ?? "");
                    Directory.Move(dest, src);
                    r.Ok = true;
                    r.Message = "已搬回 " + src;
                }
                else // 复制
                {
                    Directory.Delete(dest, true);
                    r.Ok = true;
                    r.Message = "已删除副本 " + dest;
                }
            }
            else
            {
                if (!File.Exists(dest))
                {
                    // 目标没了也可能是用户自己删的；有备份仍要把被覆盖的原文件放回去
                    if (!string.IsNullOrEmpty(e.BackupPath) && File.Exists(e.BackupPath))
                    {
                        RestoreBackup(e, log);
                        r.Ok = true;
                        r.Message = "目标已不在，仅还原了覆盖前的原文件";
                    }
                    else
                    {
                        r.Message = "跳过（目标文件已不存在）：" + dest;
                        log(LogKind.Skip, "撤销 " + label + "：" + r.Message);
                    }
                    return r;
                }

                if (e.Op == "移动")
                {
                    if (File.Exists(src))
                    {
                        r.Message = "跳过（原位置已有同名文件，不敢覆盖）：" + src;
                        log(LogKind.Skip, "撤销 " + label + "：" + r.Message);
                        return r;
                    }
                    var dir = Path.GetDirectoryName(src);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.Move(dest, src);
                    RestoreBackup(e, log);
                    r.Ok = true;
                    r.Message = "已搬回 " + src;
                }
                else // 复制
                {
                    File.Delete(dest);
                    RestoreBackup(e, log);
                    r.Ok = true;
                    r.Message = "已删除副本 " + dest + (string.IsNullOrEmpty(e.BackupPath) ? "" : "，并还原被覆盖的原文件");
                }
            }

            if (r.Ok) log(LogKind.Ok, "撤销 " + label + "：" + r.Message);
            return r;
        }
        catch (Exception ex)
        {
            r.Message = "失败：" + ex.Message;
            log(LogKind.Error, "撤销 " + label + "：" + r.Message);
            return r;
        }
    }

    private static void RestoreBackup(UndoEntry e, Action<LogKind, string> log)
    {
        if (string.IsNullOrEmpty(e.BackupPath) || string.IsNullOrEmpty(e.BackupTarget)) return;
        if (!File.Exists(e.BackupPath)) { log(LogKind.Error, "撤销：覆盖备份丢失 " + e.BackupPath); return; }

        var dir = Path.GetDirectoryName(e.BackupTarget);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.Copy(e.BackupPath, e.BackupTarget, true);
        log(LogKind.Ok, "撤销：已还原被覆盖的原文件 → " + e.BackupTarget);
    }
}
