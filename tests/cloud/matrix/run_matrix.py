#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""矩阵统一入口：python3 run_matrix.py <package> <phone|tv|win>
按端加载 items_<端>.py 并跑全量矩阵，落对账表与结果 JSON。"""
import importlib
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

PKG = sys.argv[1] if len(sys.argv) > 1 else "com.taolive.phone"
DEVICE = sys.argv[2] if len(sys.argv) > 2 else "phone"

if DEVICE == "win":
    import win_harness as h
    mod = importlib.import_module("items_win")
else:
    import harness as h
    mod = importlib.import_module(f"items_{DEVICE}")

items = mod.ITEMS

# 多开分段（老板2026-12-04令「可以多开几台真机通道没必要排队」）：MATRIX_RANGE="3-6" 按序号分段，各占一台云机并行
rng = os.environ.get("MATRIX_RANGE", "")
if rng:
    a, b = rng.split("-")
    items = items[int(a) - 1:int(b)]
    print(f"MATRIX_RANGE={rng} -> items {items[0]['id']}..{items[-1]['id']}")

fails = h.run_items(items)

sys.exit(1 if fails else 0)
