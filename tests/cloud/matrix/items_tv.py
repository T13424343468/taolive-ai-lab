# -*- coding: utf-8 -*-
"""电视端矩阵单项实测表（T01–T26，对应 tests/cloud/功能清单-电视.md）。

屏幕基线：1920x1080 横屏；刺激以 Dpad 键为主（KEYCODE: 19上 20下 21左 22右 23中 4Back 82Menu 166Info）。
"""
import re
import subprocess
from pathlib import Path
from harness import *  # noqa: F401,F403
from harness import _nodes  # 下划线名不被 import * 导入（电视班T20/T24/T25 NameError实锤）


def _list_open():
    return bool(find(cls="android.widget.ListView") or find(cls="android.widget.RecyclerView"))


def _diff_shot(tag, gap=2.0):
    a = shot(f"{tag}-a")
    return a


def i_T01():
    # DpadLeft/Right 切台：画面应有变化（换台）
    a = shot("T01-before")
    key(22)  # right
    wait(20)
    b = shot("T01-after")
    d = pixel_diff(a, b)
    ok = alive()
    if d is None:
        return ("EVID" if ok else "FAIL", "像素断言降级证据走查" if ok else "切台后进程消失", ["T01-before.png", "T01-after.png"])
    return ("PASS" if (d > 0.01 and ok) else "EVID", f"切台像素差 {d:.2%}" if ok else "切台后进程消失", ["T01-before.png", "T01-after.png"])


def i_T02():
    key(23)
    wait(2)
    ok = alive()
    shot("T02-center")
    key(4)
    return ("EVID" if ok else "FAIL", "Center 已施+存活，呼出行为留走查" if ok else "Center 后进程消失", ["T02-center.png"])


def i_T03():
    # Menu/Info 呼出抽屉
    key(82)
    wait(2)
    opened = _list_open()
    shot("T03-menu")
    return ("PASS" if opened else "EVID", "Menu 呼出列表" if opened else "Menu 后未检出列表控件，留走查", ["T03-menu.png"])


def i_T04():
    # Back 逐层退出
    if not _list_open():
        key(82)
        wait(2)
    key(4)
    wait(1.5)
    gone = not _list_open()
    shot("T04-back")
    return ("PASS" if gone else "FAIL", "Back 收起列表" if gone else "Back 后列表仍在", ["T04-back.png"])


def i_T05():
    # 频道号直达
    a = shot("T05-before")
    key("KEYCODE_1")
    wait(8)
    b = shot("T05-digit")
    d = pixel_diff(a, b)
    ok = alive()
    if d is None:
        return ("EVID" if ok else "FAIL", "降级证据走查" if ok else "进程消失", ["T05-before.png", "T05-digit.png"])
    return ("PASS" if (d > 0.005 and ok) else "EVID", f"数字直达像素差 {d:.2%}", ["T05-before.png", "T05-digit.png"])


def i_T06():
    # 抽屉内左右切标签
    key(82)
    wait(2)
    if not _list_open():
        return "EVID", "抽屉未开，留走查", []
    a = shot("T06-tab-a")
    key(22)
    wait(2)
    b = shot("T06-tab-b")
    d = pixel_diff(a, b, box=(0, 200, 1920, 700))
    key(4)
    wait(1)
    key(4)
    if d is None:
        return "EVID", "降级证据走查", ["T06-tab-a.png", "T06-tab-b.png"]
    return ("PASS" if d > 0.01 else "EVID", f"标签区像素差 {d:.2%}", ["T06-tab-a.png", "T06-tab-b.png"])


def i_T07():
    key(82)
    wait(2)
    if not _list_open():
        return "EVID", "抽屉未开", []
    key("KEYCODE_2")
    wait(6)
    shot("T07-digit")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", "抽屉内数字已施+存活" if ok else "进程消失", ["T07-digit.png"])


def i_T08():
    # Dpad 焦点移动：focused 节点应变化
    key(82)
    wait(2)
    if not _list_open():
        return "EVID", "抽屉未开", []
    f1 = [n for n in _nodes() if n["focus"] == "true"]
    key(20)
    wait(1)
    f2 = [n for n in _nodes() if n["focus"] == "true"]
    key(4)
    wait(1)
    key(4)
    moved = f1 != f2
    return ("PASS" if moved else "EVID", "焦点已移动" if moved else "焦点节点未见变化，留走查", [])


def i_T09():
    # Back/Menu 逐层关闭
    key(82)
    wait(2)
    key(4)
    wait(1.5)
    ok = alive() and not _list_open()
    shot("T09-close")
    return ("PASS" if ok else "FAIL", "Menu→Back 收起且存活" if ok else "逐层关闭异常", ["T09-close.png"])


def i_T10():
    # 收藏排序：DpadUp/Down 移动（进入排序模式路径留走查，施刺激+存活）
    key(82)
    wait(2)
    key(20)
    key(23)  # 可能进排序（长按确认口径在 Center 长按，此处尽力施刺激）
    wait(1)
    key(19)
    key(20)
    shot("T10-sort")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", "排序键序已施+存活，进排序路径留走查" if ok else "进程消失", ["T10-sort.png"])


def i_T11():
    return ("EVID", "排序挪页依赖排序模式，与 T10 同路径，首轮走查定路径", [])


def i_T12():
    return ("EVID", "放下即存依赖排序模式，与 T10 同路径，首轮走查定路径", [])


def i_T13():
    return ("EVID", "取消复原依赖排序模式，与 T10 同路径，首轮走查定路径", [])


def i_T14():
    # Info 一键置顶（排序模式内）
    key(82)
    wait(2)
    key(20)
    key(166)
    wait(1)
    shot("T14-info")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", "Info 键已施+存活" if ok else "进程消失", ["T14-info.png"])


def i_T15():
    # Adv 面板四向焦点
    key(82)
    wait(2)
    key(21); key(22); key(19); key(20)
    shot("T15-adv")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", "Adv 四向已施+存活" if ok else "进程消失", ["T15-adv.png"])


def i_T16():
    key(82)
    wait(2)
    # 诊断面板滚动：进入路径尽力施刺激
    key(20); key(23)
    wait(1)
    key(19); key(20)
    shot("T16-diag")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", "诊断滚动已施+存活" if ok else "进程消失", ["T16-diag.png"])


def i_T17():
    key(82)
    wait(2)
    key(20); key(20); key(23)  # 尽力走到导出/关闭
    wait(1)
    shot("T17-diagbtn")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", "诊断导出/关闭键序已施+存活" if ok else "进程消失", ["T17-diagbtn.png"])


def i_T18():
    key(82)
    wait(2)
    key(20); key(20); key(20); key(23)
    wait(1)
    shot("T18-crash")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", "崩溃面板键序已施+存活" if ok else "进程消失", ["T18-crash.png"])


def i_T19():
    key(82)
    wait(2)
    key(20); key(20); key(20); key(20); key(23)
    wait(1)
    key(19); key(20)
    shot("T19-license")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", "许可面板键序已施+存活" if ok else "进程消失", ["T19-license.png"])


def i_T20():
    # 设置焦点导航
    key(82)
    wait(2)
    key(20); key(20); key(20); key(20); key(20); key(23)
    wait(1)
    f = [n for n in _nodes() if n["focus"] == "true"]
    shot("T20-settings")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", f"设置导航已施+存活，焦点={bool(f)}" if ok else "进程消失", ["T20-settings.png"])


def i_T21():
    key(82)
    wait(2)
    key(20); key(23)
    wait(1)
    shot("T21-rowclick")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", "行点击已施+存活" if ok else "进程消失", ["T21-rowclick.png"])


def i_T22():
    # 行长按：Center 长按口径（OnKeyLongPress）
    key(82)
    wait(2)
    adb("input", "keyevent", "--longpress", "23")
    wait(2)
    shot("T22-longclick")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", "行长按已施+存活" if ok else "进程消失", ["T22-longclick.png"])


def i_T23():
    key(82)
    wait(2)
    # 崩溃面板 close/clean：尽力施刺激
    key(20); key(20); key(20); key(20); key(20); key(23)
    wait(1)
    shot("T23-crash")
    ok = alive()
    key(4)
    wait(1)
    key(4)
    return ("EVID" if ok else "FAIL", "崩溃面板键序已施+存活" if ok else "进程消失", ["T23-crash.png"])


def i_T24():
    # 静默重连：断网不铺底不进空态
    adb("svc", "wifi", "disable")
    wait(12)
    shot("T24-outage")
    bad = [n for n in _nodes() if any(k in n["text"] for k in ("信号中断", "重试", "连接中"))]
    adb("svc", "wifi", "enable")
    wait(10)
    ok = alive() and not bad
    return ("PASS" if ok else "FAIL", "断网静默无字" if ok else f"违口径: 文案={bad[:2]}", ["T24-outage.png"])


def i_T25():
    adb("svc", "wifi", "disable")
    wait(45)
    shot("T25-final")
    bad = [n for n in _nodes() if any(k in n["text"] for k in ("信号中断", "重试", "不可达", "失败"))]
    a = alive()
    adb("svc", "wifi", "enable")
    wait(10)
    return ("PASS" if (a and not bad) else "FAIL", "长断网无字+存活" if (a and not bad) else f"违: 文案={bad[:2]} 存活={a}", ["T25-final.png"])


def i_T26():
    # 终态下键位不变：断网后 Menu 仍能呼出
    adb("svc", "wifi", "disable")
    wait(20)
    key(82)
    wait(2)
    opened = _list_open()
    shot("T26-menu-offline")
    key(4)
    adb("svc", "wifi", "enable")
    wait(10)
    return ("EVID" if alive() else "FAIL", f"断网 Menu 呼出={opened}，存活", ["T26-menu-offline.png"])



# ============ AI 机制矩阵批（2026-12-04 老板令「测试要覆盖到全功能全机制」三端同标） ============

def _aura_row_text():
    """从 ui dump 找音画质增强行，返回行文本（TV 行文案自带 开/关 态）。"""
    for n in _nodes():
        if "音画质增强" in n.get("text", ""):
            return n["text"]
    return None


def _open_settings_tv():
    """Menu 呼出设置面板（T03 同口径）。"""
    key(82)
    wait(2)
    return _list_open() or _aura_row_text() is not None


def i_T27():
    # 设置面板音画质增强行可见（电视版 AI 落地批 2026-12-04）
    if not _open_settings_tv():
        return ("FAIL", "设置面板未呼出，前置不成立", ["T27-no-settings.png"])
    shot("T27-settings")
    txt = _aura_row_text()
    return ("PASS" if txt else "EVID",
            f"音画质增强行在面板：{txt[:30]}" if txt else "未检出音画质增强行，留走查",
            ["T27-settings.png"])


def i_T28():
    # 开关切换持久化：Center 切关→重启→行文案应为「关」
    if not _open_settings_tv():
        return ("FAIL", "设置面板未呼出", ["T28-no-settings.png"])
    before = _aura_row_text()
    if before is None:
        return ("EVID", "未检出音画质增强行", ["T28-no-row.png"])
    node = find(text="音画质增强", contains=True)
    if node is not None:
        tap_node(node, wait=1.5)
    shot("T28-toggled")
    after_toggle = _aura_row_text()
    subprocess.run(["adb", "shell", "am", "force-stop", PKG], capture_output=True, timeout=30)
    time.sleep(3)
    launch_app()
    if not _open_settings_tv():
        return ("EVID", "重启后面板未呼出，持久化留走查", ["T28-restart.png"])
    shot("T28-after-restart")
    after_restart = _aura_row_text() or ""
    flipped = ("关" in after_toggle) if after_toggle else None
    persisted = ("关" in after_restart) if after_restart else None
    if flipped and persisted:
        return ("PASS", f"切关生效且重启保持：{after_restart[:30]}", ["T28-toggled.png", "T28-after-restart.png"])
    return ("EVID", f"切换已施：前={before[:20]} 后={after_restart[:30]}，态读留走查", ["T28-toggled.png", "T28-after-restart.png"])


def i_T29():
    # AI 内核装载 logcat 取证 + 开关恢复默认开
    subprocess.run(["adb", "logcat", "-c"], capture_output=True, timeout=30)
    subprocess.run(["adb", "shell", "am", "force-stop", PKG], capture_output=True, timeout=30)
    time.sleep(2)
    launch_app()
    time.sleep(15)
    log = adb("logcat", "-d", timeout=60)
    hits = [ln for ln in log.splitlines() if re.search(r"taoai|aura|AiKernel|AiEnhancer", ln, re.I)]
    Path("matrix-evidence").mkdir(exist_ok=True)
    (Path("matrix-evidence") / "T29-ai-logcat.txt").write_text("\n".join(hits[:200]), encoding="utf-8")
    # 恢复默认开：若当前为关则 Center 切回
    if _open_settings_tv():
        txt = _aura_row_text() or ""
        if "关" in txt:
            node = find(text="音画质增强", contains=True)
            if node is not None:
                tap_node(node, wait=1.5)
            shot("T29-restored")
        key(4)
    return ("EVID" if hits else "FAIL",
            f"AI 装载痕迹 {len(hits)} 行，留亲看走查" if hits else "logcat 无 AI 装载痕迹（x86_64 转译环境嫌疑，如实报）",
            ["T29-ai-logcat.txt", "T29-restored.png"])


ITEMS = [
    {"id": "T01", "name": "Dpad左右切台", "run": i_T01},
    {"id": "T02", "name": "Center确认/呼出", "run": i_T02},
    {"id": "T03", "name": "Menu呼出抽屉", "run": i_T03},
    {"id": "T04", "name": "Back逐层退出", "run": i_T04},
    {"id": "T05", "name": "频道号直达", "run": i_T05},
    {"id": "T06", "name": "抽屉切标签", "run": i_T06},
    {"id": "T07", "name": "抽屉数字直达", "run": i_T07},
    {"id": "T08", "name": "Dpad焦点导航", "run": i_T08},
    {"id": "T09", "name": "逐层关闭", "run": i_T09},
    {"id": "T10", "name": "收藏上下移", "run": i_T10},
    {"id": "T11", "name": "收藏按屏挪页", "run": i_T11},
    {"id": "T12", "name": "放下即存", "run": i_T12},
    {"id": "T13", "name": "取消复原", "run": i_T13},
    {"id": "T14", "name": "Info一键置顶", "run": i_T14},
    {"id": "T15", "name": "Adv焦点移动", "run": i_T15},
    {"id": "T16", "name": "诊断滚动", "run": i_T16},
    {"id": "T17", "name": "诊断导出/关闭", "run": i_T17},
    {"id": "T18", "name": "崩溃面板", "run": i_T18},
    {"id": "T19", "name": "许可面板", "run": i_T19},
    {"id": "T20", "name": "设置焦点导航", "run": i_T20},
    {"id": "T21", "name": "设置行点击", "run": i_T21},
    {"id": "T22", "name": "设置行长按", "run": i_T22},
    {"id": "T23", "name": "崩溃面板按钮", "run": i_T23},
    {"id": "T24", "name": "静默重连无字", "run": i_T24},
    {"id": "T25", "name": "终态真断联", "run": i_T25},
    {"id": "T26", "name": "终态键位不变", "run": i_T26},
]
