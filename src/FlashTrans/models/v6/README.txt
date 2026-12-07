PP-OCRv6 模型（RapidOCR 本地识别用）
=========================================

当前运行时使用以下文件：

  PP-OCRv6_det_tiny.onnx                    文本检测（tiny）
  PP-OCRv6_rec_small.onnx                   文本识别（small，中英日及拉丁语系）
  ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx  方向分类（PP-OCRv5 的 cls，v6 复用）
  ppocrv6_small_dict.txt                    small 原始识别词表，18708 项

旧 tiny 识别模型及词表留在源码中供对照，不再加载。tiny 的 6904 项词表没有
日语假名，不能识别「の」；small 也不等于韩语通用模型，韩语需系统 OCR 语言包。
不能只更换词表或把 small 重命名成 tiny：词表索引必须与识别网络的输出一致。

来源
----
模型来自 PaddleOCR / RapidOCR 官方仓库（PP-OCRv6 系列），由 RapidOcrNet
（https://github.com/BobLd/RapidOcrNet）项目整理提供。本机下载出处：
检测、方向及旧 tiny 来自 RapidOcrNet/models/v6/ 与 models/v5/。

small 模型根据 RapidOCR 官方路由清单下载（2026-10-25）：
https://github.com/RapidAI/RapidOCR/blob/main/python/rapidocr/default_models.yaml
该清单明确区分 ppocrv6_tiny_langs（不含 japan）与 ppocrv6_langs（含 japan）。

模型（固定 v3.10.0）：
https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx
SHA256（已与官方清单核对）：
6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884

词表（同一版本，原始字节保存为 ppocrv6_small_dict.txt）：
https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/PP-OCRv6/rec/PP-OCRv6_rec_small/ppocrv6_dict.txt
SHA256（本次下载的复验值）：
b5f2bfe2bdd9448429e3e82b51c789775d9b42f2403d082b00662eb77e401c5d

许可证
------
PaddleOCR 模型与 RapidOcrNet 均为 Apache-2.0。二次分发本目录文件时请保留
本说明与相应许可证文本（RapidOcrNet 的 LICENSE.txt/NOTICE.txt 可从其仓库获取）。

体积与性能
----------
上游原始 FP32 模型合计 24,082,509 字节（其中 small 识别模型 21,234,383 字节）。
当前随包模型采用「FP16 权重存储 + 图首 Cast(FP16->FP32)」格式（元素数 >= 64 且无溢出的
FP32 权重初始化器按 IEEE-754 half 存储，小维度偏置/归一化参数保留 FP32）；ONNX Runtime
在会话加载期通过 ORT_ENABLE_EXTENDED 常量折叠还原为 FP32 执行，实测中/英/日/公式识别结果
与原始 FP32 一致，模型体积减半至 12,242,201 字节：

  PP-OCRv6_det_tiny.onnx                             986,407 B
  SHA256: d530ad3b116bd6f7e85fa28da3bf98070346f07cd066b0112ec9eb3b4967af69
  ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx     542,180 B
  SHA256: 81e176aba9c2dffa86255c8f056c500c2571482a1f32bb4db0bb02f9ef2d53f9
  PP-OCRv6_rec_small.onnx                         10,713,614 B
  SHA256: 8e616adb7b91bc9a8ebf1084ef941d573651768189f2339b18bc46a405b57d09

检测器仍使用 tiny，避免无依据地增加检测开销。
耗时随截图内容、CPU 和首次加载变化；不可沿用旧 tiny 的性能数字。
普通 OCR 能识别部分公式字符，但不支持复杂二维公式、手写公式或 LaTeX 结构恢复。
