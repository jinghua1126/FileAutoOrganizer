using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FileOrganizer;

/// <summary>
/// 定时执行调度核心（纯逻辑，不依赖 WinForms，便于 selftest 直接覆盖）。
///
/// MainForm 里只保留一个 System.Windows.Forms.Timer，每 TICK_MS 调一次判定；
/// "到不到点、下次是什么时候、会不会重复"全部在这里算，触发动作由调用方回调注入。
///
/// 设计要点：
///  - 分钟粒度比较：所有判定都把秒/毫秒归零，避免 08:30:00~08:30:59 反复判定；
///  - 四种模式各自算下次时刻（含跨月/跨年、月末夹取、每年重复）；
///  - 去重标记：记每条计划的"上次触发时刻串"，同一时刻只触发一次；
///    时钟回拨到已触发过的时刻不会重复；跨零点因日期不同自然是新标记；
///  - 异常隔离由调用方 try/catch 保证，本类每个方法都不抛业务异常（解析失败返回空/默认值）。
/// </summary>
public static class Scheduler
{
    /// <summary>单一轮询定时器的间隔（毫秒），15s 落在方案要求的 10-30s 区间内</summary>
    public const int TICK_MS = 15000;

    /// <summary>把任意时刻压到分钟粒度（秒、毫秒归零）</summary>
    public static DateTime Minute(DateTime t) =>
        new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0);

    /// <summary>解析多个执行时刻 "08:30;20:00"，空/非法回退到 08:30，升序去重</summary>
    public static List<TimeSpan> ParseTimes(string raw)
    {
        var list = new List<TimeSpan>();
        var parts = (raw ?? "").Split(new[] { ';', '；', '|', '｜', ',' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            var s = part.Trim();
            TimeSpan ts;
            if (TimeSpan.TryParseExact(s, @"hh\:mm", CultureInfo.InvariantCulture, out ts))
                list.Add(new TimeSpan(0, ts.Hours, ts.Minutes, 0));
            else if (TimeSpan.TryParse(s, out ts) && ts.Hours < 24)
                list.Add(new TimeSpan(0, ts.Hours, ts.Minutes, 0));
        }
        if (list.Count == 0) list.Add(new TimeSpan(8, 30, 0));
        list.Sort();
        return list.Distinct().ToList();
    }

    /// <summary>
    /// 解析整数列表（周几 1-7、每月日 1-31）。周日 0 或 7 统一按 7 存，
    /// 便于和 DayOfWeek 比较。非法值忽略，升序去重。
    /// </summary>
    public static List<int> ParseInts(string raw)
    {
        var list = new List<int>();
        var parts = (raw ?? "").Split(new[] { ',', '，', ';', '；', '|', '｜' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            int v;
            if (!int.TryParse(part.Trim(), out v)) continue;
            if (v == 0) v = 7;                       // 周日统一口径
            if (v >= 1 && v <= 31) list.Add(v);
        }
        return list.Distinct().OrderBy(x => x).ToList();
    }

    private static int Dow(DateTime d) => d.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)d.DayOfWeek;

    private static bool ParseDate(string raw, out int y, out int m, out int d)
    {
        y = m = d = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var parts = raw.Trim().Split('-');
        return parts.Length == 3 && int.TryParse(parts[0], out y) &&
               int.TryParse(parts[1], out m) && int.TryParse(parts[2], out d) &&
               m >= 1 && m <= 12 && d >= 1 && d <= 31;
    }

    /// <summary>把"填的日"夹取到当月实际天数（如 31 号在 2 月按 28/29 号）</summary>
    public static int ClampDay(int year, int month, int day)
        => Math.Min(day, DateTime.DaysInMonth(year, month));

    /// <summary>
    /// 判断计划 s 在 now 这一分钟是否命中；命中返回分钟粒度的时刻，否则 null。
    /// date/week/monthday 模式取 Times 的第一个时刻，daily 模式可有多个时刻。
    /// </summary>
    public static DateTime? HitAt(GroupSchedule s, DateTime now)
    {
        if (s == null) return null;
        var t = Minute(now);
        var times = ParseTimes(s.Times);
        bool hit = false;

        switch ((s.Mode ?? "").Trim())
        {
            case "daily":
                hit = times.Any(x => x.Hours == t.Hour && x.Minutes == t.Minute);
                break;
            case "week":
            {
                var days = ParseInts(s.Weekdays);
                var first = times[0];
                hit = days.Contains(Dow(t)) && first.Hours == t.Hour && first.Minutes == t.Minute;
                break;
            }
            case "monthday":
            {
                var days = ParseInts(s.MonthDays);
                var first = times[0];
                hit = days.Any(d => ClampDay(t.Year, t.Month, d) == t.Day) &&
                      first.Hours == t.Hour && first.Minutes == t.Minute;
                break;
            }
            case "date":
            {
                int y, m, d;
                var first = times[0];
                bool timeOk = first.Hours == t.Hour && first.Minutes == t.Minute;
                if (timeOk && ParseDate(s.Date, out y, out m, out d))
                {
                    if (s.Yearly)
                        hit = t.Month == m && t.Day == ClampDay(t.Year, m, d);
                    else
                        hit = t.Year == y && t.Month == m && t.Day == d;
                }
                break;
            }
        }
        return hit ? t : (DateTime?)null;
    }

    /// <summary>
    /// 从 now（含其所在分钟的"之后"）算下一次触发时刻，供状态徽标显示。
    /// 严格大于 now 的分钟粒度；找不到（如某日模式日期已过且不重复）返回 null。
    /// </summary>
    public static DateTime? ComputeNext(GroupSchedule s, DateTime now)
    {
        if (s == null) return null;
        var from = Minute(now);
        var times = ParseTimes(s.Times);

        switch ((s.Mode ?? "").Trim())
        {
            case "daily":
                return NextDaily(times, from);

            case "week":
            {
                var days = ParseInts(s.Weekdays);
                if (days.Count == 0) return null;
                return NextWeek(days, times[0], from);
            }

            case "monthday":
            {
                var days = ParseInts(s.MonthDays);
                if (days.Count == 0) return null;
                return NextMonthDay(days, times[0], from);
            }

            case "date":
            {
                int y, m, d;
                if (!ParseDate(s.Date, out y, out m, out d)) return null;
                return NextDate(y, m, d, s.Yearly, times[0], from);
            }
        }
        return null;
    }

    private static DateTime? NextDaily(List<TimeSpan> times, DateTime from)
    {
        var date = from.Date;
        for (int offset = 0; offset < 400; offset++)
        {
            var day = date.AddDays(offset);
            foreach (var ts in times)
            {
                var cand = day.Add(ts);
                if (cand > from) return cand;
            }
        }
        return null;
    }

    private static DateTime? NextWeek(List<int> days, TimeSpan time, DateTime from)
    {
        var date = from.Date;
        // 一周 7 天足够覆盖所有选中日（含今天；今天时刻已过则顺延到下一个选中日）
        for (int offset = 0; offset <= 7; offset++)
        {
            var day = date.AddDays(offset);
            if (!days.Contains(Dow(day))) continue;
            var cand = day.Add(time);
            if (cand > from) return cand;
        }
        return null;
    }

    private static DateTime? NextMonthDay(List<int> days, TimeSpan time, DateTime from)
    {
        // 最多往后找 14 个月，足够跨过月末夹取与闰年
        for (int offset = 0; offset < 14; offset++)
        {
            var first = new DateTime(from.Year, from.Month, 1).AddMonths(offset);
            int y = first.Year, m = first.Month;
            foreach (var d in days)                    // days 已升序
            {
                var cand = new DateTime(y, m, ClampDay(y, m, d)).Add(time);
                if (cand > from) return cand;
            }
        }
        return null;
    }

    private static DateTime? NextDate(int y, int m, int d, bool yearly, TimeSpan time, DateTime from)
    {
        if (!yearly)
        {
            DateTime one;
            try { one = new DateTime(y, m, d); } catch { return null; }
            var cand = one.Add(time);
            return cand > from ? cand : (DateTime?)null;
        }
        // 每年重复：夹取到当年实际天数（2-29 在非闰年按 2-28）
        for (int offset = 0; offset < 6; offset++)
        {
            int year = from.Year + offset;
            var cand = new DateTime(year, m, ClampDay(year, m, d)).Add(time);
            if (cand > from) return cand;
        }
        return null;
    }

    /// <summary>
    /// 状态徽标文字："未启用" / "● 下次 今天 08:30" / "启用中 · 还没填日期"。
    /// 一律带上"哪一天"：今天/明天/后天用文字，其余 MM-dd 周X。
    /// 只写"周一 08:30"会让人误以为是今天，跨周时尤其容易误判（v3.2.0 修）。
    /// 勾了启用但参数没填全时，不能显示"未启用"（会让人以为勾选没生效），要直说缺什么。
    /// </summary>
    public static string BadgeText(GroupSchedule s, DateTime now)
    {
        if (s == null || !s.Enabled) return "未启用";
        var next = ComputeNext(s, now);
        if (next == null) return "启用中 · " + WhyNoNext(s);
        return "● 下次 " + DayText(next.Value, now) + " " + next.Value.ToString("HH:mm");
    }

    /// <summary>勾了启用、但按当前设置算不出下次时刻（参数没填全）——界面要用警示色</summary>
    public static bool NeedsAttention(GroupSchedule s, DateTime now)
        => s != null && s.Enabled && ComputeNext(s, now) == null;

    private static string WhyNoNext(GroupSchedule s)
    {
        var mode = (s.Mode ?? "").Trim();
        if (mode == "week" && ParseInts(s.Weekdays).Count == 0) return "还没勾周几";
        if (mode == "monthday" && ParseInts(s.MonthDays).Count == 0) return "还没填日期";
        return "时间设置不完整";
    }

    /// <summary>把下次时刻说清是哪一天：近三天用文字，其余写「MM-dd 周X」，避免"周X"歧义</summary>
    private static string DayText(DateTime next, DateTime now)
    {
        int days = (next.Date - now.Date).Days;
        if (days == 0) return "今天";
        if (days == 1) return "明天";
        if (days == 2) return "后天";
        return next.ToString("MM-dd") + " 周" + DowText(Dow(next));
    }

    private static string DowText(int dow)
    {
        switch (dow)
        {
            case 1: return "一";
            case 2: return "二";
            case 3: return "三";
            case 4: return "四";
            case 5: return "五";
            case 6: return "六";
            default: return "日";
        }
    }
}

/// <summary>
/// 去重点火器：记录每条计划"上次触发的时刻串"，同一时刻只触发一次。
/// 时钟回拨到已触发时刻不会重复；跨零点日期不同自然是新标记。
/// </summary>
public class ScheduleTracker
{
    private readonly Dictionary<string, string> _last =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static string KeyOf(DateTime at)
        => at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>该计划此刻是否应当触发；触发返回 true 并内部记下标记。</summary>
    public bool ShouldFire(GroupSchedule s, DateTime now, out DateTime at)
    {
        at = default(DateTime);
        if (s == null || !s.Enabled) return false;
        var hit = Scheduler.HitAt(s, now);
        if (hit == null) return false;

        var key = KeyOf(hit.Value);
        string prev;
        if (_last.TryGetValue(s.Id, out prev) && string.Equals(prev, key, StringComparison.Ordinal))
            return false;                              // 同一分钟已触发过（含时钟回拨）

        _last[s.Id] = key;
        at = hit.Value;
        return true;
    }

    public void Reset(string id)
    {
        if (!string.IsNullOrEmpty(id)) _last.Remove(id);
    }

    public void ResetAll() => _last.Clear();
}
