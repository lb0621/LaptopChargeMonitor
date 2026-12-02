# 笔记本充电监控 · ChargeMonitor

<p align="center">
  <img src="docs/images/app-icon.png" width="96" alt="ChargeMonitor 图标">
</p>

<p align="center">
  <b>常驻托盘的 Windows 小工具：看清楚这台笔记本到底从充电器拿了多少电。</b><br>
  电池功率是驱动实测值，适配器输入功率是可校准的估算值。
</p>

<p align="center">
  <img alt="platform" src="https://img.shields.io/badge/platform-Windows%2010%20%2F%2011-0078D4?logo=windows&logoColor=white">
  <img alt="dotnet" src="https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white">
  <img alt="wpf" src="https://img.shields.io/badge/UI-WPF-2F6FEB">
  <img alt="download" src="https://img.shields.io/badge/download-65%20MB%20%2F%20450%20KB-4FD1A5">
  <a href="https://github.com/lb0621/LaptopChargeMonitor/actions/workflows/ci.yml"><img alt="build" src="https://github.com/lb0621/LaptopChargeMonitor/actions/workflows/ci.yml/badge.svg"></a>
  <img alt="license" src="https://img.shields.io/badge/license-MIT-3DA639">
</p>

<p align="center">
  <a href="https://github.com/lb0621/LaptopChargeMonitor/releases/latest"><b>⬇ 下载最新版 · 免安装，解压即用</b></a>
  &nbsp;|&nbsp;
  <a href="https://github.com/lb0621/LaptopChargeMonitor/releases/latest"><b>一键安装包 65 MB（不需要 .NET）</b></a>
</p>

<p align="center">
  <a href="README.en.md">English</a> · <b>简体中文</b>
</p>

---

## 目录

- [为什么需要它](#为什么需要它)
- [主要功能](#主要功能)
- [界面预览](#界面预览)
- [整体架构](#整体架构)
- [下载与安装](#下载与安装)
- [编译与运行](#编译与运行)
- [使用说明](#使用说明)
  - [主界面](#主界面)
  - [迷你条](#迷你条)
  - [记录与导出](#记录与导出)
  - [两种校准方式](#两种校准方式)
- [实测环境与校准记录](#实测环境与校准记录)
- [精度与局限](#精度与局限)
- [命令行参数](#命令行参数)
- [配置与数据位置](#配置与数据位置)
- [目录结构](#目录结构)
- [路线图](#路线图)
- [常见问题](#常见问题)
- [关于更准确的功率估计（欢迎赐教）](#关于更准确的功率估计欢迎赐教)
- [参与贡献](#参与贡献)
- [许可证](#许可证)

---

## 为什么需要它

笔记本上能直接读到的电学数据只有**电池侧**：电压、电流、充放电功率。而"充电器到底输出了多少瓦"这件事，Windows 没有提供任何统一接口——`GetSystemPowerStatus` 只给一个 0~255 的百分比，`IOCTL_BATTERY_QUERY_STATUS` 只描述电池，厂商的 USB-C 口功率读数则锁在私有驱动或 EC 里。

结果就是：

- 想知道 65 W 的充电器够不够用，只能靠插一个带屏显的功率计；
- 换了线、换了头、开了大型软件，无法判断是不是在偷偷从电池取电；
- 常见工具显示的"电池功率"在满电浮充时接近 0，会让人误以为整机只耗几瓦。

这个工具把**能测的测准，不能测的算准**：

| 数据 | 来源 | 性质 |
|---|---|---|
| 电池电压 / 电流 / 充放电功率 | 电池类驱动 IOCTL，原生 `Rate` | 实测 |
| 电量 / 满充容量 / 健康度 | 电池类驱动 | 实测 |
| CPU 封装功耗 | PDH 性能计数器（RAPL） | 实测 |
| 屏幕亮度 | DDC/CI → WMI 回退 | 实测（部分机型不可读） |
| **适配器输入功率** | `基线 + k_cpu·CPU + k_bl·亮度 + k_chg·充电` | **估算 + 可校准** |

估算部分给了两条校准路线：一条用带功率显示的充电器读数做四参数最小二乘回归，另一条不需要任何外设，靠放电态电池功率反解。校准后典型误差在 **1~2 W**。

## 主要功能

| 功能 | 说明 |
|---|---|
| **适配器输入功率** | 主卡片显示，附"占额定功率百分比"，可判断充电器余量 |
| **电池充放电功率** | 直接取驱动原生 `Rate`，不是 `P = U × I` 反推，满电浮充也准 |
| **功率 / 电压电流双视图** | 一键切换：功率视图看趋势，电压电流视图看电池工况 |
| **实时趋势图** | **固定 60 秒**滚动窗口，横轴不随数据多少伸缩；适配器（琥珀）与电池（红充 / 绿放）双曲线，可单独开关 |
| **迷你条** | 主窗口收起后吸附在任务栏右下角，4 种排版，可单独关闭，可拖动 |
| **托盘数字图标** | 图标内直接绘制当前功率，充电偏红、放电偏绿，不点开也能看 |
| **记录与导出** | 手动开始/停止记录，导出 CSV，文件名自动带起止时间 |
| **两种校准** | ①充电器标定（四参数回归）②电池自校准（无需外设） |
| **内置负载发生器** | 把 CPU 固定在 0/30/60/85% 档位，读数稳定后再采样，避免"边跑边读" |
| **低占用常驻** | 强制软件渲染 + 单实例 + 托盘运行，常驻时内存几十 MB，CPU 几乎不占 |
| **历史缓冲** | 后台保留 1 小时采样（600~20000 点，按间隔自适应），内存不随时间增长 |

## 界面预览

**主窗口**：三张卡片 + 趋势图，顶部一行是视图切换、迷你条设置、刷新间隔、记录、导出、校准。

![主界面](docs/images/main.png)

**迷你条**：主窗口最小化或收起到托盘后出现，默认贴在任务栏右下角，鼠标可拖动位置。四种排版在设置窗口里带预览、即时生效。

| 双值（默认） | 单值 |
|---|---|
| 适配器输入 + 电池功率<br>![双值](docs/images/bar-dual.png) | 只留一个主功率，最省地方<br>![单值](docs/images/bar-single.png) |
| **三值** | **双行** |
| 功率 + 电压 + 电流<br>![三值](docs/images/bar-triple.png) | 上行输入，下行电池功率与电量<br>![双行](docs/images/bar-stacked.png) |

![迷你条设置](docs/images/minibar-settings.png)

**托盘图标**：数字由 GDI 直接绘制，无字体依赖，16~256 多尺寸打包进 ICO。

<p>
  <img src="docs/images/icon-charging.png" width="32" alt="充电"> 充电中 &nbsp;&nbsp;
  <img src="docs/images/icon-discharging.png" width="32" alt="放电"> 电池供电 &nbsp;&nbsp;
  <img src="docs/images/icon-idle.png" width="32" alt="静置"> 静置 / 未接电源
</p>

**校准窗口**：左侧是充电器标定，右侧是电池自校准，两个页面共用一套系数模型。

*充电器标定 —— 用带屏显的充电器读数回归四个系数*

![充电器标定](docs/images/calibration-adapter.png)

*电池自校准 —— 拔掉适配器，软件自己跑两档负载*

![电池自校准](docs/images/calibration-battery.png)

## 整体架构

四个项目单向依赖，UI 只消费 `PowerSnapshot` 这一份不可变快照，所有 P/Invoke 集中在 Interop 层，估算逻辑单独放在 Sources 层——这样校准算法可以脱离界面单独跑回归测试。

![分层架构](docs/images/architecture.svg)

| 项目 | 目标框架 | 职责 | 关键类型 |
|---|---|---|---|
| `ChargeMonitor.App` | `net8.0-windows` (WPF) | 窗口、托盘、迷你条、校准向导、截图与自检入口 | `MainWindow`、`MiniBarWindow`、`CalibrationWindow`、`TrayService` |
| `ChargeMonitor.Sources` | `net8.0-windows` | 取数、估算、平滑、负载生成 | `PowerPipeline`、`BatterySource`、`CpuPowerSource`、`CpuLoadGenerator` |
| `ChargeMonitor.Core` | `net8.0-windows` | 数据模型、采样调度、历史缓冲（1 小时）、配置、导出、校准求解 | `PowerSnapshot`、`SamplingScheduler`、`CalibrationSolver` |
| `ChargeMonitor.Interop` | `net8.0-windows` | P/Invoke 封装、GDI 托盘绘制、无边框窗口 | `BatteryDevice`、`PdhCounter`、`TrayIcon`、`BrightnessSensor` |

### 数据是怎么变成读数的

![数据流](docs/images/dataflow.svg)

估算公式（每个系数都可以被校准替换）：

```
P_in = baseline + k_cpu · P_cpu + k_bl · 亮度% + k_chg · P_charge
```

几处工程细节，都是被真实数据逼出来的：

- **充电项单独慢平滑**（α = 0.18）：电池进入恒压末期会在 0 W 和十几瓦之间反复跳，直接平滑总量会让读数抖；总量本身只做轻平滑（α = 0.5）。
- **AC 状态两帧去抖**：个别机型带载瞬间会把 `ACLineStatus` 报成 0，直接采信会让趋势断线、卡片闪一下"未接电源"。连续两次一致才切换。
- **CPU 预热 2.5 秒**：PDH 速率计数器首帧会带启动尖峰（实测 53 W），预热期内返回 `null`，界面显示"正在读取 CPU 功耗…"而不是先给一个偏小的数。
- **短缺口补齐**：采样丢失 ≤3 点时用线性插值补上，避免曲线出现锯齿断口。
- **趋势图固定 60 秒窗口**：只按时间裁剪样本，不按条数。睡眠/休眠唤醒后时间戳会跳过几分钟，旧样本一律丢弃重画——否则横轴会被拉到 1000 秒以上，最近一分钟的波动被压成一条直线。
- **软件渲染**：本机存在多个显示适配器，WPF 硬件渲染会额外占上百 MB，而界面只有静态文本和一条折线，`RenderMode.SoftwareOnly` 反而更省。

### 校准是怎么算的

**路线 A · 充电器标定**（`CalibrationSolver.Solve`）

把每次采集当成一个方程 `y = b + k_cpu·c + k_bl·l + k_chg·q`，对 4 个未知数做带弱先验的最小二乘（Tikhonov，`FrozenSigma = 1e-3`）。按样本数分层释放自由度，避免样本少时把系数拟合飞：

| 样本数 | 放开的参数 | 结果 |
|---|---|---|
| 1 点 | 只调 `baseline` | 整体偏差被吃掉，斜率保持默认 |
| 2 点 | `baseline` + `k_cpu` | 静置 / 满载两点即可定斜率 |
| ≥ 3 点 | 全部 4 个 | 带亮度、带充电的样本一起解 |

回归完成后输出 **RMS 残差**，残差 > 1.5 W 说明采样期间负载没稳住，界面会提示重测。

**路线 B · 电池自校准**（`CalibrationSolver.FitDc`）

不需要任何外设：拔掉适配器，软件自动跑「静置」和「中载」两档，用电池放电 `Rate` 作为真值做两档线性回归：

```
P_dc = b_dc + k_dc · P_cpu
```

得到直流侧模型后按链路效率换算到适配器侧：`P_usbc = P_dc / η`（η 默认 0.90，充电时再叠加 `η_chg = 0.95`）。两档的 CPU 跨度必须 ≥ 4 W，否则斜率不可信——实测中 85% 档会让电池反向放电（适配器已经满载），程序检测到 `BatteryWatts < -1.5` 会拦下并提示降档。

> 内置的回归自检：`--dctest` 用真值 9.5 W / 1.02 造样本，解出 9.34 W / 1.028（RMS 0.38 W），η 反算 0.910；`--caltest` 5 点还原 4 个系数，RMS 0.04。

## 下载与安装

不想自己编译的话，直接去 [**Releases**](https://github.com/lb0621/LaptopChargeMonitor/releases/latest) 下现成的 exe。两个包功能完全一样，只是打包方式不同：

| 包 | 大小 | 需要 .NET 运行时吗 | 适合谁 |
|---|---|---|---|
| **推荐 · portable**<br>`ChargeMonitor-v1.0.1-win-x64-portable.zip` | 约 65 MB | **不需要** | 绝大多数人。解压双击就能用，换台机器拷走也能跑 |
| 轻量 · lite<br>`ChargeMonitor-v1.0.1-win-x64-lite.zip` | 约 0.24 MB<br>（解压后 450 KB） | 需要 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) | 机器上已经装过运行时的（开发者居多） |

> 两个包解压出来都是**同一个** `ChargeMonitor.exe`，功能、配置、数据格式完全一致，随时可以互换。

仓库里 `dist/ChargeMonitor.exe` 是同一份**轻量版**源码产物，只是没打包成 zip，方便直接点开下载。

### 安装步骤

1. 把 zip **解压到一个固定目录**，例如 `D:\Tools\ChargeMonitor\`。别放 `C:\Program Files`（本程序不需要管理员权限，放那儿每次启动都会被 UAC 拦），也别在压缩包里直接双击（会解压到临时目录，设置存不住）。
2. 双击 `ChargeMonitor.exe`。
3. 首次运行 Windows 可能提示「Windows 已保护你的电脑」——点 **更多信息 → 仍要运行**。exe 没买代码签名证书，这是正常现象，不是病毒。
4. 程序打开主窗口，同时常驻托盘。**关窗口不等于退出**，只是收到托盘；真退出用托盘图标右键 → 退出。

### 开机自启（可选）

`Win + R` 输入 `shell:startup` 回车，把 `ChargeMonitor.exe` 的**快捷方式**拖进打开的文件夹。不建议把 exe 本体拖进去。

### 卸载

1. 托盘右键退出程序；
2. 删掉解压出来的文件夹；
3. 删掉 `%LOCALAPPDATA%\ChargeMonitor`（设置、校准系数、历史记录都在这里，不删的话重装后配置还在）。

## 编译与运行

### 环境要求

- Windows 10 1809+ / Windows 11，x64
- 开发：[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（8.0.400+）
- 运行：**.NET 8 Desktop Runtime**（若按下方方式发布为单文件，仍需目标机安装运行时；想要完全绿色可加 `--self-contained true`，体积约 70 MB）

### 直接运行（不编译）

仓库里已经放了一份编译好的轻量版：[`dist/ChargeMonitor.exe`](dist/ChargeMonitor.exe)，下载后双击即可，前提是目标机装了 **.NET 8 Desktop Runtime**。不想装运行时就用上面 Release 里的 portable 包。

### 编译

仓库没有 `.sln`，直接对 App 项目操作即可，三个类库会被自动引用编译：

```bash
git clone https://github.com/lb0621/LaptopChargeMonitor.git
cd laptop-charge-monitor

dotnet build src/ChargeMonitor.App/ChargeMonitor.App.csproj -c Release
```

> 提示：若提示 `'dotnet' 不是内部或外部命令`，说明 SDK 不在 PATH 里。把 `%LOCALAPPDATA%\Microsoft\dotnet` 加进 PATH，或直接用该目录下的 `dotnet.exe` 执行上面的命令。

### 运行

```bash
dotnet run --project src/ChargeMonitor.App/ChargeMonitor.App.csproj
```

也可以直接双击编译产物：

```
src/ChargeMonitor.App/bin/Release/net8.0-windows/ChargeMonitor.exe
```

### 发布单文件

**轻量版**（依赖目标机的 .NET 8 Desktop Runtime，约 450 KB）：

```bash
dotnet publish src/ChargeMonitor.App/ChargeMonitor.App.csproj \
  -c Release -r win-x64 --self-contained false \
  -p:PublishSingleFile=true -o dist
```

**自包含版**（把运行时打进 exe，约 65 MB，拷到任何 x64 Windows 都能直接跑）：

```bash
dotnet publish src/ChargeMonitor.App/ChargeMonitor.App.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -o dist-portable
```

`IncludeNativeLibrariesForSelfExtract` 不能省：WPF 依赖的原生 DLL 必须内嵌，否则打出来的"单文件"旁边还会掉一堆 dll。

产物无需安装、无需管理员权限。若发布时报"文件被占用"，先关掉正在运行的实例再重试（`dist/*.exe` 被占用时 MSBuild 会静默跳过复制）。

仓库里的 [`scripts/publish.ps1`](scripts/publish.ps1) 把"结束旧进程 → 清掉旧产物 → 发布"三步合成了一条命令，日常迭代直接用它：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
```

## 使用说明

### 主界面

- **功率 / 电压电流**：切换卡片口径。电压电流视图下电流由功率与电压推算，卡片副标题会标注来源。
- **迷你条**：打开设置窗口，勾选是否显示、选择排版，点选即时预览。
- **刷新 1 秒**：在 0.5 / 1 / 2 / 5 / 10 秒之间切换。间隔越短曲线越细，但 CPU 占用略高。
- **记录 / 导出**：见下文。
- **校准**：打开校准向导。
- 关闭主窗口 = **收起到托盘**，不是退出；退出请用托盘右键菜单。

每个按钮都有悬停说明，不用先点错一遍才知道它做什么：

![悬停提示](docs/images/tooltip.png)

### 迷你条

- 触发时机：主窗口最小化、或点击关闭收起后显示；在设置里可以整体关闭。
- 位置：默认吸附任务栏右下角，可用鼠标拖动，位置会被记住。
- 内容随样式变化：双值（输入 + 电池）、单值（仅输入）、三值（输入 + 电压 + 电流）、双行（上行输入，下行电池功率与电量）。
- 双值及以上样式强制带 `W` 单位，避免和百分比混淆。

### 记录与导出

1. 点「记录」开始采样，按钮旁显示已记录条数与时长；
2. 再点一次停止；
3. 点「导出」选择保存位置，文件名自动按起止时间生成：

```
充放电记录_20261202-120606_20261202-120610.csv
```

CSV 为 UTF-8，列包括时间戳、适配器输入功率、电池功率、电压、电流、电量、CPU 功耗与备注。

### 两种校准方式

**A. 充电器标定（推荐，需要带功率显示的充电器 / 功率计）**

1. 把屏幕亮度调到平时常用的位置，**之后不要再动**（亮度不可读的机型会把它算进基线，变亮度等于换了一个基线）。
2. 打开校准窗口，插入充电器。
3. 选择一个负载档位（静置 / 30% / 60%），点「稳定负载」，等右侧显示"可以采集"（软件会把 CPU 钉在该档位，等读数趋势平稳，最长 18 秒兜底）。
4. 读充电器屏幕上的输出功率，填进输入框，点「采集」。**换一个档位重复 3~5 次**，档位跨度越大越好。
5. 点「求解并应用」。窗口底部会显示新的四个系数与 RMS 残差。

**B. 电池自校准（无需外设，约 50 秒）**

1. **拔掉适配器**，关掉浏览器、聊天工具等常驻吃 CPU 的程序。
2. 切到「电池自校准」页，点「开始自校准」。
3. 软件自动跑「静置 → 中载」两个档位，全程约 50 秒，期间不要操作电脑。
4. 结束后显示拟合出的基线、CPU 系数与误差，点「求解并应用」。
5. 想要适配器侧读数，插回充电器后再采 1 个点，软件会用它反解链路效率 η。

**怎么判断这次校准靠不靠谱**

- CPU 系数落在 **0.9 ~ 1.15** 之间属正常；明显偏离说明档位没拉开或采样期负载在漂。
- RMS 残差 **< 1 W** 很好，1~1.5 W 可接受，> 1.5 W 建议重测。
- 基线 > 20 W 说明还有未被 CPU 计数器覆盖的固定负载（独显、外接屏等），需要提高基线或改用充电器标定。

## 实测环境与校准记录

README 里的数字不是编的。下面这台机器就是主力测试环境，所有系数都来自它。

| 项目 | 实测 |
|---|---|
| 机型 | Lenovo ThinkBook 16 G4+ IAP（MTM 21CY） |
| CPU / 电池 | i5-12500H / L21M4PD8，满充 63.8 Wh，健康度 90% |
| 屏显充电器 | 酷态科 10 Ultra（Cuktech，自带功率显示，作为校准真值） |
| 静置档 | CPU 9.1 W → 电池放电 17.8 W（14 个样本） |
| 中载档（55%） | CPU 37.3 W → 电池放电 47.5 W（14 个样本） |
| 自校准拟合 | 直流基线 8.2 W、CPU 系数 ×1.06、残差 ≤ 0.6 W |
| 换算到适配器侧（η=0.90） | 基线 9.1 W、CPU 系数 1.18 |
| 未校准默认值 | 基线 8.0 W、CPU 1.06、亮度 0.045 W/%、充电 1.09 |

这台机器上几个具体的坑，也一并记下来，方便同型号的人对照：

- **亮度三路全废**：dxva2、DDC/CI VCP 0x10、WMI `WmiMonitorBrightness` 全部返回 0 或失败，所以 `k_亮度` 实际不参与计算，屏幕功耗被并进基线——**换亮度等于换基线**，校准前务必先把亮度定死。
- **系统功率计恒 0**：`\Power Meter(_Total)\Power` 一直读 0，不能当基准真值，只能信电池放电 `Rate`。
- **85% 档会反向放电**：适配器满载后电池开始放电，`BatteryWatts` 变负，程序会拦下并提示降到 60% 档。
- **满电浮充读数**：电池 0.0 W、CPU 13.2 W 时，适配器侧估算约 21.6 W，与屏显充电器读数基本对得上。

换一台机器，这些系数都不通用，**必须重新校准**——尤其是基线，它跟屏幕、内存、SSD、风扇数量直接相关。

## 精度与局限

这个项目**不假装自己是功率计**。以下都是实测结论，写在这里避免误解：

| 项目 | 现状 |
|---|---|
| 适配器输入功率 | 估算值。未校准时误差约 ±15~25%；充电器标定后典型 ±1~2 W |
| 电池功率 | 驱动原生 `Rate`，误差 < 1 W；部分机型只报 `P = U × I` 推算值，备注会标注 |
| 逐口 USB 功率 | **物理上读不到**（USB-A 无采样电路、UCSI 不向用户态开放、厂商私有驱动未签名），相关功能已移除，代码保留在 `--usbdiag` 诊断里 |
| 屏幕亮度 | 三条路（dxva2 / DDC-CI VCP 0x10 / WMI）在部分机型全部失败，此时亮度项为 0，屏幕功耗并入基线 |
| 系统级功率计 | `\Power Meter(_Total)\Power` 在很多轻薄本上恒为 0，不能当基准真值 |
| 瞬时尖峰 | 采样间隔 0.5~10 s，抓不到毫秒级尖峰；需要示波器级别的请用硬件功率计 |

另外：本工具**不需要管理员权限**，不装驱动、不写注册表、不联网，全部数据只落在 `%LOCALAPPDATA%\ChargeMonitor\`。

## 命令行参数

发布版同样支持，方便排查问题（输出写入 exe 同级的 `shots/` 目录）：

| 参数 | 作用 |
|---|---|
| `--diag` | 枚举电池设备与能力位，输出 `diag.txt` |
| `--selftest` | 连续采样 14 次 + 导出 CSV，验收三条取数通道 |
| `--probe` | 亮度读数可用性与耗时、估算分解 |
| `--caltest` | 校准求解器回归测试（已知系数造样本） |
| `--dctest` | 电池自校准求解器回归测试 + η 反算 |
| `--loadtest` | 负载发生器验证：静置 6 s → 60% 负载 26 s |
| `--usbdiag` | USB 拓扑与逐口功率可读性诊断 |
| `--makeicon` | 重新生成 `app.ico`（16~256 多尺寸） |
| `--shot*` | 开发用界面截图（`--shotdelay=N` 可等 N 秒再拍，用于拍满 60 秒趋势），非开发用途可忽略 |

## 配置与数据位置

```
%LOCALAPPDATA%\ChargeMonitor\
├── settings.json      # 采样间隔、迷你条开关与样式、额定功率、基线
└── calibration.json   # 校准系数、样本数、RMS 残差、校准时间
```

两个文件都是可读 JSON，删除即恢复默认。设置写入采用「临时文件 + 替换」，断电不会写坏。

## 目录结构

```
laptop_charge_monitor/
├── src/
│   ├── ChargeMonitor.App/           # WPF 界面层
│   │   ├── MainWindow.xaml(.cs)     # 主窗口：卡片、趋势图、记录导出
│   │   ├── MiniBarWindow.xaml(.cs)  # 迷你条：4 种排版、右下角吸附
│   │   ├── MiniBarSettingsWindow.*  # 迷你条设置与预览
│   │   ├── CalibrationWindow.*      # 两种校准向导
│   │   ├── TrayService.cs           # 托盘菜单与状态机
│   │   ├── AppIconArt.cs            # 程序图标矢量绘制 → ICO
│   │   └── Themes/Dark.xaml         # 深色主题与控件样式
│   ├── ChargeMonitor.Sources/       # 取数与估算
│   │   ├── PowerPipeline.cs         # 核心：四路信号 → 快照
│   │   ├── BatterySource.cs         # 电池采样与充放电状态判断
│   │   ├── CpuPowerSource.cs        # PDH 封装功耗，含预热
│   │   ├── CpuLoadGenerator.cs      # 可调档位的负载发生器
│   │   └── CapabilityProbe.cs       # 硬件能力探测
│   ├── ChargeMonitor.Core/          # 领域模型（无第三方依赖）
│   │   ├── Models/PowerSnapshot.cs
│   │   ├── Sampling/SamplingScheduler.cs
│   │   ├── History/HistoryBuffer.cs
│   │   └── Services/                # 设置、导出、校准求解
│   └── ChargeMonitor.Interop/       # 原生互操作
│       ├── NativeMethods.cs         # 全部 P/Invoke 声明
│       ├── BatteryDevice.cs         # 电池 IOCTL 封装
│       ├── PdhCounter.cs            # 性能计数器
│       ├── TrayIcon.cs              # GDI 托盘图标绘制
│       ├── BrightnessSensor.cs      # 亮度三路回退
│       └── WindowChrome.cs          # 无边框窗口命中测试
├── docs/images/                     # README 截图与架构图
├── scripts/publish.ps1              # 一键编译并发布到 dist/
└── dist/ChargeMonitor.exe           # 已编译好的单文件发布版
```

## 路线图

- [x] 适配器输入功率估算 + 四参数校准
- [x] 电池模式自校准（无需外设）
- [x] 迷你条四种排版、独立开关、右下角吸附
- [x] CSV 记录导出、按起止时间命名
- [x] 托盘数字图标、单实例、低占用渲染
- [ ] 设置页：适配器额定功率、亮度档位补偿、开机自启
- [ ] 硬件能力页：本机哪些读数可用、哪些被系统挡住
- [ ] 趋势图缩放与区间统计（平均 / 峰值 / 积分电量）
- [ ] 中英文界面切换

## 常见问题

**Q：为什么读数和充电器上的数字差几瓦？**
A：适配器功率是估算。先做一次充电器标定，误差通常能压到 1~2 W。另外充电器屏幕本身也有 ±2% 精度与刷新延迟，两边不要盯着小数位比。

**Q：为什么适配器功率偶尔显示"—"？**
A：三种情况：CPU 计数器预热中（前 2.5 秒）、用电池供电、PDH 计数器不可用。卡片下方的小字会说明原因。

**Q：托盘图标和主界面的数字为什么差 0.1~0.2 W？**
A：托盘是取整后的整数显示，主界面保留一位小数，且两者采样时刻可能差一个节拍。

**Q：合盖睡眠再打开，趋势图为什么从空白开始？**
A：趋势图是固定 60 秒窗口。唤醒时旧样本已经落在窗口之外，会被直接丢弃重画——总比画一条"横跨睡眠两小时"的假直线、把最近一分钟压成水平线要好。

**Q：需要管理员权限吗？会联网吗？**
A：都不需要。不装驱动、不写注册表、不发任何网络请求。

**Q：台式机能用吗？**
A：能启动，但没有电池，电池相关读数全部不可用，只剩 CPU 功耗，意义不大。

**Q：杀毒软件报警？**
A：单文件发布的自解压 exe 容易被启发式误报。可以改用非单文件发布，或自行从源码编译。

## 关于更准确的功率估计（欢迎赐教）

这个项目最大的不确定性全在「适配器输入功率」这一项：官方没有接口，只能估算。现在用的是四参数线性模型 + 两到四个标定点，够用，但谈不上优雅。

**如果你知道更准的做法，非常欢迎开 Issue 或 PR**——哪怕只是一条线索、一个寄存器名、一份机型实测数据，对这个项目都是实打实的帮助。

已经被验证走不通的（别再踩一遍）：

- **逐口 USB 功率**：USB-A 没有采样电阻；UCSI 不向用户态暴露功率；厂商私有驱动需要云签名。
- **系统级功率计**：`\Power Meter(_Total)\Power` 在本机恒为 0，没有 RAPL PSys 的等价物。
- **PD 协商结果**：USB-C 协商出来的档位不对用户态开放，拿不到"实际抽了多少瓦"。
- **屏幕亮度**：dxva2 / DDC-CI / WMI 三条路全挂，只能把面板功耗并入基线。

想尝试但还没做的方向：

- **能量守恒长周期对账**：取 10 分钟窗口，用电池 ΔWh 与适配器侧积分能量互相校验，逼出系统性的系数偏差。
- **C-State / P-State 建模**：用驻留时间与频率分布替代"封装功耗 × 单一系数"，对 i5-12500H 这种大小核混排的 U 更公平。
- **平台预算交叉校验**：读 ACPI `_PSS` / `PPC` 或 EC 里的平台功耗上限，作为估算值的上界约束。
- **非线性 / 学习型模型**：采集一批（CPU、亮度、充电功率、充电器真值）样本，用非线性回归或小模型替代线性式子。
- **直接问充电器**：部分 PD 充电器支持读取实时输出，如果你有可用的私有协议线索，欢迎告知。

评判标准很简单：在同一台机器上对比屏显充电器，**稳态误差能稳定进入 ±1 W，且不需要用户手填一堆参数**。

## 参与贡献

欢迎提 Issue 和 PR。改动前建议先跑一遍自检，确认没有破坏取数链路：

```bash
dotnet run --project src/ChargeMonitor.App/ChargeMonitor.App.csproj -- --selftest
dotnet run --project src/ChargeMonitor.App/ChargeMonitor.App.csproj -- --caltest
dotnet run --project src/ChargeMonitor.App/ChargeMonitor.App.csproj -- --dctest
```

新增机型适配时，最有价值的信息是 `--diag`、`--probe`、`--usbdiag` 三份输出（不含任何个人信息）。

代码风格：文件内注释解释"为什么"而不是"是什么"，硬件相关的魔数必须写明来源机型与实测依据。

## 许可证

[MIT](LICENSE) © 2026

## 免责声明

本项目为个人学习与自用工具，读数仅供参考，**不可用于计量、计费或安全关键场景**。因依赖未公开的系统接口，不同机型、不同驱动版本的表现可能差异很大。使用本工具造成的任何后果由使用者自行承担。
