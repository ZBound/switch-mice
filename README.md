<div align="center">

<img src="docs/icon.png" width="112" alt="MouseLens 图标">

# MouseLens

**不装官方驱动，也能看清、调好你的鼠标。**

一个约 500 KB 的 Windows 小工具：通过原生 USB HID 直读直写板载 DPI、回报率与传感器开关，<br>
再用 Raw Input 实测回报率和微动双击。

[![Release](https://img.shields.io/github/v/release/ZBound/switch-mice?style=flat-square&color=38bdf8&labelColor=18181b&label=release)](https://github.com/ZBound/switch-mice/releases/latest)
[![Build](https://img.shields.io/github/actions/workflow/status/ZBound/switch-mice/release.yml?style=flat-square&labelColor=18181b&label=build)](https://github.com/ZBound/switch-mice/actions/workflows/release.yml)
![Platform](https://img.shields.io/badge/Windows-10%20%7C%2011-38bdf8?style=flat-square&labelColor=18181b)
![.NET](https://img.shields.io/badge/.NET-8-38bdf8?style=flat-square&labelColor=18181b)
![Size](https://img.shields.io/badge/single--file-500%20KB-38bdf8?style=flat-square&labelColor=18181b)

[**下载最新版**](https://github.com/ZBound/switch-mice/releases/latest) · [支持的鼠标](#-支持的鼠标) · [实测页](#-实测页) · [扩展设备库](#-扩展设备库) · [从源码构建](#-从源码构建)

<br>

<img src="docs/screenshots/devices.png" width="49%" alt="设备页：板载 DPI 档位、回报率与传感器开关">
<img src="docs/screenshots/lab.png" width="49%" alt="实测页：每只鼠标的回报率与按键间隔，低于 80 ms 标红">

<sub>截图来自 <code>--demo</code> 模拟设备</sub>

</div>

<br>

## ✨ 特性

- **免驱直读直写**：插上就能看到型号、传感器、连接方式、电量，直接调板载 DPI 档位、回报率、静默高度、移动同步与直线 / 波纹修正。
- **写入有兜底**：每次写入后都会回读校验，失败自动回滚；<kbd>Ctrl</kbd>+<kbd>Z</kbd> 撤销上一次修改，或一键「还原打开前设置」。不认识的设备一律只读，绝不盲发写指令。
- **Raw Input 实测**：任意鼠标都能测实时 / 峰值回报率（125–8000 Hz，多只鼠标分开显示），以及微动双击（相邻两次按下 < 80 ms 标红）。
- **256 款设备库**：覆盖雷柏、雷蛇、罗技和一批国产公版方案；`Data\devices.json` 外置可改，还能用 `devices.user.json` 追加自己的鼠标。
- **小而原生**：.NET 8 + 原生 WPF，零第三方 UI 库，单文件约 500 KB；HID 读写全部在后台线程，界面不卡。
- **耐看的暗色界面**：ClearType 清晰小字、等宽数字（拖滑块不抖）、仅键盘操作时才显示焦点环，配套完整快捷键。右上角 ⋯ 菜单里可以打开「关于」和本仓库。

## 📦 下载

到 [Releases](https://github.com/ZBound/switch-mice/releases/latest) 下载：

| 文件 | 说明 |
| --- | --- |
| `MouseLens-<版本>-win-x64.zip` | **推荐**。`MouseLens.exe` + 可编辑的 `Data\devices.json` |
| `MouseLens.exe` | 单个文件，拷到哪都能用（找不到 `Data\devices.json` 时使用内置设备库） |
| `SHA256SUMS.txt` | 校验值，`sha256sum -c SHA256SUMS.txt` |

运行需要 [.NET 8 桌面运行时（x64）](https://dotnet.microsoft.com/download/dotnet/8.0)，下载页选 **.NET Desktop Runtime**。绿色软件，无需安装，删掉即卸载。

## 🔌 支持的鼠标

| 品牌 · 协议 | 能做什么 | 状态 |
| --- | --- | --- |
| **雷柏** · VT / Nordic EEPROM<br><sub>172 款</sub> | 读写 DPI 档位、回报率、静默高度、移动同步、直线 / 波纹修正 | ✅ 真机验证<br><sub>VT3 V2、VT3S V2</sub> |
| **雷蛇** · OpenRazer HID<br><sub>40 款</sub> | 读写 DPI、回报率，读电量 | ✅ 真机验证<br><sub>DeathAdder Essential</sub> |
| **罗技** · HID++ 2.0<br><sub>20 款</sub> | 读写 DPI、回报率，读电量 | 🧪 尚未真机验证 |
| **国产公版** · Compx<br><sub>ATK / VXE / VGN / MCHOSE 等 19 款</sub> | 读电量 | 只读 |
| **其他鼠标** | 识别型号；实测页测回报率与微动双击 | 只读 |

> [!WARNING]
> 修改的是鼠标**板载内存**，拔插、换电脑后依然生效。1.0.0 重写了写入流程，目前真机只回归了读取；写入有回读校验和撤销兜底，但建议先在不常用的设置上试一次。

## 🧪 实测页

不需要尺子，也不依赖厂商协议，任何鼠标都能测：

- **回报率**：快速画圈 1–2 秒即可。峰值只统计连续移动满 0.5 秒的区间，落在 125 / 250 / 500 / 1000 / 2000 / 4000 / 8000 Hz 某一档 ±6% 内时给出判定档位。
- **微动双击**：在测试区域单击左 / 右 / 中键或侧键，记录同一按键相邻两次按下的间隔。正常手速连点一般在 100 ms 以上，**低于 80 ms 标红**，多半是微动老化导致的连击。

输入由独立后台线程用 `GetRawInputBuffer` 批量读取，界面重绘不会造成 1K–8K 回报率丢帧；窗口不在前台时自动暂停，别处的点击不会混进来。DPI 以 HID 协议直读为准，不做徒手滑尺这类测不准的估算。

## ⌨️ 快捷键

| 按键 | 作用 |
| --- | --- |
| <kbd>F5</kbd> / <kbd>Ctrl</kbd>+<kbd>R</kbd> | 重新扫描鼠标（插拔时也会自动刷新） |
| <kbd>Ctrl</kbd>+<kbd>Z</kbd> | 撤销上一次写入 |
| <kbd>Ctrl</kbd>+<kbd>1</kbd> / <kbd>Ctrl</kbd>+<kbd>2</kbd> | 切换「设备」/「实测」 |
| <kbd>←</kbd> <kbd>→</kbd> <kbd>↑</kbd> <kbd>↓</kbd> | DPI 滑块获得焦点时按步进微调；<kbd>PgUp</kbd> / <kbd>PgDn</kbd> 一次 10 步 |
| <kbd>Enter</kbd> / <kbd>Esc</kbd> | DPI 输入框：写入 / 放弃输入；<kbd>Shift</kbd>+<kbd>↑</kbd> <kbd>↓</kbd> 一次 10 步 |
| <kbd>Esc</kbd> | 关闭提示 |

## 🧩 扩展设备库

设备库是 EXE 旁边的 `Data\devices.json`。想加自己的鼠标，在同一目录新建 `Data\devices.user.json`，格式相同，同一 VID:PID 以用户文件为准：

```json
{
  "version": "1.0.0",
  "devices": [
    {
      "vid": "24AE",
      "pid": "1462",
      "brand": "Rapoo",
      "model": "VT3 V2",
      "protocol": "rapoo",
      "sensor": "PAW3950U",
      "connection": "2.4G 无线",
      "maxDpi": 30000,
      "dpiStep": 50
    }
  ]
}
```

| 字段 | 说明 |
| --- | --- |
| `vid` / `pid` | 4 位十六进制，可在设备卡片或 `--dump` 输出里看到 |
| `protocol` | `rapoo` · `razer` · `logitech_hidpp` · `compx` · `generic`（只读） |
| `maxDpi` / `dpiStep` | DPI 滑块的上限与步进 |

> [!CAUTION]
> `protocol` 决定用哪套指令写入板载内存，**只在确定该鼠标使用这套协议时才填**，拿不准就写 `generic`。

不认识的鼠标可以在卡片 ⋯ 菜单里「复制 HID 诊断信息」（VID/PID、各接口 UsagePage 与报告长度），贴到 Issue 里方便补充协议。

## 💻 命令行

```powershell
MouseLens.exe --dump          # 不开窗口，打印识别到的鼠标与参数
MouseLens.exe --dump --diag   # 附带各 HID 接口的 UsagePage / 报告长度
MouseLens.exe --demo          # 模拟三只鼠标调界面，不读写任何硬件
MouseLens.exe --mica          # Win11 Mica 背景（代价：文字退回灰度抗锯齿）
```

## 🔧 从源码构建

需要 Windows 和 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。

```powershell
dotnet build .\MouseLens.sln -c Release

# 单文件 EXE，输出到 .\publish
dotnet publish .\src\MouseLens.App\MouseLens.App.csproj -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o .\publish
```

```text
src/
├── MouseLens.Core/   # 无 UI 依赖：HID 枚举、各品牌协议适配器、设备库、Raw Input 监视器
└── MouseLens.App/    # WPF 界面（MVVM）、设计令牌与控件模板、Data/devices.json
```

**图标**：`src/MouseLens.App/Assets/AppIcon.ico` / `.png` 与 `docs/icon.png` 由脚本生成，改完运行 `python docs/make_icon.py`（需要 Pillow）。

**发版**：推送 `v*` 标签即可，GitHub Actions 会编译、自检（启动 `--dump`、核对内置设备库）并发布 Release。

```powershell
git tag v1.0.1
git push origin v1.0.1
```

## 🙏 致谢

协议与设备数据参考了这些优秀的开源项目：

- [s0ng1v/Octans](https://github.com/s0ng1v/Octans)：轻量化思路与大量品牌的电量 / 状态查询帧
- [openrazer/openrazer](https://github.com/openrazer/openrazer)：雷蛇全系 PID 与报文格式
- [libratbag/libratbag](https://github.com/libratbag/libratbag)：罗技 HID++ 等 DPI / 回报率协议
- [pedro3z0/rapoo-software-linux](https://github.com/pedro3z0/rapoo-software-linux)：雷柏型号清单与状态解析
