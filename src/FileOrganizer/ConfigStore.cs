using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace FileOrganizer;

/// <summary>
/// 配置持久化：%LocalAppData%\FileOrganizer\config.json
///
/// ★ 配置安全（2026-11-29 按用户要求改为只保留最新版）：
///   1) 单份写入：只写 config.json，不再产生 config.1~5.json / config.last.json。
///      已有的历史文件仍可通过托盘菜单或 --restore 手动读取，但程序不再新建。
///   2) 诊断沙箱：--selfcheck / --shot / --probe / --movetest / --tray / --residue
///      一律重定向到临时目录，只“只读复制”一份真实配置进去，绝不回写真实文件。
///   3) 硬闸门：诊断进程若没进沙箱，Save 直接拒写并报错。
///      不依赖“记得调用 UseSandbox”，漏调也写不进去。
/// </summary>
public static class ConfigStore
{
    private static readonly JavaScriptSerializer Js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

    /// <summary>保留的历史份数</summary>
    public const int KEEP = 5;

    private static string _dirOverride;

    /// <summary>是否运行在沙箱里（诊断/自检）。true 时任何写入都只落在临时目录。</summary>
    public static bool Sandboxed => _dirOverride != null;

    /// <summary>诊断进程标志：为 true 且没进沙箱时，禁止写真实配置。</summary>
    public static bool BlockRealWrite { get; set; }

    /// <summary>用户真实配置目录（只用于提示和 --restore / --backups）</summary>
    public static string RealDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileOrganizer");

    /// <summary>当前生效的配置目录（沙箱时是临时目录）</summary>
    public static string Dir => _dirOverride ?? RealDir;

    /// <summary>
    /// 诊断沙箱的路径闸门（2026-12-21）：沙箱模式只允许碰临时目录。
    /// 以前的 UseSandbox 只重定向“写配置/写台账”，引擎仍会按真实配置里的 D:\... 路径搬文件——
    /// 2026-12-20 晚 --selfcheck 就是借这个口子把真实的「本周文件」子文件夹搬走的。
    /// 这里把“能碰的路径”限死在系统临时目录（含沙箱配置目录）内；非沙箱正常运行不受影响。
    /// </summary>
    public static bool IsPathInSandbox(string path)
    {
        if (!Sandboxed) return true;
        if (string.IsNullOrWhiteSpace(path)) return true;
        string full;
        try { full = Path.GetFullPath(path.Trim()); }
        catch { return false; }
        full = full.TrimEnd('\\', '/');
        foreach (var root in new[] { Path.GetTempPath(), Dir })
        {
            try
            {
                var r = Path.GetFullPath(root).TrimEnd('\\', '/');
                if (r.Length == 0) continue;
                if (string.Equals(full, r, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static string ConfigPath => Path.Combine(Dir, "config.json");
    private static string BackupPath => Path.Combine(Dir, "config.last.json");

    /// <summary>
    /// 进入诊断沙箱：新建独立临时目录，并把真实配置“只读复制”一份进去，
    /// 让自检/截图用真实的数据结构，但所有改动只写沙箱，绝不回流。
    /// </summary>
    public static void UseSandbox(string tag)
    {
        var name = (string.IsNullOrWhiteSpace(tag) ? "diag" : tag.TrimStart('-')) + "-" +
                   DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" +
                   Guid.NewGuid().ToString("N").Substring(0, 6);

        foreach (var candidate in new[]
                 {
                     Path.Combine(Path.GetTempPath(), "FileOrganizer-diag", name),
                     Path.Combine(Path.GetTempPath(), "FileOrganizer-diag", "fallback-" + Guid.NewGuid().ToString("N").Substring(0, 6))
                 })
        {
            try
            {
                Directory.CreateDirectory(candidate);
                _dirOverride = candidate;

                var real = Path.Combine(RealDir, "config.json");
                if (File.Exists(real)) File.Copy(real, Path.Combine(candidate, "config.json"), true);

                return;
            }
            catch
            {
                // 换下一个候选目录
            }
        }
    }

    public static AppConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return AppConfig.Fresh();
            var json = File.ReadAllText(ConfigPath);
            var cfg = Js.Deserialize<AppConfig>(json);
            return cfg != null ? cfg.Normalize() : AppConfig.Fresh();
        }
        catch
        {
            return AppConfig.Fresh();
        }
    }

    public static AppConfig LoadBackup()
    {
        try
        {
            if (!File.Exists(BackupPath)) return null;
            var cfg = Js.Deserialize<AppConfig>(File.ReadAllText(BackupPath));
            return cfg?.Normalize();
        }
        catch { return null; }
    }

    public static void BackupCurrent()
    {
        // 2026-11-29：按用户要求只保留最新版，不再另存 config.last.json。
        // 保留空方法仅为兼容旧调用点，不再产生任何文件。
    }

    public static void Save(AppConfig cfg)
    {
        // ★ 硬闸门：诊断进程没进沙箱时，一个字节都不许落到用户配置上
        if (BlockRealWrite && !Sandboxed)
        {
            Console.Error.WriteLine("[ConfigStore] 已拦截：诊断进程试图写真实配置 " + ConfigPath);
            return;
        }

        try
        {
            Directory.CreateDirectory(Dir);
            var json = Js.Serialize(cfg);

            // 内容没变就不写：既省 IO，也避免无谓改写配置
            try
            {
                if (File.Exists(ConfigPath) && File.ReadAllText(ConfigPath) == json) return;
            }
            catch { }

            File.WriteAllText(ConfigPath, json, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            if (Sandboxed)
            {
                Console.Error.WriteLine("[ConfigStore] 沙箱写入失败：" + ex.Message);
                return;
            }
            MessageBox.Show("配置保存失败：" + ex.Message, "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // 2026-11-29：按用户要求不再轮转备份，RotateBackup 已移除。

    /// <summary>列出可回滚的历史版本（当前在最前，其余新→旧）</summary>
    public static List<string> ListBackups()
    {
        var rows = new List<string>();

        if (File.Exists(ConfigPath))
            rows.Add(Row("config.json（当前）", ConfigPath));

        for (int i = 1; i <= KEEP; i++)
        {
            var p = Path.Combine(Dir, "config." + i + ".json");
            if (File.Exists(p)) rows.Add(Row("config." + i + ".json", p));
        }
        if (File.Exists(BackupPath)) rows.Add(Row("config.last.json（上一份）", BackupPath));

        if (rows.Count == 0) rows.Add("（还没有任何配置）");
        return rows;
    }

    private static string Row(string label, string path)
    {
        var fi = new FileInfo(path);
        var brief = "";
        try
        {
            var c = Js.Deserialize<AppConfig>(File.ReadAllText(path))?.Normalize();
            if (c != null) brief = c.Groups.Count + " 组 / " + c.Groups.Sum(g => g.Rules.Count) + " 条规则";
        }
        catch { brief = "（无法解析）"; }
        return label.PadRight(26) + fi.LastWriteTime.ToString("MM-dd HH:mm") +
               fi.Length.ToString().PadLeft(8) + "B  " + brief;
    }

    /// <summary>把第 n 份历史（1..5）或 last（0）复制回 config.json；恢复前先把当前状态另存一份</summary>
    public static bool RestoreBackup(int n, out string msg)
    {
        msg = "";
        try
        {
            var name = n == 0 ? "config.last.json" : "config." + n + ".json";
            var src = Path.Combine(Dir, name);
            if (!File.Exists(src)) { msg = "没有这一份：" + name; return false; }

            if (File.Exists(ConfigPath))
                File.Copy(ConfigPath, Path.Combine(Dir, "config.before-restore.json"), true);
            File.Copy(src, ConfigPath, true);

            msg = "已用 " + name + " 覆盖 config.json；恢复前的状态存为 config.before-restore.json";
            return true;
        }
        catch (Exception ex) { msg = ex.Message; return false; }
    }

    /// <summary>补全缺失字段：空 Id / 空名字 / 空规则列表</summary>
    public static AppConfig Normalize(AppConfig cfg) => cfg?.Normalize();
}
