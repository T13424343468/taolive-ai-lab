# -*- coding: utf-8 -*-
"""Win 端全功能云测矩阵驱动（pywinauto UIA，windows runner 实弹）。

用法: python3 win_harness.py <exe路径>
产出: matrix-evidence-win/（截图+控件树+应用日志）、对账表-Win.md、win-matrix-results.json
退出码: 0=无 FAIL（EVID 允许），1=存在 FAIL
"""
import glob
import json
import subprocess
import sys
import time
from pathlib import Path

OUT = Path("matrix-evidence-win")
OUT.mkdir(exist_ok=True)
RESULTS = []

# ---- 应用定位与启动 ----


def find_exe():
    if len(sys.argv) > 1 and Path(sys.argv[1]).exists():
        return Path(sys.argv[1])
    pats = [
        "src/TaoLive.Win/bin/Release/net10.0-windows*/win-x64/TaoLive.Win.exe",
        "src/TaoLive.Win/bin/Release/net10.0-windows*/**/TaoLive.Win.exe",
    ]
    for pat in pats:
        hits = glob.glob(pat, recursive=True)
        if hits:
            return Path(hits[0])
    return None


PROC = None
APP = None


def launch_app(boot_wait=25):
    """启动 Win 壳并连 UIA。返回 window 对象或 None。"""
    global PROC, APP
    exe = find_exe()
    if exe is None:
        return None
    PROC = subprocess.Popen([str(exe)], cwd=str(exe.parent))
    time.sleep(boot_wait)
    try:
        from pywinauto import Desktop
        desktop = Desktop(backend="uia")
        win = desktop.window(title_re=".*TaoLive.*")
        win.wait("visible", timeout=30)
        APP = win
        return win
    except Exception as e:
        (OUT / "launch-error.txt").write_text(repr(e), encoding="utf-8")
        return None


def alive():
    try:
        return APP is not None and APP.exists()
    except Exception:
        return False


def shot(name):
    """窗口截图落盘，返回路径或 None。"""
    try:
        img = APP.capture_as_image()
        p = OUT / f"{name}.png"
        img.save(p)
        return str(p)
    except Exception as e:
        (OUT / f"{name}-shot-error.txt").write_text(repr(e), encoding="utf-8")
        return None


def dump_controls(name):
    """控件树落盘（ID/Name/Type），供亲看走查。"""
    try:
        lines = []
        for w in APP.descendants():
            lines.append(f"{w.element_info.control_type} | id={w.element_info.automation_id} | name={w.element_info.name!r}")
        (OUT / f"{name}-uitree.txt").write_text("\n".join(lines[:3000]), encoding="utf-8")
        return True
    except Exception as e:
        (OUT / f"{name}-dump-error.txt").write_text(repr(e), encoding="utf-8")
        return False


def find_ctrl(autoid=None, name_re=None, ctrl_type=None):
    """按 AutomationId / 名称正则 / 控件类型找控件。"""
    try:
        kw = {}
        if autoid:
            kw["auto_id"] = autoid
        if name_re:
            kw["title_re"] = name_re
        if ctrl_type:
            kw["control_type"] = ctrl_type
        return APP.child_window(**kw)
    except Exception:
        return None


def key(text, wait=1.5):
    """发送全局按键（send_keys 到焦点控件）。"""
    try:
        APP.set_focus()
        APP.type_keys(text, pause=0.05)
        time.sleep(wait)
        return True
    except Exception as e:
        (OUT / "key-error.txt").write_text(repr(e), encoding="utf-8")
        return False


def click_ctrl(ctrl, wait=2.0):
    try:
        ctrl.click_input()
        time.sleep(wait)
        return True
    except Exception as e:
        (OUT / "click-error.txt").write_text(repr(e), encoding="utf-8")
        return False


def pixel_diff(a_path, b_path):
    """两截图平均像素差（0~1），缺图返回 None。"""
    try:
        from PIL import Image
        import numpy as np
        a = np.asarray(Image.open(a_path).convert("L"), dtype=np.int16)
        b = np.asarray(Image.open(b_path).convert("L"), dtype=np.int16)
        if a.shape != b.shape:
            return None
        return float(np.abs(a - b).mean() / 255)
    except Exception:
        return None


def record(iid, name, verdict, detail, evidence):
    RESULTS.append({"id": iid, "name": name, "verdict": verdict, "detail": detail, "evidence": evidence})
    print(f"[{verdict}] {iid} {name}: {detail}")


def run_items(items):
    fails = 0
    for it in items:
        try:
            verdict, detail, evidence = it["run"]()
        except Exception as e:
            verdict, detail, evidence = "FAIL", f"矩阵项异常: {e!r}", []
        record(it["id"], it["name"], verdict, detail, evidence)
        if verdict == "FAIL":
            fails += 1
    (OUT / "win-matrix-results.json").write_text(
        json.dumps(RESULTS, ensure_ascii=False, indent=2), encoding="utf-8")
    lines = ["# Win 端全功能矩阵对账表（云测实弹）", "",
             "| 项 | 名称 | 判定 | 说明 |", "|---|---|---|---|"]
    for r in RESULTS:
        lines.append(f"| {r['id']} | {r['name']} | {r['verdict']} | {r['detail']} |")
    (OUT / "对账表-Win.md").write_text("\n".join(lines), encoding="utf-8")
    return fails
