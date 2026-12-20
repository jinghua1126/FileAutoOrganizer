using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace FileOrganizer
{
    /// <summary>
    /// 任务栏图标显示成系统默认"白纸"时的一键修复。
    ///
    /// 为什么需要它：exe 里的图标资源是好的（RT_GROUP_ICON 唯一、ID 32512、16~128 帧齐全），
    /// 程序里也成功设上了（WM_SETICON 无错），但 Windows 的 iconcache_*.db 被污染后，
    /// 资源管理器会一直拿缓存里的默认图标来画任务栏按钮 —— 代码层面无法绕过，只能清缓存。
    ///
    /// 只在用户主动点击「修复任务栏图标」时执行，绝不自动运行。
    /// </summary>
    internal static class IconFix
    {
        internal static string CacheDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "Windows", "Explorer");
            }
        }

        /// <summary>缓存文件数量（给确认框显示，让用户知道要删什么）</summary>
        internal static int CountCacheFiles()
        {
            try
            {
                if (!Directory.Exists(CacheDir)) return 0;
                return Directory.GetFiles(CacheDir, "iconcache_*.db").Length
                     + Directory.GetFiles(CacheDir, "thumbcache_*.db").Length;
            }
            catch { return 0; }
        }

        /// <summary>执行修复：结束 explorer → 删缓存 → 重启 explorer。</summary>
        internal static bool TryFix(out string detail)
        {
            var sb = new StringBuilder();
            try
            {
                int killed = 0;
                foreach (var p in Process.GetProcessesByName("explorer"))
                {
                    try { p.Kill(); killed++; } catch { }
                }
                sb.Append(killed > 0 ? $"已结束资源管理器 {killed} 个；" : "资源管理器未在运行；");

                // 等它真正退出、释放缓存文件句柄，否则删不掉
                for (int i = 0; i < 20 && Process.GetProcessesByName("explorer").Length > 0; i++)
                    Thread.Sleep(100);
                Thread.Sleep(300);

                int del = 0, fail = 0;
                if (Directory.Exists(CacheDir))
                {
                    foreach (var pat in new[] { "iconcache_*.db", "thumbcache_*.db" })
                    {
                        foreach (var f in Directory.GetFiles(CacheDir, pat))
                        {
                            try { File.Delete(f); del++; }
                            catch { fail++; }
                        }
                    }
                }
                sb.Append($"删除缓存 {del} 个");
                if (fail > 0) sb.Append($"（{fail} 个被占用，已跳过）");
                sb.Append("；");

                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
                    sb.Append("已重新启动资源管理器");
                }
                catch (Exception ex)
                {
                    sb.Append("重启资源管理器失败：" + ex.Message);
                }

                detail = sb.ToString();
                return del > 0;
            }
            catch (Exception ex)
            {
                detail = sb + " 修复过程出错：" + ex.Message;
                return false;
            }
        }
    }
}
