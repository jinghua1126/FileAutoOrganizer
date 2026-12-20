using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace FileOrganizer;

/// <summary>
/// 「撤销上次」台账的持久化。
///
/// 设计约束（对齐用户对数据安全的要求）：
///  1) 路径一律走 ConfigStore.Dir —— 诊断进程进沙箱时自动落到临时目录，绝不碰真实目录；
///  2) 沿用 ConfigStore.BlockRealWrite 硬闸门：诊断进程没进沙箱时拒写；
///  3) 覆盖写前留历史：undo.json → undo.1.json → … → undo.5.json，备份名不被下次覆盖；
///  4) 内容没变就不写；写入用"临时文件 + 替换"，避免写一半留下残缺台账；
///  5) 撤销成功后不删除台账，只打 Undone 标记 —— 再点一次会被告知"已撤销"，不会二次误删。
/// </summary>
public static class UndoStore
{
    private static readonly JavaScriptSerializer Js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

    public const int KEEP = 5;

    private static string Dir => ConfigStore.Dir;
    private static string LedgerPath => Path.Combine(Dir, "undo.json");
    private static string BackupPath(int n) => Path.Combine(Dir, "undo." + n + ".json");

    /// <summary>覆盖模式下被替换文件的备份目录（按台账 id 分目录，绝不写进用户源/目标文件夹）</summary>
    public static string BackupDir(string recordId)
    {
        var safe = string.IsNullOrWhiteSpace(recordId) ? "unknown" : recordId;
        foreach (var c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
        return Path.Combine(Dir, "undo-backup", safe);
    }

    /// <summary>本次执行结束后写入台账；已有未撤销台账时先轮转留档。</summary>
    public static bool Save(UndoRecord rec, out string msg)
    {
        msg = "";
        if (rec == null || !rec.HasEntries) { msg = "本次没有可撤销的改动"; return false; }

        if (ConfigStore.BlockRealWrite && !ConfigStore.Sandboxed)
        {
            msg = "已拦截：诊断进程试图写撤销台账到真实配置目录";
            Console.Error.WriteLine("[UndoStore] " + msg);
            return false;
        }

        try
        {
            Directory.CreateDirectory(Dir);
            var json = Js.Serialize(rec);

            // 内容完全相同就不写，避免无谓挤掉历史
            if (File.Exists(LedgerPath))
            {
                try { if (File.ReadAllText(LedgerPath) == json) { msg = "台账未变化，跳过写入"; return true; } }
                catch { }
                Rotate();
            }

            var tmp = Path.Combine(Dir, "undo.json.tmp");
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Copy(tmp, LedgerPath, true);
            try { File.Delete(tmp); } catch { }

            msg = "已记录 " + rec.Entries.Count + " 项可撤销操作";
            return true;
        }
        catch (Exception ex)
        {
            msg = "台账保存失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>读取最近一次台账；文件不存在或损坏返回 null。</summary>
    public static UndoRecord Load()
    {
        try
        {
            if (!File.Exists(LedgerPath)) return null;
            var r = Js.Deserialize<UndoRecord>(File.ReadAllText(LedgerPath));
            if (r == null) return null;
            r.Entries ??= new List<UndoEntry>();
            return r;
        }
        catch { return null; }
    }

    /// <summary>把台账标记为已撤销（保留记录供追溯，不删除文件）。</summary>
    public static bool MarkUndone(UndoRecord rec, out string msg)
    {
        msg = "";
        if (rec == null) { msg = "没有台账"; return false; }
        rec.Undone = true;
        rec.UndoneTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        return Save(rec, out msg);
    }

    private static void Rotate()
    {
        try
        {
            for (int i = KEEP; i >= 2; i--)
            {
                var src = BackupPath(i - 1);
                if (File.Exists(src)) File.Copy(src, BackupPath(i), true);
            }
            if (File.Exists(LedgerPath)) File.Copy(LedgerPath, BackupPath(1), true);
        }
        catch { }
    }

    /// <summary>供 --backups 显示：列出当前台账与历史份。</summary>
    public static List<string> List()
    {
        var rows = new List<string>();
        try
        {
            if (File.Exists(LedgerPath)) rows.Add(Row("undo.json（当前）", LedgerPath));
            for (int i = 1; i <= KEEP; i++)
            {
                var p = BackupPath(i);
                if (File.Exists(p)) rows.Add(Row("undo." + i + ".json", p));
            }
        }
        catch { }
        if (rows.Count == 0) rows.Add("（还没有撤销台账）");
        return rows;
    }

    private static string Row(string label, string path)
    {
        var fi = new FileInfo(path);
        string brief = "";
        try
        {
            var r = Js.Deserialize<UndoRecord>(File.ReadAllText(path));
            if (r != null)
                brief = (r.Undone ? "已撤销 " : "待撤销 ") + (r.Entries == null ? 0 : r.Entries.Count) +
                        " 项 / " + r.Source + " / " + r.Time;
        }
        catch { brief = "（无法解析）"; }
        return label.PadRight(24) + fi.LastWriteTime.ToString("MM-dd HH:mm") +
               fi.Length.ToString().PadLeft(8) + "B  " + brief;
    }
}
