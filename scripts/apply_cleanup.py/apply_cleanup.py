from pathlib import Path
NL = chr(10)

def load(p):
    return Path(p).read_text(encoding="utf-8-sig").replace(chr(13) + NL, NL)

def save(p, t):
    Path(p).write_text(t, encoding="utf-8", newline=NL)

def cut(t, a, b):
    i = t.index(a)
    j = t.index(b, i)
    return t[:i] + t[j:]
def clean_mainform():
    p = "src/FileOrganizer/MainForm.cs"
    t = load(p)
    line = "    private LinkLabel _lnkSponsor;"
    i = t.index(line)
    j = t.index(NL, i) + 1
    t = t[:i] + t[j:]
    t = cut(t, "        // v1.0.0：托盘也能找到赞助码入口", "        // 任务栏图标变默认图标时")
    t = t.replace("        _trayMenu.Items.Add(miSponsor);" + NL, "", 1)
    t = cut(t, "    /// <summary>" + NL + "    /// v1.0.0：赞助码弹窗", "    internal void ExitApp()")
    t = cut(t, "        // v1.0.0：赞助码入口。", "        _pageRules = new Panel")
    t = cut(t, "    /// <summary>v1.0.0：赞助链接贴页签栏右侧", "    private Panel BuildHeader()")
    assert "sponsor" not in t.lower(), "sponsor left in MainForm"
    assert "赞助" not in t and "喝杯咖啡" not in t
    save(p, t)
def clean_others():
    p = "src/FileOrganizer/Program.cs"
    t = load(p)
    t = cut(t, '        if (args.Length > 0 && args[0] == "--sponsortest"', '        if (args.Length > 0 && args[0] == "--movetest")')
    assert "sponsor" not in t.lower()
    save(p, t)

    p = "src/FileOrganizer/FileOrganizer.csproj"
    t = load(p)
    t = NL.join(ln for ln in t.splitlines() if "sponsor.png" not in ln) + NL
    assert "sponsor" not in t.lower()
    save(p, t)

    p = "README.md"
    t = cut(load(p), "## 请作者喝杯咖啡", "## 版本记录")
    assert "sponsor" not in t.lower() and "赞助" not in t and "喝杯咖啡" not in t
    save(p, t)

    p = "CHANGELOG.md"
    t = load(p)
    t = NL.join(ln for ln in t.splitlines() if "喝杯咖啡" not in ln) + NL
    assert "sponsor" not in t.lower() and "赞助" not in t
    save(p, t)
def clean_assets():
    for p in ["src/FileOrganizer/sponsor.png", "docs/sponsor.png"]:
        f = Path(p)
        if f.exists():
            f.unlink()
    clean = Path("scripts/release.clean.yml").read_text(encoding="utf-8")
    assert "sponsor" not in clean.lower()
    Path(".github/workflows/release.yml").write_text(clean, encoding="utf-8", newline=NL)

clean_mainform()
clean_others()
clean_assets()
print("cleanup done")
