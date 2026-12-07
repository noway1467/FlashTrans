<div align="center">

# FlashTrans

**轻快克制的 Windows 原生划词翻译、原图覆层 OCR、文件翻译与截图工具**

基于 .NET 9 与纯原生 WPF 构建，零重型框架依赖 · 离线本机 OCR · 默认内置免费翻译源，解压即用

[![Release](https://img.shields.io/github/v/release/noway1467/FlashTrans?display_name=tag&label=Release&color=4C8DFF)](https://github.com/noway1467/FlashTrans/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D4)](#下载安装)
[![Framework](https://img.shields.io/badge/.NET-9%20WPF-512BD4)](#从源码构建)
[![License](https://img.shields.io/badge/License-MIT-2EA043)](LICENSE)

[界面预览](#界面预览) · [核心功能](#核心功能) · [下载安装](#下载安装) · [翻译源](#翻译源) · [快捷键](#默认快捷键) · [源码构建](#从源码构建)

</div>

---

## 界面预览

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/preview-main.png" alt="FlashTrans 主界面多源聚合翻译" />
      <br />
      <sub><b>主界面 · 多源聚合对照</b></sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/preview-settings.png" alt="FlashTrans 设置中心与主题外观" />
      <br />
      <sub><b>设置中心 · 分组导航与深浅/跟随系统主题</b></sub>
    </td>
  </tr>
</table>

<p align="center">
  <img src="docs/images/preview-overlay.png" width="740" alt="FlashTrans 截图原图覆层翻译效果" />
  <br />
  <sub><b>截图识字 · 原图覆层 / 文本对照双视图</b>（浅/深背景自适应采样、保留排版层级、高 DPI 锐利渲染）</sub>
</p>

---

## 核心功能

### 翻译体验
- **划词与多源对照**：支持快捷键取词、自动划词、剪贴板翻译（无损还原剪贴板、应用排除）；支持多源聚合/多列并排对比、双语对照、多目标语言、朗读发音与单词词典。
- **输入框原位翻译**：在任意输入框按 `Ctrl+Alt+T` 读取选区或整框内容（超 1500 字保护中止），悬浮预览译文并支持 `Tab` 换源 / 换语，`Enter` 原位替换并还原剪贴板，`Esc` 取消。
- **文件翻译（含扫描件 PDF）**：支持 `EPUB`、`TXT`、`Markdown`、`DOCX`、`PDF`（文本层重排 + **扫描件本机渲染 OCR**）、`SRT / VTT` 字幕；支持多文件排队、页码范围、术语表、双语 HTML、DPAPI 加密断点续译、**失败批次局部重试**、剩余时间估算与任务历史。

### 截图、OCR 与录制
- **原图覆层翻译**：截图识字结果窗提供 **「原图覆层 / 文本对照」双视图**一键切换（共享结果零重复请求），自动采样周边背景色并匹配字号层级；支持缩放平移、按住对比原图、译文无变化时一键改译、复制/保存译图或一键钉到屏幕。
- **离线本机 OCR**：内置 RapidOCR（中英日及拉丁语系），针对窄小、暗底、贴边区域增强背景色自适应补边、放大与单行识别兜底；其他语种或无命中时自动回退 Windows OCR，全程本机离线，不上传截图。
- **截图标注与敏感打码**：区域截图、标注、原图取色、屏幕贴图（缩放 / 透明度 / 鼠标穿透）；支持本机敏感文字检测、自定义关键词及手动实心遮挡。
- **长截图与录屏**：支持手动滚轮、拖动滚动条与自动滚动拼接，原像素分片预览与无损保存；支持录制 `WebP` / `GIF` / `MP4`（可选系统声音）。

### 外观、维护与扩展
- **原生质感与主题**：支持深色 / 浅色 / **跟随系统主题**、自定义强调色、字号、字体、透明度与紧凑模式；Win11 原生圆角阴影，Win10 细边框适配。
- **配置迁移与维护**：支持配置**默认脱敏导出**（自动剔除密钥与敏感词）、**口令加密完整备份/导入**、可选轻量更新检查，以及用于高权限窗口截图的**管理员权限开机自启动**。
- **可选扩展（默认关闭）**：
  - **快速启动**：仅保存程序/文件/文件夹快捷入口，不移动原文件；支持搜索、使用频率排序、`Alt+1…9` 直达与清理失效项。
  - **桌面收纳**：拖入后移至配置目录 `desktop-shelf/`，单击打开、点 `×` 原位放回（同名不覆盖）；支持独立自动贴边/隐藏与多主题透明度。

<details>
<summary>使用边界与注意事项（展开查看）</summary>

- **文件翻译**：不覆盖原文件；PDF 按重排输出（扫描页自动调用本机 OCR，不上传原 PDF），不做原版式回写。复杂格式与术语保护推荐使用 AI 源。批量队列按顺序保存，单个失败或取消时暂停并保留剩余队列，失败批次可局部重试。字幕仅翻译对白，序号与时间轴原样保留。
- **敏感打码**：自动检测仅适用于普通静态截图，不覆盖长截图或录屏，发送前请人工核对。
- **快速启动**：不收录 `.bat`、`.ps1`、`.msi` 等直接执行的脚本或安装包。
- **桌面收纳**：不移动 Windows 或 `Program Files` 中的已安装程序，程序建议收纳快捷方式或便携目录；迁移便携版时请保留整个 `data/`，关闭开关不会删除已收纳文件。
- **管理员自启动**：在「设置 → 通用」开启「开机自动启动」与「以管理员权限自启动」并完成一次 Windows 授权后，下次登录自动以管理员权限启动到托盘，可用于任务管理器、火绒等高权限窗口截图。

</details>

---

## 下载安装

前往 [GitHub Releases](https://github.com/noway1467/FlashTrans/releases/latest) 下载压缩包，解压后直接运行 `FlashTrans.exe`（默认启用免费源，无需填写 API Key）：

| 版本 | 体积（约） | 运行要求 |
| :--- | :---: | :--- |
| **`fast`（推荐）** | ~62 MB | 自包含 .NET 运行时，解压即用 |
| **`small`** | ~19 MB | 需本机已安装 [.NET 9 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/9.0) |

> **便携模式**：在 `FlashTrans.exe` 同目录新建空文件 `portable.txt`，所有配置与数据将写入同目录 `data\` 文件夹。

---

## 翻译源

在「设置 → 翻译源」中自由启用、排序或添加自定义接口，AI 源支持自动拉取模型列表：

| 类型 | 支持的服务 |
| :--- | :--- |
| **默认免费源** | 谷歌、微软、有道、腾讯交互翻译、B站 Index-Translate |
| **免费 / 自建** | LibreTranslate、MyMemory、Lingva、DeepLX |
| **官方 API** | DeepL、Azure、Google Cloud、百度、腾讯、彩云小译 |
| **AI / 本地模型** | OpenAI 兼容接口、Gemini、Claude；支持 Ollama / LM Studio 本地服务 |

---

## 默认快捷键

| 快捷键 | 功能 |
| :--- | :--- |
| `Ctrl+Alt+Q` | 翻译选中的文本 |
| `Ctrl+Alt+T` | 输入框原位翻译（边写边译） |
| `Ctrl+Alt+W` | 显示 / 隐藏主窗口 |
| `Ctrl+Alt+E` | 翻译剪贴板内容 |
| `Ctrl+Alt+S` | 开关自动划词翻译 |
| `F1` | 区域截图（支持标注、识字覆层翻译、打码、贴图、长截图与录制） |
| `Ctrl+Alt+H` | 收起 / 叫回翻译弹窗 |
| `Ctrl+Alt+Space` | 呼出 / 隐藏快速启动面板（需在设置中开启） |

> 均可在「设置 → 快捷键」中自定义，按键冲突会自动提示并保留原设置。

---

## 数据与隐私

- **配置位置**：默认位于 `%AppData%\FlashTrans`；便携模式位于程序旁 `data\`。
- **本地加密**：API Key 及文件续译进度使用当前 Windows 账户的 DPAPI 加密存储；导出配置默认脱敏，亦可设置口令加密完整迁移。
- **联网边界**：截图 OCR、扫描件 PDF 识别与敏感内容检测全部在本机离线完成，不上传图片或原 PDF；仅将待翻译文本发送至你所启用的翻译服务。

---

## 从源码构建

需要 Windows 10 / 11 与 [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)，在仓库根目录执行：

```powershell
# 构建主程序
dotnet build .\src\FlashTrans\FlashTrans.csproj -c Release --nologo

# 生成发布目录（原位更新 dist/，保留便携配置）与压缩包（dist/release/）
.\tools\publish.cmd both
powershell -NoProfile -File .\tools\pack-release.ps1 -Version 1.9.10
```

定向自测（隔离配置，不加 `--net` 不发起外部翻译请求）：

```powershell
dotnet build .\tests\FlashTrans.SelfTest\FlashTrans.SelfTest.csproj -c Release --nologo
$selfTest = ".\tests\FlashTrans.SelfTest\bin\Release\net9.0-windows\FlashTrans.SelfTest.dll"
dotnet $selfTest --only-ocr   # 本地 OCR（含日语/公式）回归
dotnet $selfTest --only-m3    # 原图覆层排版与小区域 OCR 回归
```

更多演进记录与性能测试参见 [演进路线图](docs/ROADMAP.md) 与 [截图与录制优化记录](tests/FlashTrans.SelfTest/CAPTURE-PERFORMANCE.md)。

---

## 开源许可

本项目采用 [MIT 许可证](LICENSE) 开源。内置免费翻译源仅适合个人学习与自用，商用场景请接入各服务商官方授权 API。第三方组件许可证随程序存放在 `Assets/licenses/` 目录。
