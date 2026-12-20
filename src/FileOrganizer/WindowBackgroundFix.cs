using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FileOrganizer;

/// <summary>
/// 切窗口/最小化恢复后"黑一下"的根因修复（WinForms 版，做法与
/// 《修复文档-窗口切换黑屏》一致：给窗口类挂上界面底色的背景刷）。
///
/// 实测根因（--blacktest 打出来的 CLASSBRUSH）：
///   WindowsForms10.Window...)      hbr = RGB(0,0,0)  ← 纯黑刷子
///   WindowsForms10.BUTTON/EDIT/STATIC/COMBOBOX hbr = NULL（没有刷子）
/// 窗口重新露出时，系统先把客户区按"类背景刷"擦一遍再等应用重画；
/// 刷子是黑的 → 还没重画到的地方就是黑的；Tk 那种 NULL 就保持未初始化的黑。
/// 面板要画的内容多（本项目 115 个控件），重画要几百毫秒 —— 这段就是用户看见的"黑一下"。
///
/// 修法：把用到的每个窗口类的 hbrBackground 换成和界面底色一致（输入框类给白色）。
/// 这样"还没画到的空白"就只是淡底色一闪，肉眼看不出来。这是根因修复，不是盖一层东西。
///
/// 注意三条（都是踩过的坑）：
///   ★ 刷子句柄必须常驻，否则类里留下野指针，重画时直接崩 → 存 _keepBrushes。
///   ★ COLORREF 是 0x00BBGGRR，不是 RGB。
///   ★ 类是进程级共享的：同一类只设一次，设完所有同类控件一起生效。
/// </summary>
internal static class WindowBackgroundFix
{
    private const int GCLP_HBRBACKGROUND = -10;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder sb, int max);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SetClassLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetClassLongW", CharSet = CharSet.Unicode)]
    private static extern uint SetClassLong32(IntPtr hWnd, int nIndex, uint dwNewLong);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    private static readonly List<IntPtr> _keepBrushes = new List<IntPtr>();
    private static readonly Dictionary<string, Color> _applied = new Dictionary<string, Color>();

    /// <summary>类名 → 该用哪个颜色擦。输入类给白色（它们本来就是白底），其余给界面底色。</summary>
    private static Color ColorForClass(string cls, Color bg)
    {
        if (cls.IndexOf(".EDIT.", StringComparison.OrdinalIgnoreCase) >= 0) return Color.White;
        if (cls.IndexOf(".COMBOBOX.", StringComparison.OrdinalIgnoreCase) >= 0) return Color.White;
        return bg;
    }

    /// <summary>
    /// 给窗口树里出现的每个窗口类挂背景刷。控件都建好之后调用（要有句柄可取类名）。
    /// 返回 "类名=RGB(...)" 列表，供自检打印。
    /// </summary>
    public static List<string> Apply(Control root, Color bg)
    {
        var result = new List<string>();
        if (root == null) return result;

        var classes = new HashSet<string>(StringComparer.Ordinal);
        void Walk(Control c)
        {
            if (c.IsHandleCreated && classes.Add(GetClassNameOf(c.Handle)))
            {
                // 记录类名即可，稍后统一设置
            }
            foreach (Control k in c.Controls) Walk(k);
        }
        Walk(root);

        foreach (var cls in classes)
        {
            Color want = ColorForClass(cls, bg);
            if (_applied.TryGetValue(cls, out Color had) && had.ToArgb() == want.ToArgb())
            {
                result.Add(cls + "=已是RGB(" + want.R + "," + want.G + "," + want.B + ")");
                continue;
            }

            // 拿这个类随便一个控件句柄来设；用控件树里的第一个
            IntPtr hwnd = FindHandleOfClass(root, cls);
            if (hwnd == IntPtr.Zero) continue;

            uint colorref = (uint)((want.B << 16) | (want.G << 8) | want.R);   // 0x00BBGGRR
            IntPtr brush = CreateSolidBrush(colorref);
            if (brush == IntPtr.Zero) continue;
            _keepBrushes.Add(brush);      // 句柄常驻，绝不释放

            if (IntPtr.Size == 8) SetClassLongPtr64(hwnd, GCLP_HBRBACKGROUND, brush);
            else SetClassLong32(hwnd, GCLP_HBRBACKGROUND, (uint)brush.ToInt64());

            _applied[cls] = want;
            result.Add(cls + "=RGB(" + want.R + "," + want.G + "," + want.B + ")");
        }
        return result;
    }

    private static IntPtr FindHandleOfClass(Control root, string cls)
    {
        if (root.IsHandleCreated && GetClassNameOf(root.Handle) == cls) return root.Handle;
        foreach (Control k in root.Controls)
        {
            IntPtr h = FindHandleOfClass(k, cls);
            if (h != IntPtr.Zero) return h;
        }
        return IntPtr.Zero;
    }

    private static string GetClassNameOf(IntPtr hwnd)
    {
        var sb = new System.Text.StringBuilder(256);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }
}
