#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""TaoLive 全功能云测矩阵驱动（逐项刺激→取证→断言→对账表落行）。

用法: python3 harness.py <package> <phone|tv>
产出: matrix-evidence/（截图+ui dump+logcat）、对账表-<端>.md、matrix-results.json
退出码: 0=无 FAIL（EVID 允许），1=存在 FAIL
"""
import json
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from pathlib import Path

PKG = sys.argv[1] if len(sys.argv) > 1 else "com.taolive.phone"
DEVICE = sys.argv[2] if len(sys.argv) > 2 else "phone"
OUT = Path("matrix-evidence")
OUT.mkdir(exist_ok=True)


def adb(*args, timeout=60):
    return subprocess.run(["adb", "shell", *args], capture_output=True, text=True, timeout=timeout).stdout


def key(code, wait=1.5):
    adb("input", "keyevent", str(code))
    time.sleep(wait)


def tap(x, y, wait=2.0):
    adb("input", "tap", str(x), str(y))
    time.sleep(wait)


def swipe(x1, y1, x2, y2, ms=400, wait=2.0):
    adb("input", "swipe", str(x1), str(y1), str(x2), str(y2), str(ms))
    time.sleep(wait)


def wait(sec):
    time.sleep(sec)


def shot(name):
    adb("screencap", "-p", "/sdcard/m.png")
    subprocess.run(["adb", "pull", "/sdcard/m.png", str(OUT / f"{name}.png")], capture_output=True)
    return OUT / f"{name}.png"


def _nodes():
    adb("uiautomator", "dump", "/sdcard/ui.xml", timeout=30)
    subprocess.run(["adb", "pull", "/sdcard/ui.xml", str(OUT / "_ui.xml")], capture_output=True)
    try:
        root = ET.parse(OUT / "_ui.xml").getroot()
    except Exception:
        return []
    ns = []
    for n in root.iter("node"):
        ns.append({
            "desc": n.get("content-desc") or "",
            "text": n.get("text") or "",
            "cls": n.get("class") or "",
            "bounds": n.get("bounds") or "",
            "focus": n.get("focused") or "",
        })
    return ns


def find(desc=None, text=None, cls=None, contains=False):
    res = []
    for n in _nodes():
        if desc is not None and ((desc in n["desc"]) if contains else (n["desc"] == desc)):
            res.append(n)
        if text is not None and ((text in n["text"]) if contains else (n["text"] == text)):
            res.append(n)
        if cls is not None and ((cls in n["cls"]) if contains else (n["cls"] == cls)):
            res.append(n)
    return res


def center(node):
    b = node["bounds"]
    import re
    m = re.findall(r"-?\d+", b)
    x = (int(m[0]) + int(m[2])) // 2
    y = (int(m[1]) + int(m[3])) // 2
    return x, y


def tap_node(node, wait=2.0):
    x, y = center(node)
    tap(x, y, wait)


def alive():
    return bool(adb("ps", "-A").find("taolive") >= 0 or adb("pidof", PKG).strip())


def top_is_app():
    return PKG in adb("dumpsys", "activity", "activities")


def fatal_count():
    return adb("logcat", "-d", "-s", "*:F", timeout=120).count("FATAL EXCEPTION")


def pixel_diff(a, b, box=None):
    """区域像素差比例（box=(x,y,w,h)），无 PIL 时返回 None。"""
    try:
        from PIL import Image
    except ImportError:
        return None
    try:
        ia, ib = Image.open(a).convert("L"), Image.open(b).convert("L")
        if box:
            ia, ib = ia.crop(box), ib.crop(box)
        da, db = ia.tobytes(), ib.tobytes()
        if len(da) != len(db) or not da:
            return None
        diff = sum(1 for x, y in zip(da, db) if abs(x - y) > 24)
        return diff / len(da)
    except Exception:
        return None


RESULTS = []


def record(iid, name, verdict, detail, evidence):
    RESULTS.append({"id": iid, "name": name, "verdict": verdict, "detail": detail, "evidence": evidence})
    print(f"[{verdict}] {iid} {name}: {detail}")


def run_items(items):
    for item in items:
        iid, name, fn = item["id"], item["name"], item["run"]
        try:
            verdict, detail, ev = fn()
        except Exception as e:  # 单项异常不拖垮整轮，按 FAIL 记
            verdict, detail, ev = "FAIL", f"驱动异常: {type(e).__name__}: {e}", []
        record(iid, name, verdict, detail, ev)
    # 落对账表
    rows = "\n".join(
        f"| {r['id']} | {r['name']} | {r['verdict']} | {r['detail']} | {', '.join(r['evidence'])} |"
        for r in RESULTS)
    table = ("# 功能对账表（矩阵自动落账）\n\n"
             f"包名: {PKG} · 端: {DEVICE} · 生成: 本轮矩阵 run\n\n"
             "| 编号 | 功能 | 判定 | 说明 | 证据 |\n|---|---|---|---|---|\n" + rows + "\n")
    (Path(f"对账表-{DEVICE}.md")).write_text(table, encoding="utf-8")
    (Path("matrix-results.json")).write_text(json.dumps(RESULTS, ensure_ascii=False, indent=1), encoding="utf-8")
    fails = [r for r in RESULTS if r["verdict"] == "FAIL"]
    print(f"DONE items={len(RESULTS)} fail={len(fails)}")
    return 1 if fails else 0


def launch_app(boot_wait=60):
    adb("logcat", "-c")
    adb("monkey", "-p", PKG, "-c", "android.intent.category.LAUNCHER", "1")
    time.sleep(boot_wait)
