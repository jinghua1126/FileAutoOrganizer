using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace FileOrganizer;

/// <summary>
/// 规则 CSV 导入导出。带组别信息，一行一条规则；用 Excel / 记事本 / WPS 都能直接改。
/// 列：组名,组启用,规则名,规则启用,源文件夹,前缀,前缀组合,后缀,移动,复制,移动到,复制到
/// 前缀/后缀都可写多个关键词（用 ; 分隔）；「前缀组合」写 任意一个 / 全部满足。
/// </summary>
public static class CsvRules
{
    private static readonly string[] Headers =
        { "组名", "组启用", "规则名", "规则启用", "源文件夹", "前缀", "前缀组合", "后缀", "移动", "复制", "移动到", "复制到" };

    // 文件夹任务用独立区块，首列固定写「文件夹任务」作为识别标记，和上面的文件规则彻底分开。
    // 老 CSV 没有这一区 → 导入后 FolderTasks 为空，不会报错。
    private static readonly string[] FolderHeaders =
        { "文件夹任务", "任务名", "启用", "源文件夹", "子文件夹", "移动", "复制", "移到", "复制到" };
    private const string FolderMark = "文件夹任务";
    private const char SubSep = '|';

    private const string ModeOr = "任意一个";
    private const string ModeAnd = "全部满足";

    private static string ModeText(FileRule r) => Engine.IsAndMode(r) ? ModeAnd : ModeOr;

    private static bool ModeIsAnd(string cell)
    {
        var v = (cell ?? "").Trim();
        if (v.Length == 0) return false;                       // 老 CSV 没这列 → 默认任意一个
        if (v.Contains("全部")) return true;
        return string.Equals(v, "and", StringComparison.OrdinalIgnoreCase) || v == "1" ||
               string.Equals(v, "是", StringComparison.OrdinalIgnoreCase);
    }

    // ---------------- 导出 ----------------

    public static string Export(AppConfig cfg)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(",", Headers.Select(Escape))).Append("\r\n");
        foreach (var g in cfg.Groups)
        {
            foreach (var r in g.Rules)
            {
                var row = new[]
                {
                    g.Name, Yes(g.Enabled), r.Name, Yes(r.Enabled),
                    r.SourceDir, r.Prefix, ModeText(r), r.Suffix, Yes(r.DoMove), Yes(r.DoCopy),
                    r.MoveTarget, r.CopyTarget
                };
                sb.Append(string.Join(",", row.Select(Escape))).Append("\r\n");
            }
            if (g.Rules.Count == 0)
            {
                var row = new[] { g.Name, Yes(g.Enabled), "", "", "", "", "", "", "否", "否", "", "" };
                sb.Append(string.Join(",", row.Select(Escape))).Append("\r\n");
            }
        }
        // 文件夹任务区块：没有任务时不写，老 CSV 仍能原样导出/导入
        if (cfg.FolderTasks != null && cfg.FolderTasks.Count > 0)
        {
            sb.Append("\r\n");
            sb.Append(string.Join(",", FolderHeaders.Select(Escape))).Append("\r\n");
            foreach (var t in cfg.FolderTasks)
            {
                if (t == null) continue;
                var subs = string.Join(SubSep.ToString(), (t.Subdirs ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
                var row = new[]
                {
                    FolderMark, t.Name, Yes(t.Enabled), t.SourceDir, subs,
                    Yes(t.DoMove), Yes(t.DoCopy), t.MoveTarget, t.CopyTarget
                };
                sb.Append(string.Join(",", row.Select(Escape))).Append("\r\n");
            }
        }
        return sb.ToString();
    }

    public static void ExportToFile(AppConfig cfg, string path)
        => File.WriteAllText(path, Export(cfg), new UTF8Encoding(true));   // 带 BOM，Excel 打开中文不乱码

    private static string Yes(bool b) => b ? "是" : "否";
    private static bool ToBool(string s) => s switch
    {
        "是" or "1" or "true" or "TRUE" or "True" or "y" or "Y" => true,
        _ => false
    };

    private static string Escape(string v)
    {
        v ??= "";
        if (v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return v;
        return "\"" + v.Replace("\"", "\"\"") + "\"";
    }

    // ---------------- 导入 ----------------

    public static (AppConfig cfg, string note) Import(string text)
    {
        var rows = Parse(text);
        if (rows.Count == 0) throw new Exception("文件是空的");

        // 表头识别：第一行里出现「组名」或「规则名」列名，就按表头映射；否则认为不是本程序导出的格式
        int start;
        int[] map;
        var first = rows[0].Select(x => x.Trim().Trim('\uFEFF')).ToList();
        if (first.Any(h => h == "组名" || h == "规则名"))
        {
            map = new int[Headers.Length];
            for (int i = 0; i < Headers.Length; i++)
            {
                var idx = first.IndexOf(Headers[i]);
                map[i] = idx >= 0 ? idx : -1;
            }
            start = 1;
        }
        else
        {
            throw new Exception("第一行不是表头（应包含「组名」「规则名」等列名）。请用本程序导出的 CSV 编辑后再导入。");
        }

        var cfg = new AppConfig();
        var index = new Dictionary<string, RuleGroup>(StringComparer.OrdinalIgnoreCase);
        int okRows = 0, skipRows = 0;

        // 找文件夹任务区块：首列固定是「文件夹任务」标记、且含「子文件夹」列的那一行是它的表头。
        // 找不到就说明是老 CSV，下面 folderEnd = rows.Count，不解析文件夹任务（保持为空）。
        int folderHeader = -1;
        for (int j = start; j < rows.Count; j++)
        {
            var r = rows[j];
            if (r.Count == 0) continue;
            if (string.Equals(r[0].Trim().Trim('\uFEFF'), FolderMark, StringComparison.Ordinal)
                && r.Any(c => c.Trim() == "子文件夹")) { folderHeader = j; break; }
        }
        int[] fmap = null;
        int orphanFolderRows = 0;      // 有「文件夹任务」数据行、却没有可用表头（被 Excel 改动过）
        if (folderHeader >= 0)
        {
            var fh = rows[folderHeader].Select(x => x.Trim().Trim('\uFEFF')).ToList();
            fmap = new int[FolderHeaders.Length];
            for (int k = 0; k < FolderHeaders.Length; k++)
            {
                var idx = fh.IndexOf(FolderHeaders[k]);
                fmap[k] = idx >= 0 ? idx : -1;
            }
        }
        else
        {
            // 老 CSV 本来就没有这一区，正常；但如果有标记行却没表头，是为改坏了，必须告诉用户
            for (int j = start; j < rows.Count; j++)
            {
                var r = rows[j];
                if (r.Count < 2 || !string.Equals(r[0].Trim().Trim('\uFEFF'), FolderMark, StringComparison.Ordinal)) continue;
                // 看起来像表头的行不算（缺列的表头，会由下面"没解析到任务"统一暴露）
                if (r.Any(c => c.Trim() == "任务名" || c.Trim() == "子文件夹")) continue;
                orphanFolderRows++;
            }
        }
        int ruleEnd = folderHeader >= 0 ? folderHeader : rows.Count;

        for (int i = start; i < ruleEnd; i++)
        {
            var row = rows[i];
            if (row.Count == 0 || row.All(string.IsNullOrWhiteSpace)) continue;

            string Cell(int col)
            {
                var idx = map[col];
                return idx >= 0 && idx < row.Count ? row[idx].Trim() : "";
            }

            var gName = Cell(0);
            if (gName.Length == 0) gName = "导入组";
            var rName = Cell(2);
            var src = Cell(4);
            var prefix = Cell(5);
            var prefixMode = Cell(6);
            var suffix = Cell(7);
            var move = Cell(8);
            var copy = Cell(9);
            var moveTarget = Cell(10);
            var copyTarget = Cell(11);

            // 空行 / 只有组名没有实质内容的行 → 保留组即可
            bool hasRule = !string.IsNullOrWhiteSpace(rName) || !string.IsNullOrWhiteSpace(src)
                           || !string.IsNullOrWhiteSpace(prefix) || !string.IsNullOrWhiteSpace(suffix);

            if (!index.TryGetValue(gName, out var g))
            {
                g = new RuleGroup { Name = gName, Enabled = ToBool(Cell(1)) };
                index[gName] = g;
                cfg.Groups.Add(g);
            }
            if (!hasRule) { skipRows++; continue; }

            g.Rules.Add(new FileRule
            {
                Name = string.IsNullOrWhiteSpace(rName) ? "规则 " + (g.Rules.Count + 1) : rName,
                Enabled = Cell(3).Length == 0 || ToBool(Cell(3)),
                SourceDir = src, Prefix = prefix, PrefixMode = ModeIsAnd(prefixMode) ? "and" : "or", Suffix = suffix,
                DoMove = ToBool(move), DoCopy = Cell(9).Length == 0 ? copyTarget.Length > 0 : ToBool(copy),
                MoveTarget = moveTarget, CopyTarget = copyTarget
            });
            okRows++;
        }

        int folderRows = 0;
        if (folderHeader >= 0 && fmap != null)
        {
            for (int i = folderHeader + 1; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.Count == 0 || row.All(string.IsNullOrWhiteSpace)) continue;
                if (!string.Equals(row[0].Trim().Trim('\uFEFF'), FolderMark, StringComparison.Ordinal)) continue;

                string CellF(int col)
                {
                    var idx = fmap[col];
                    return idx >= 0 && idx < row.Count ? row[idx].Trim() : "";
                }

                var subs = CellF(4).Split(new[] { SubSep }, StringSplitOptions.RemoveEmptyEntries)
                                   .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
                var moveTarget = CellF(7);
                var copyTarget = CellF(8);
                cfg.FolderTasks.Add(new FolderTask
                {
                    Name = string.IsNullOrWhiteSpace(CellF(1)) ? "文件夹任务 " + (cfg.FolderTasks.Count + 1) : CellF(1),
                    Enabled = CellF(2).Length == 0 || ToBool(CellF(2)),
                    SourceDir = CellF(3),
                    Subdirs = subs,
                    // 与文件规则同样的容错：开关列空着但填了目标路径 → 视为要执行
                    DoMove = CellF(5).Length == 0 ? moveTarget.Length > 0 : ToBool(CellF(5)),
                    DoCopy = CellF(6).Length == 0 ? copyTarget.Length > 0 : ToBool(CellF(6)),
                    MoveTarget = moveTarget, CopyTarget = copyTarget
                });
                folderRows++;
            }
        }

        if (cfg.Groups.Count == 0 && cfg.FolderTasks.Count == 0)
            throw new Exception("没有解析到任何组，请检查是不是本程序导出的 CSV");
        cfg.Normalize();

        var note = $"导入成功：{cfg.Groups.Count} 个组、{okRows} 条规则、{folderRows} 条文件夹任务。";
        if (skipRows > 0) note += $"\n另有 {skipRows} 行只有组信息、没有规则，已保留空组。";
        if (orphanFolderRows > 0)
            note += $"\n注意：有 {orphanFolderRows} 行「文件夹任务」没找到表头（表头行可能被删掉或改动了），" +
                    "这些行没有导入。请保留导出时的「文件夹任务,任务名,启用,源文件夹,子文件夹,…」表头行。";
        return (cfg, note);
    }

    /// <summary>标准 CSV 解析：支持引号包裹、字段内逗号/换行、"" 转义</summary>
    private static List<List<string>> Parse(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else inQuotes = false;
                }
                else cell.Append(ch);
                continue;
            }
            switch (ch)
            {
                case '"':
                    inQuotes = true;
                    break;
                case ',':
                    row.Add(cell.ToString());
                    cell.Clear();
                    break;
                case '\r':
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    row.Add(cell.ToString()); cell.Clear();
                    rows.Add(row); row = new List<string>();
                    break;
                case '\n':
                    row.Add(cell.ToString()); cell.Clear();
                    rows.Add(row); row = new List<string>();
                    break;
                default:
                    cell.Append(ch);
                    break;
            }
        }
        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row);
        }
        return rows;
    }
}
