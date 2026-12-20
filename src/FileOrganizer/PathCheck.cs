using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FileOrganizer;

/// <summary>路径类型。WebDAV 在 Windows 上会呈现成 UNC 或映射盘，不是 URL。</summary>
public enum PathKind
{
    Empty,          // 没填
    LocalFixed,     // 本地固定盘 C:\  D:\
    LocalOther,     // 其他本地路径
    Removable,      // U 盘
    NetworkDrive,   // 映射的网络驱动器 Z:\（含挂载好的 WebDAV）
    Unc,            // \\server\share\...
    WebUrl,         // http(s):// —— 程序不支持，要提示挂载
    Bad             // 格式不对
}

/// <summary>
/// 路径可用性检查：是否存在、能不能写、是本地还是网络（含 WebDAV 挂载）。
/// 目的：执行前就知道哪个路径不通，而不是跑到一半报错。
/// </summary>
public static class PathCheck
{
    private static readonly Color ColOk = Color.FromArgb(238, 252, 240);
    private static readonly Color ColWarn = Color.FromArgb(255, 249, 224);
    private static readonly Color ColBad = Color.FromArgb(255, 234, 234);
    private static readonly Color ColNone = Color.White;

    public sealed class Result
    {
        public PathKind Kind;
        public bool Exists;
        public bool Writable;
        public string Note = "";        // 路径类型说明（本地磁盘 / 网络驱动器 / WebDAV 挂载…）
        public string Problem = "";     // 有问题时的原因

        public bool Usable => Kind != PathKind.Empty && Kind != PathKind.WebUrl
                              && Kind != PathKind.Bad && Exists;
        public bool IsNetwork => Kind == PathKind.NetworkDrive || Kind == PathKind.Unc;

        /// <summary>给用户看的一句话结论</summary>
        public string Summary
        {
            get
            {
                if (Kind == PathKind.Empty) return "未填写";
                if (Kind == PathKind.WebUrl) return Problem;
                if (Kind == PathKind.Bad) return Problem;
                if (!Exists) return Note + "，当前访问不到" + (Problem.Length > 0 ? "：" + Problem : "");
                if (!Writable) return Note + "，可访问但没有写入权限";
                return Note + "，可读可写";
            }
        }
    }

    public static Result Check(string raw)
    {
        var p = Clean(raw);
        var r = new Result();

        if (p.Length == 0)
        {
            r.Kind = PathKind.Empty;
            return r;
        }

        // 1) 直接填网址：Windows 的文件夹 API 用不了，必须让他先挂载
        if (p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            p.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            p.StartsWith("webdav://", StringComparison.OrdinalIgnoreCase) ||
            p.StartsWith("dav://", StringComparison.OrdinalIgnoreCase))
        {
            r.Kind = PathKind.WebUrl;
            r.Problem = "这是网址，程序不能直接用。请先在「此电脑 → 映射网络驱动器」把 WebDAV 挂成盘符，"
                        + "再填 Z:\\ 这样的盘符路径，或填挂载后的 \\\\服务器\\DavWWWRoot\\目录";
            return r;
        }

        // 2) UNC：\\server\share 或 WebDAV 挂载后的 \\server@SSL\DavWWWRoot\path
        if (p.StartsWith(@"\\", StringComparison.Ordinal))
        {
            r.Kind = PathKind.Unc;
            var isDav = p.IndexOf("DavWWWRoot", StringComparison.OrdinalIgnoreCase) >= 0
                        || p.IndexOf("@SSL", StringComparison.OrdinalIgnoreCase) >= 0;
            r.Note = isDav ? "WebDAV 挂载路径（网络）" : "网络路径 UNC";
        }
        else
        {
            // 3) 盘符路径
            string root = null;
            try { root = Path.GetPathRoot(p); } catch { }

            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
            {
                r.Kind = PathKind.Bad;
                r.Problem = "路径格式不对，要填完整路径，例如 D:\\下载 或 \\\\服务器\\共享";
                return r;
            }

            try
            {
                var di = new DriveInfo(root);
                switch (di.DriveType)
                {
                    case DriveType.Network:
                        r.Kind = PathKind.NetworkDrive;
                        r.Note = "网络驱动器（含挂载的 WebDAV）";
                        break;
                    case DriveType.Removable:
                        r.Kind = PathKind.Removable;
                        r.Note = "可移动磁盘";
                        break;
                    case DriveType.Fixed:
                        r.Kind = PathKind.LocalFixed;
                        r.Note = "本地磁盘";
                        break;
                    case DriveType.CDRom:
                        r.Kind = PathKind.LocalOther;
                        r.Note = "光驱（不能写入）";
                        break;
                    default:
                        r.Kind = PathKind.LocalOther;
                        r.Note = "本地路径";
                        break;
                }
            }
            catch
            {
                r.Kind = PathKind.LocalOther;
                r.Note = "本地路径";
            }
        }

        // 4) 存在性 + 可写性。网络路径不可达时这一步会等几秒，所以调用方要用异步版本。
        try
        {
            r.Exists = Directory.Exists(p);
        }
        catch (Exception ex)
        {
            r.Exists = false;
            r.Problem = ex.Message;
            return r;
        }

        if (!r.Exists) return r;

        try
        {
            // 建一个隐藏临时文件再自动删除，这是判断“能不能写”最可靠的办法
            var probe = Path.Combine(p, ".fo-wtest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            r.Writable = true;
        }
        catch (UnauthorizedAccessException)
        {
            r.Writable = false;
            r.Problem = "没有写入权限";
        }
        catch (Exception ex)
        {
            r.Writable = false;
            r.Problem = ex.Message;
        }

        return r;
    }

    /// <summary>
    /// 异步检查并给输入框染色。网络路径检查会阻塞几秒，必须放后台，否则整个界面卡住。
    /// </summary>
    public static void PaintAsync(TextBox tb, ToolTip tip, string label)
    {
        if (tb == null || tb.IsDisposed) return;

        var text = tb.Text;
        if (Clean(text).Length == 0)
        {
            tb.BackColor = ColNone;
            tip?.SetToolTip(tb, label + "：未填写");
            return;
        }

        Task.Run(() => Check(text)).ContinueWith(t =>
        {
            if (tb.IsDisposed || !tb.IsHandleCreated) return;
            try
            {
                tb.BeginInvoke((Action)(() =>
                {
                    if (tb.IsDisposed) return;
                    var r = t.Result;
                    if (r.Kind == PathKind.WebUrl || r.Kind == PathKind.Bad) tb.BackColor = ColBad;
                    else if (!r.Exists) tb.BackColor = ColBad;
                    else if (!r.Writable) tb.BackColor = ColWarn;
                    else tb.BackColor = ColOk;

                    tip?.SetToolTip(tb, label + "：" + r.Summary);
                }));
            }
            catch { }
        });
    }

    /// <summary>同步检查，用于执行前预检（已经在后台线程里跑时用这个）</summary>
    public static Result CheckNow(string path) => Check(path);

    /// <summary>去掉首尾空格和粘贴时带进来的引号</summary>
    public static string Clean(string raw)
    {
        var p = (raw ?? "").Trim();
        if (p.Length >= 2 && p[0] == '"' && p[p.Length - 1] == '"') p = p.Substring(1, p.Length - 2).Trim();
        return p;
    }
}
