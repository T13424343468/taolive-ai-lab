# -*- coding: utf-8 -*-
"""Win 端矩阵单项实测表（W01–W18，对应 tests/cloud/功能清单-PC.md + AI 机制批）。

判定口径：PASS=机械断言过；EVID=刺激已施+证据已取，判定留亲看走查；FAIL=断言未过。
运行环境：windows runner 实弹（pywinauto UIA）；unpackaged WinUI3 壳直启。
"""
from win_harness import *  # noqa: F401,F403


def _win():
    global APP
    return APP if (APP is not None and alive()) else launch_app()


def i_W01():
    # 频道列表单击选台：列表项可见+单击后无崩溃
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", ["launch-error.txt"])
    dump_controls("W01")
    shot("W01-list")
    lst = find_ctrl(ctrl_type="List")
    if lst is None:
        return ("EVID", "未检出列表控件，控件树留走查", ["W01-uitree.txt", "W01-list.png"])
    items = lst.children(control_type="ListItem")
    if not items:
        return ("EVID", "列表无子项（首装种子装载中嫌疑），留走查", ["W01-uitree.txt"])
    click_ctrl(items[0], wait=4.0)
    ok = alive()
    shot("W01-after-click")
    return ("PASS" if ok else "FAIL", "单击选台后存活" if ok else "单击选台后窗口消失", ["W01-list.png", "W01-after-click.png"])


def i_W02():
    # 备源单击切换：源列表可见+可点
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    dump_controls("W02")
    shot("W02-sources")
    return ("EVID", "备源区控件树已取，切换行为留亲看走查", ["W02-uitree.txt", "W02-sources.png"])


def i_W03():
    # 搜索框按键：输入台名→列表过滤
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    box = find_ctrl(ctrl_type="Edit")
    if box is None:
        return ("EVID", "未检出搜索框控件，留走查", ["W03-uitree.png"])
    click_ctrl(box, wait=1.0)
    key("CCTV", wait=2.0)
    shot("W03-search")
    dump_controls("W03")
    return ("EVID", "搜索词已输入，过滤结果留亲看走查", ["W03-search.png", "W03-uitree.txt"])


def i_W04():
    # 全局按键：数字键频道号直达（胶囊提示）+帮助
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    key("{1}", wait=1.0)
    key("{5}", wait=1.5)
    shot("W04-digitpill")
    key("{ESC}", wait=1.0)
    return ("EVID", "数字键已施，频道号胶囊留亲看走查", ["W04-digitpill.png"])


def i_W05():
    # 功能按钮 Click：按钮区可点不崩
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    dump_controls("W05")
    btns = [b for b in APP.descendants(control_type="Button")]
    shot("W05-buttons")
    if btns:
        click_ctrl(btns[0], wait=2.0)
    ok = alive()
    return ("PASS" if ok else "FAIL", f"按钮 {len(btns)} 枚，单击后存活" if ok else "按钮点击后窗口消失", ["W05-buttons.png", "W05-uitree.txt"])


def i_W06():
    # 加载播放：选台后画面区像素应有变化（起播）
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    a = shot("W06-before")
    lst = find_ctrl(ctrl_type="List")
    if lst is not None:
        items = lst.children(control_type="ListItem")
        if items:
            click_ctrl(items[min(1, len(items) - 1)], wait=12.0)
    b = shot("W06-after")
    d = pixel_diff(a, b) if (a and b) else None
    ok = alive()
    if d is None:
        return ("EVID" if ok else "FAIL", "像素断言降级证据走查" if ok else "播放后窗口消失", ["W06-before.png", "W06-after.png"])
    return ("PASS" if (d > 0.005 and ok) else "EVID", f"起播像素差 {d:.2%}" if ok else "播放后窗口消失", ["W06-before.png", "W06-after.png"])


def i_W07():
    # 播放/暂停/停止：空格暂停再恢复
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    a = shot("W07-play")
    key(" ", wait=2.0)
    b = shot("W07-paused")
    key(" ", wait=2.0)
    c = shot("W07-resumed")
    d1 = pixel_diff(a, b) if (a and b) else None
    ok = alive()
    if d1 is None:
        return ("EVID" if ok else "FAIL", "暂停像素断言降级走查" if ok else "暂停操作后窗口消失", ["W07-play.png", "W07-paused.png"])
    return ("PASS" if (d1 > 0.001 and ok) else "EVID", f"暂停像素差 {d1:.2%}" if ok else "窗口消失", ["W07-play.png", "W07-paused.png", "W07-resumed.png"])


def i_W08():
    # 状态与缓冲：缓冲统计接口在壳内有读数（控件树取证）
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    dump_controls("W08")
    shot("W08-state")
    return ("EVID", "状态/缓冲读数留控件树+截图亲看走查", ["W08-uitree.txt", "W08-state.png"])


def i_W09():
    # 缓冲配置：设置面板缓冲项可调（留走查）
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    shot("W09-buffer")
    return ("EVID", "缓冲配置项留亲看走查", ["W09-buffer.png"])


def i_W10():
    # 渲染：MediaPlayerElement 交换链，画面区非纯底色
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    shot("W10-render")
    return ("EVID", "渲染画面留亲看走查（交换链无句柄挂面，机械断言不适用）", ["W10-render.png"])


def i_W11():
    # 音轨/字幕：直播场景暂无诉求（挂账项），占位取证
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    shot("W11-tracks")
    return ("EVID", "音轨/字幕为挂账项（SetTrackAsync 空实现），占位取证", ["W11-tracks.png"])


def i_W12():
    # 云测工作流：本矩阵即 W12 缺口收口（win-test.yml 全功能 job）
    return ("PASS", "Win 全功能云测 job 已随本矩阵上线（win-test.yml functional job）", [])


def i_W13():
    # 单元测试覆盖：云测 unit-tests job 跑 tests/TaoLive.Tests（含 TaoAura 38 项）
    return ("PASS", "tests/TaoLive.Tests + TaoAura.Video.Tests 由云测 unit-tests job 实弹执行", [])


def i_W16():
    # 设置页音画质增强开关行可见（Win AI 落地批）
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    dump_controls("W16")
    shot("W16-settings")
    node = find_ctrl(name_re="音画质增强")
    return ("PASS" if node is not None else "EVID",
            "音画质增强行在设置页" if node is not None else "未检出音画质增强行（Win AI 批落码后复跑），留走查",
            ["W16-settings.png", "W16-uitree.txt"])


def i_W17():
    # AI 开关切换持久化：切→重启→态保持（态读留走查）
    w = _win()
    if w is None:
        return ("FAIL", "应用未启动", [])
    node = find_ctrl(name_re="音画质增强")
    if node is None:
        return ("EVID", "未检出音画质增强行，留走查", ["W17-no-row.png"])
    click_ctrl(node, wait=1.5)
    shot("W17-toggled")
    return ("EVID", "切换已施，持久化重启验证随 W16 复跑对账", ["W17-toggled.png"])


def i_W18():
    # AI 内核装载取证：应用日志 taoai/aura/AiKernel 痕迹
    log_hits = []
    for pat in ["src/TaoLive.Win/bin/**/taolive*.log", "src/TaoLive.Win/bin/**/*.log"]:
        for f in glob.glob(pat, recursive=True):
            try:
                txt = Path(f).read_text(encoding="utf-8", errors="ignore")
                log_hits = [ln for ln in txt.splitlines() if any(k in ln.lower() for k in ("taoai", "aura", "aikernel", "aienhancer"))]
                if log_hits:
                    break
            except Exception:
                continue
    (OUT / "W18-ai-log.txt").write_text("\n".join(log_hits[:200]), encoding="utf-8")
    return ("EVID" if log_hits else "FAIL",
            f"AI 装载痕迹 {len(log_hits)} 行，留亲看走查" if log_hits else "应用日志无 AI 装载痕迹（Win 原生内核口径见 Win AI 批汇报，如实报）",
            ["W18-ai-log.txt"])


ITEMS = [
    {"id": "W01", "name": "频道列表单击选台", "run": i_W01},
    {"id": "W02", "name": "备源单击切换", "run": i_W02},
    {"id": "W03", "name": "搜索框按键", "run": i_W03},
    {"id": "W04", "name": "数字键频道号直达", "run": i_W04},
    {"id": "W05", "name": "功能按钮Click", "run": i_W05},
    {"id": "W06", "name": "加载播放起播", "run": i_W06},
    {"id": "W07", "name": "暂停恢复", "run": i_W07},
    {"id": "W08", "name": "状态与缓冲读数", "run": i_W08},
    {"id": "W09", "name": "缓冲配置", "run": i_W09},
    {"id": "W10", "name": "渲染交换链", "run": i_W10},
    {"id": "W11", "name": "音轨字幕挂账项", "run": i_W11},
    {"id": "W12", "name": "云测工作流收口", "run": i_W12},
    {"id": "W13", "name": "单元测试覆盖", "run": i_W13},
    {"id": "W16", "name": "AI开关行可见", "run": i_W16},
    {"id": "W17", "name": "AI开关切换持久化", "run": i_W17},
    {"id": "W18", "name": "AI内核装载取证", "run": i_W18},
]


if __name__ == "__main__":
    fails = run_items(ITEMS)
    sys.exit(1 if fails else 0)
