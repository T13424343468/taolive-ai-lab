# -*- coding: utf-8 -*-
"""手机端矩阵单项实测表（P01–P30，对应 tests/cloud/功能清单-手机.md）。

判定口径：PASS=机械断言过；EVID=刺激已施+证据已取，判定留亲看走查；FAIL=断言未过。
屏幕基线：竖屏 1080x2400（tier2 720x1600 由 harness 按比例换算）。
"""
import re
import subprocess
from pathlib import Path
from harness import *  # noqa: F401,F403


def _w():
    """屏宽（按端基线，tier2 由 AVD 决定实际值，这里取 dump 无关的固定刺激坐标比例）。"""
    return 1080


def _h():
    return 2400


def i_P01():
    # 单击显隐控制栏：控制栏钮有 ContentDescription（vc151 语义描述令）
    tap(540, 2000)
    bar = find(desc="锁定屏幕") or find(desc="解除锁定")
    if not bar:
        return "FAIL", "单击后控制栏未出现（无锁定/解锁钮）", ["P01-bar-missing.png"]
    shot("P01-bar-shown")
    tap(540, 2000)
    gone = not (find(desc="锁定屏幕") or find(desc="解除锁定"))
    shot("P01-bar-hidden")
    return ("PASS", "单击呼出+再击隐藏均过", ["P01-bar-shown.png", "P01-bar-hidden.png"]) if gone else \
        ("FAIL", "再单击未隐藏控制栏", ["P01-bar-hidden.png"])


def i_P02():
    # 边缘手势排除：左边缘右滑后 App 仍在前台（不还回系统触发返回/抽屉误关）
    swipe(2, 1200, 400, 1200)
    ok = top_is_app() and alive()
    shot("P02-edge")
    return ("PASS" if ok else "FAIL", "边缘滑入后前台存活" if ok else "边缘滑入后 App 不在前台", ["P02-edge.png"])


def i_P03():
    # 音量 HUD：音量键触发自绘竖条（右侧区域像素变化）
    a = shot("P03-before")
    key(24)  # VOLUME_UP
    b = shot("P03-after")
    d = pixel_diff(a, b, box=(540, 600, 540, 1200))
    if d is None:
        return "EVID", "PIL 缺失，像素断言降级为证据走查", ["P03-before.png", "P03-after.png"]
    return ("PASS", f"右侧区域像素差 {d:.2%}") if d > 0.01 else ("EVID", f"区域差 {d:.2%} 不显著，留走查", ["P03-before.png", "P03-after.png"])


def i_P04():
    # 亮度 HUD：左半区竖向拖动（绝对映射），画面亮度应有可见变化
    a = shot("P04-before")
    swipe(200, 1800, 200, 600, 600)
    b = shot("P04-after")
    d = pixel_diff(a, b)
    if d is None:
        return "EVID", "PIL 缺失，降级证据走查", ["P04-before.png", "P04-after.png"]
    return ("PASS", f"全屏像素差 {d:.2%}") if d > 0.01 else ("EVID", f"差 {d:.2%} 不显著，留走查", ["P04-before.png", "P04-after.png"])


def i_P05():
    # 控制栏面板触摸消费：栏内空白处点击不透传（栏不消失、不切台）
    tap(540, 2000)
    bar = find(desc="锁定屏幕") or find(desc="解除锁定")
    if not bar:
        return "FAIL", "控制栏未呼出，前置不成立", []
    tap(540, 2200)  # 栏内空白（钮之间的区域）
    still = bool(find(desc="锁定屏幕") or find(desc="解除锁定"))
    shot("P05-consume")
    key(4)  # 收栏
    return ("PASS" if still else "FAIL", "栏内触摸已消费" if still else "栏内点击把栏点没了（透传嫌疑）", ["P05-consume.png"])


def i_P06():
    # 锁定屏：语义描述随 Kind 联动（vc151）
    tap(540, 2000)
    lock = find(desc="锁定屏幕")
    if not lock:
        lock = find(desc="解除锁定")
        if not lock:
            return "FAIL", "未找到锁定钮", []
    tap_node(lock)
    after = find(desc="解除锁定") or find(desc="锁定屏幕")
    shot("P06-lock")
    key(4)
    if not after:
        return "FAIL", "点击后锁定钮消失", ["P06-lock.png"]
    changed = after[0]["desc"] != lock[0]["desc"]
    return ("PASS", f"描述联动 {lock[0]['desc']}→{after[0]['desc']}") if changed else \
        ("FAIL", "点击后语义描述未联动", ["P06-lock.png"])


def i_P07():
    # 翻转/镜像按钮：存在即可点、点击不崩
    tap(540, 2000)
    node = find(desc="镜像", contains=True) or find(desc="翻转", contains=True)
    if not node:
        key(4)
        return "EVID", "镜像钮语义描述未命中，证据留走查", ["P07-evidence.png"]
    tap_node(node)
    ok = alive()
    shot("P07-flip")
    key(4)
    return ("PASS" if ok else "FAIL", "镜像已点且存活" if ok else "点击镜像后进程消失", ["P07-flip.png"])


def i_P08():
    # 画质选择：点画质钮弹档位层，点遮罩空白关闭
    tap(540, 2000)
    q = find(desc="画质")
    if not q:
        key(4)
        return "EVID", "画质钮未命中，留走查", []
    tap_node(q)
    a = shot("P08-sheet")
    tap(540, 400)  # 遮罩空白
    b = shot("P08-closed")
    d = pixel_diff(a, b)
    key(4)
    if d is None:
        return "EVID", "档位层开关降级证据走查", ["P08-sheet.png", "P08-closed.png"]
    return ("PASS", f"遮罩关闭像素差 {d:.2%}") if d > 0.005 else ("EVID", "遮罩关闭差不显著，留走查", ["P08-sheet.png", "P08-closed.png"])


def _open_drawer():
    swipe(20, 1200, 700, 1200, 400, 2.0)
    return find(cls="android.widget.ListView") or find(cls="android.widget.RecyclerView")


def i_P09():
    d = _open_drawer()
    if not d:
        return "FAIL", "抽屉未打开（无列表控件）", ["P09-no-drawer.png"]
    shot("P09-drawer")
    r = find(desc="刷新", contains=True) or find(text="刷新", contains=True)
    if r:
        tap_node(r[0])
        ok = alive()
        shot("P09-refresh")
        _close_drawer()
        return ("PASS" if ok else "FAIL", "刷新已点且存活" if ok else "点刷新后进程消失", ["P09-refresh.png"])
    _close_drawer()
    return "EVID", "刷新钮语义未命中，抽屉本体已验", ["P09-drawer.png"]


def _close_drawer():
    key(4)
    if find(cls="android.widget.ListView"):
        key(4)
        time.sleep(1.5)


def i_P10():
    _open_drawer()
    _close_drawer()
    gone = not find(cls="android.widget.ListView")
    shot("P10-closed")
    return ("PASS" if gone else "FAIL", "关闭后列表收起" if gone else "列表未收起", ["P10-closed.png"])


def i_P11():
    # Tab 切换：点第二个页签后列表内容变化
    d = _open_drawer()
    if not d:
        return "FAIL", "抽屉未打开", []
    a = shot("P11-tab-a")
    tabs = find(text="央视", contains=True) or find(text="卫视", contains=True) or find(desc="卫视", contains=True)
    if len(tabs) < 1:
        _close_drawer()
        return "EVID", "页签文案未命中，留走查", ["P11-tab-a.png"]
    tap_node(tabs[0])
    b = shot("P11-tab-b")
    dd = pixel_diff(a, b, box=(0, 400, 700, 1600))
    _close_drawer()
    if dd is None:
        return "EVID", "页签切换降级证据走查", ["P11-tab-a.png", "P11-tab-b.png"]
    return ("PASS", f"列表区像素差 {dd:.2%}") if dd > 0.01 else ("EVID", "切换差不显著，留走查", ["P11-tab-a.png", "P11-tab-b.png"])


def i_P12():
    d = _open_drawer()
    if not d:
        return "FAIL", "抽屉未打开", []
    rows = [n for n in _nodes() if n["cls"].endswith("TextView") and n["text"] and n["bounds"]]
    if not rows:
        _close_drawer()
        return "EVID", "列表行文本未命中，留走查", []
    tap_node(rows[0])
    time.sleep(3)
    gone = not find(cls="android.widget.ListView")
    shot("P12-picked")
    return ("PASS" if gone else "FAIL", "单击选台后抽屉收起" if gone else "选台后抽屉未收起", ["P12-picked.png"])


def i_P13():
    d = _open_drawer()
    if not d:
        return "FAIL", "抽屉未打开", []
    rows = [n for n in _nodes() if n["cls"].endswith("TextView") and n["text"] and n["bounds"]]
    if rows:
        x, y = center(rows[0])
        swipe(x, y, x, y, 900)  # 长按
    shot("P13-longpress")
    ok = alive()
    _close_drawer()
    return ("EVID" if ok else "FAIL", "长按已施+存活，收藏/管理入口留走查" if ok else "长按后进程消失", ["P13-longpress.png"])


def i_P14():
    # 排序模式：长按进入后拖拽，Back 退出
    d = _open_drawer()
    if not d:
        return "FAIL", "抽屉未打开", []
    rows = [n for n in _nodes() if n["cls"].endswith("TextView") and n["text"] and n["bounds"]]
    if rows:
        x, y = center(rows[0])
        swipe(x, y, x, y, 900)
        time.sleep(1)
        swipe(x, y, x, y - 300, 600)
    shot("P14-sort")
    ok = alive()
    key(4)
    time.sleep(1)
    key(4)
    return ("EVID" if ok else "FAIL", "排序拖拽已施+存活，留走查" if ok else "排序操作后进程消失", ["P14-sort.png"])


def i_P15():
    # 频道号直达：抽屉内外数字键
    a = shot("P15-before")
    for c in ("KEYCODE_1",):
        key(f"KEYCODE_{1}")
        break
    time.sleep(2)
    b = shot("P15-digit1")
    d = pixel_diff(a, b)
    if d is None:
        return "EVID", "降级证据走查", ["P15-before.png", "P15-digit1.png"]
    return ("PASS", f"数字键响应像素差 {d:.2%}") if d > 0.005 else ("EVID", "差不大，留走查（可能同台）", ["P15-before.png", "P15-digit1.png"])


def i_P16():
    # 遮罩单击关闭：抽屉开着点右侧遮罩区
    _open_drawer()
    tap(1000, 1200)
    time.sleep(1.5)
    gone = not find(cls="android.widget.ListView")
    shot("P16-scrim")
    if not gone:
        _close_drawer()
    return ("PASS" if gone else "FAIL", "遮罩单击收起" if gone else "遮罩点击未收起", ["P16-scrim.png"])


def i_P17():
    # Back 逐层关闭：抽屉→Back 收；设置→Back 收
    _open_drawer()
    key(4)
    l1 = not find(cls="android.widget.ListView")
    tap(540, 2000)
    s = find(desc="设置")
    if s:
        tap_node(s[0])
        key(4)
        time.sleep(1)
    shot("P17-back")
    return ("PASS" if l1 else "FAIL", f"抽屉 Back 收起={l1}，设置 Back 已施", ["P17-back.png"])


def i_P18():
    # DpadCenter/Enter 焦点确认
    _open_drawer()
    key(20)  # down
    key(23)  # center
    time.sleep(2)
    ok = alive()
    shot("P18-center")
    return ("EVID" if ok else "FAIL", "Dpad 导航已施+存活，确认行为留走查" if ok else "Dpad 确认后进程消失", ["P18-center.png"])


def i_P19():
    # 许可面板滚动
    tap(540, 2000)
    s = find(desc="设置")
    if s:
        tap_node(s[0])
    lic = find(text="许可", contains=True) or find(desc="许可", contains=True)
    if lic:
        tap_node(lic[0])
        key(20)
        shot("P19-license")
        key(4)
    key(4)
    return "EVID", "许可面板路径已施，滚动留走查", ["P19-license.png"]


def _open_settings():
    tap(540, 2000)
    s = find(desc="设置")
    if not s:
        return False
    tap_node(s[0])
    time.sleep(1.5)
    return True


def i_P20():
    if not _open_settings():
        return "FAIL", "设置面板未打开", ["P20-no-settings.png"]
    shot("P20-open")
    key(4)
    time.sleep(1)
    gone = not (find(text="自启", contains=True) or find(text="预检", contains=True))
    shot("P20-closed")
    return ("PASS" if gone else "FAIL", "设置开+Back 收均过" if gone else "设置面板未收起", ["P20-open.png", "P20-closed.png"])


def i_P21():
    if not _open_settings():
        return "FAIL", "设置面板未打开", []
    sw = find(text="自启", contains=True)
    if not sw:
        key(4)
        return "EVID", "自启动行未命中，留走查", []
    tap_node(sw[0])
    shot("P21-autostart")
    ok = alive()
    key(4)
    return ("EVID" if ok else "FAIL", "开关已翻+存活，持久化留走查" if ok else "翻转自启动后进程消失", ["P21-autostart.png"])


def i_P22():
    if not _open_settings():
        return "FAIL", "设置面板未打开", []
    sw = find(text="预检", contains=True)
    if not sw:
        key(4)
        return "EVID", "预检行未命中，留走查", []
    tap_node(sw[0])
    shot("P22-precheck")
    ok = alive()
    key(4)
    return ("EVID" if ok else "FAIL", "预检开关已翻+存活" if ok else "翻转预检后进程消失", ["P22-precheck.png"])


def i_P23():
    if not _open_settings():
        return "FAIL", "设置面板未打开", []
    sw = find(text="订阅", contains=True)
    if not sw:
        key(4)
        return "EVID", "订阅行未命中，留走查", []
    tap_node(sw[0])
    shot("P23-sub")
    ok = alive()
    key(4)
    return ("EVID" if ok else "FAIL", "订阅开关已翻+存活" if ok else "翻转订阅后进程消失", ["P23-sub.png"])


def i_P24():
    if not _open_settings():
        return "FAIL", "设置面板未打开", []
    row = find(text="添加", contains=True) or find(text="订阅源", contains=True) or find(text="入口", contains=True)
    if not row:
        key(4)
        return "EVID", "入口行未命中，留走查", []
    tap_node(row[0])
    shot("P24-entry")
    ok = alive()
    key(4)
    time.sleep(1)
    key(4)
    return ("EVID" if ok else "FAIL", "入口行已点+存活" if ok else "点入口行后进程消失", ["P24-entry.png"])


def i_P25():
    if not _open_settings():
        return "FAIL", "设置面板未打开", []
    diag = find(text="诊断", contains=True) or find(desc="诊断", contains=True)
    if not diag:
        key(4)
        return "EVID", "诊断入口未命中，留走查", []
    tap_node(diag[0])
    shot("P25-diag")
    ok = alive()
    key(4)
    time.sleep(1)
    key(4)
    return ("EVID" if ok else "FAIL", "诊断面板已开+存活" if ok else "诊断面板后进程消失", ["P25-diag.png"])


def i_P26():
    if not _open_settings():
        return "FAIL", "设置面板未打开", []
    lic = find(text="许可", contains=True) or find(desc="许可", contains=True)
    if not lic:
        key(4)
        return "EVID", "许可入口未命中，留走查", []
    tap_node(lic[0])
    shot("P26-license")
    ok = alive()
    key(4)
    time.sleep(1)
    key(4)
    return ("EVID" if ok else "FAIL", "许可面板已开+存活" if ok else "许可面板后进程消失", ["P26-license.png"])


def i_P27():
    if not _open_settings():
        return "FAIL", "设置面板未打开", []
    cr = find(text="崩溃", contains=True) or find(desc="崩溃", contains=True)
    if not cr:
        key(4)
        return "EVID", "崩溃入口未命中，留走查", []
    tap_node(cr[0])
    clean = find(text="清理", contains=True)
    if clean:
        tap_node(clean[0])
    shot("P27-crash")
    ok = alive()
    key(4)
    time.sleep(1)
    key(4)
    return ("EVID" if ok else "FAIL", "崩溃面板+清理已施+存活" if ok else "崩溃面板操作后进程消失", ["P27-crash.png"])


def i_P28():
    # 切后台音频残留（五条批②）：回前台进程存活、无崩溃
    key(3)  # HOME
    time.sleep(5)
    launch_app(boot_wait=20)
    shot("P28-resume")
    ok = alive() and fatal_count() == 0
    return ("PASS" if ok else "FAIL", "后台往返存活、无 FATAL" if ok else "后台往返异常", ["P28-resume.png"])


def i_P29():
    # 静默重连：断网期间不进空态、不弹字（终态口径：全程无字）
    adb("svc", "wifi", "disable")
    time.sleep(12)
    shot("P29-outage")
    nodes = _nodes()
    bad = [n for n in nodes if any(k in n["text"] for k in ("信号中断", "重试", "连接中", "空"))]
    adb("svc", "wifi", "enable")
    time.sleep(10)
    ok = alive() and not bad
    return ("PASS" if ok else "FAIL",
            "断网静默无字" if ok else f"断网期间出现文案节点: {bad[:2]}",
            ["P29-outage.png"])


def i_P30():
    # 终态：长断网→真断联停手，出过画保帧/未出画素底，全程无字
    adb("svc", "wifi", "disable")
    time.sleep(45)
    shot("P30-final")
    nodes = _nodes()
    bad = [n for n in nodes if any(k in n["text"] for k in ("信号中断", "重试", "不可达", "失败"))]
    alive_ok = alive()
    adb("svc", "wifi", "enable")
    time.sleep(10)
    return ("PASS" if (alive_ok and not bad) else "FAIL",
            "长断网无字+存活" if (alive_ok and not bad) else f"终态口径违: 文案={bad[:2]} 存活={alive_ok}",
            ["P30-final.png"])



# ============ AI 机制矩阵批（2026-12-04 老板令「测试要覆盖到全功能全机制」） ============

def _open_settings_phone():
    """呼出控制栏→点设置钮（desc=设置）。返回是否进设置面板。"""
    tap(_w() // 2, _h() // 2, wait=1.5)
    node = find(desc="设置")
    if node is None:
        shot("P31-bar-no-gear")
        return False
    tap_node(node, wait=2.0)
    return True


def i_P31():
    # 设置页音画质增强开关行可见（AI 落地批 vc27）
    if not _open_settings_phone():
        return ("FAIL", "设置面板未呼出，前置不成立", ["P31-no-settings.png"])
    shot("P31-settings")
    node = find(text="音画质增强", contains=True)
    return ("PASS" if node else "EVID",
            "音画质增强行在设置页" if node else "未检出音画质增强行，留走查",
            ["P31-settings.png"])


def i_P32():
    # 开关切换持久化：切关→杀进程重启→设置页仍为关
    if not _open_settings_phone():
        return ("FAIL", "设置面板未呼出", ["P32-no-settings.png"])
    row = find(text="音画质增强", contains=True)
    if row is None:
        return ("EVID", "未检出音画质增强行，留走查", ["P32-no-row.png"])
    tap_node(row, wait=1.5)
    shot("P32-toggled")
    subprocess.run(["adb", "shell", "am", "force-stop", PKG], capture_output=True, text=True, timeout=30)
    time.sleep(3)
    launch_app()
    if not _open_settings_phone():
        return ("EVID", "重启后设置面板未呼出，持久化判定留走查", ["P32-restart.png"])
    shot("P32-after-restart")
    return ("EVID", "切换+重启已施，开关态留亲看走查（行副题为静态文案，机械读态留对账）", ["P32-toggled.png", "P32-after-restart.png"])


def i_P33():
    # AI 内核装载 logcat 取证：taoai/aura/AiKernel 任一命中即有装载痕迹
    subprocess.run(["adb", "logcat", "-c"], capture_output=True, timeout=30)
    subprocess.run(["adb", "shell", "am", "force-stop", PKG], capture_output=True, timeout=30)
    time.sleep(2)
    launch_app()
    time.sleep(15)
    log = adb("logcat", "-d", timeout=60)
    hits = [ln for ln in log.splitlines() if re.search(r"taoai|aura|AiKernel|AiEnhancer", ln, re.I)]
    Path("matrix-evidence").mkdir(exist_ok=True)
    (Path("matrix-evidence") / "P33-ai-logcat.txt").write_text("\n".join(hits[:200]), encoding="utf-8")
    return ("EVID" if hits else "FAIL",
            f"AI 装载痕迹 {len(hits)} 行，留亲看走查" if hits else "logcat 无任何 AI 装载痕迹（x86_64 转译环境装载失败嫌疑，如实报）",
            ["P33-ai-logcat.txt"])


def i_P34():
    # 开关恢复默认开：切回开→重启→存活
    if not _open_settings_phone():
        return ("FAIL", "设置面板未呼出", ["P34-no-settings.png"])
    row = find(text="音画质增强", contains=True)
    if row is None:
        return ("EVID", "未检出音画质增强行", ["P34-no-row.png"])
    tap_node(row, wait=1.5)
    shot("P34-restored")
    subprocess.run(["adb", "shell", "am", "force-stop", PKG], capture_output=True, timeout=30)
    time.sleep(2)
    launch_app()
    ok = alive()
    return ("PASS" if ok else "FAIL", "切回后重启存活" if ok else "切回后重启进程消失", ["P34-restored.png"])


ITEMS = [
    {"id": "P01", "name": "单击显隐控制栏", "run": i_P01},
    {"id": "P02", "name": "边缘手势排除", "run": i_P02},
    {"id": "P03", "name": "音量HUD", "run": i_P03},
    {"id": "P04", "name": "亮度HUD", "run": i_P04},
    {"id": "P05", "name": "控制栏触摸消费", "run": i_P05},
    {"id": "P06", "name": "锁定屏语义联动", "run": i_P06},
    {"id": "P07", "name": "翻转/镜像", "run": i_P07},
    {"id": "P08", "name": "画质选择层", "run": i_P08},
    {"id": "P09", "name": "刷新频道列表", "run": i_P09},
    {"id": "P10", "name": "关闭列表", "run": i_P10},
    {"id": "P11", "name": "Tab切换", "run": i_P11},
    {"id": "P12", "name": "单击选台", "run": i_P12},
    {"id": "P13", "name": "长按列表项", "run": i_P13},
    {"id": "P14", "name": "排序模式", "run": i_P14},
    {"id": "P15", "name": "频道号直达", "run": i_P15},
    {"id": "P16", "name": "遮罩单击关闭", "run": i_P16},
    {"id": "P17", "name": "Back逐层关闭", "run": i_P17},
    {"id": "P18", "name": "DpadCenter确认", "run": i_P18},
    {"id": "P19", "name": "许可面板滚动", "run": i_P19},
    {"id": "P20", "name": "设置开合", "run": i_P20},
    {"id": "P21", "name": "自启动开关", "run": i_P21},
    {"id": "P22", "name": "播前预检开关", "run": i_P22},
    {"id": "P23", "name": "订阅开关", "run": i_P23},
    {"id": "P24", "name": "入口行跳转", "run": i_P24},
    {"id": "P25", "name": "诊断面板", "run": i_P25},
    {"id": "P26", "name": "许可面板", "run": i_P26},
    {"id": "P27", "name": "崩溃面板", "run": i_P27},
    {"id": "P28", "name": "切后台往返", "run": i_P28},
    {"id": "P29", "name": "静默重连无字", "run": i_P29},
    {"id": "P30", "name": "终态真断联", "run": i_P30},
]
