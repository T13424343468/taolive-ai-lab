# TaoAura AI 内核模型素材账（2026-12-05 换装批更新，正源：老板 12-05 选型定稿）

| 文件 | 用途 | 大小 | 状态 |
|---|---|---|---|
| ifrnet.param/.bin | 插帧（IFRNet_S_Vimeo90K，官方 ncnn 端侧包，零转换集成） | 5.9MB | 2026-12-05 换装在班（RIFE flownet 退位删除） |
| realesr-animevideov3-x4.param/.bin | 超分 4×（fp32 过渡款，全档位正选） | 1.2MB | 过渡在班；SPAN 2x 就位后退位 |

## 已清理（2026-12-05 老板令「清理掉备替换的模型」，全树+缓存清零）
- flownet.param/.bin（RIFE 插帧，TaoWarp 自定义层随退位）
- realesr-animevideov3-x4-int8.param/.bin（int8 超分，画质低于无AI基线已弃用）
- RealESRGAN_General_x4_v3-int8.param/.bin（通用备选款）
- anime.table / general.table（int8 量化表，随 int8 模型退位）

## 待接任（12-05 选型定稿，资产已到手）
- 超分正选：SPAN 2x 真人款（span2x_nomosuni.onnx 1.6MB，/root/workspace/.tmp/model_eval/）+ 切块推理；ONNX→ncnn 转换工具链待补。

## 口径铁律
- 归一化输入（/255）→ 推理 → 反归一化（×255），勿回退旧口径。
- 超分切块推理（tile=256）为定稿口径：整帧直进 720P 即爆内存（>3.5GB），与真机黑屏同根，物理性不可行。
- 插帧 IFRNet 接口 in0/in1/in2 → out0，与旧 RIFE 同形，全卷积任意尺寸直进。
