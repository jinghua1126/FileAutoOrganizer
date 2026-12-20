using System;
using Microsoft.Win32;

namespace FileOrganizer;

/// <summary>
/// 开机自启开关：写当前用户的注册表 Run 项（HKCU\...\Run），不需要管理员权限。
///
/// 数据安全约定（项目历史事故后硬性要求）：
///  - 只有用户在托盘菜单里手动勾选/取消时才写真实 Run 项；
///  - 自检一律通过 UseTestKey 重定向到独立测试项，绝不碰真实键值；
///  - 读操作保持只读，判断自启是否开启。
/// </summary>
public static class AutoStart
{
    /// <summary>真实自启项名（Run 键下的 value name）</summary>
    public const string ValueName = "文件自动整理器";

    private const string RealSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // null 表示用真实键；自检时注入测试子键，所有读写都落在测试项里
    private static string _subKey = RealSubKey;
    private static string _valueName = ValueName;

    /// <summary>是否正在使用测试键（自检/诊断可读，便于断言证明没碰真实项）</summary>
    public static bool IsTestMode => !string.Equals(_subKey, RealSubKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>重定向到测试子键/测试项名，供自检使用；传 null 恢复真实键。</summary>
    public static void UseTestKey(string subKey, string valueName)
    {
        _subKey = string.IsNullOrWhiteSpace(subKey) ? RealSubKey : subKey;
        _valueName = string.IsNullOrWhiteSpace(valueName) ? ValueName : valueName;
    }

    /// <summary>恢复真实 Run 键（程序正常运行路径）</summary>
    public static void UseRealKey()
    {
        _subKey = RealSubKey;
        _valueName = ValueName;
    }

    /// <summary>当前生效的子键路径（自检用于确认沙箱重定向已生效）</summary>
    public static string CurrentSubKey => _subKey;

    /// <summary>读取开关状态：Run 项存在且非空即视为已开启（只读）</summary>
    public static bool IsEnabled()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(_subKey, false))
            {
                if (key == null) return false;
                var v = key.GetValue(_valueName) as string;
                return !string.IsNullOrWhiteSpace(v);
            }
        }
        catch { return false; }
    }

    /// <summary>读取 Run 项里的完整命令（含引号的程序路径），自检用</summary>
    public static string GetCommand()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(_subKey, false))
                return key == null ? "" : (key.GetValue(_valueName) as string ?? "");
        }
        catch { return ""; }
    }

    /// <summary>
    /// 设置开机自启。exePath 为当前程序完整路径，自动加引号防空格路径出错。
    /// enable=false 时删除该项（不存在也算成功）。返回是否成功。
    /// </summary>
    public static bool Set(bool enable, string exePath)
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(_subKey, true)
                             ?? Registry.CurrentUser.CreateSubKey(_subKey))
            {
                if (key == null) return false;
                if (enable)
                {
                    if (string.IsNullOrWhiteSpace(exePath)) return false;
                    var quoted = exePath.StartsWith("\"") ? exePath : "\"" + exePath + "\"";
                    key.SetValue(_valueName, quoted, RegistryValueKind.String);
                }
                else
                {
                    key.DeleteValue(_valueName, false);
                }
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>测试键专用：整套删掉测试子键，避免自检残留。真实键调用会被拒绝。</summary>
    public static bool CleanupTestKey()
    {
        if (!IsTestMode) return false;               // 硬闸门：真实键不允许整键删除
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(_subKey, false);
            return true;
        }
        catch { return false; }
    }
}
