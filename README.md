<p align="center"><img src="docs/assets/logo.png" width="88" alt="OpenRevelare"></p>

# OpenRevelare for macOS

用数码相机翻拍或扫描仪正扫得到负片后，可以整卷去色罩、逐张调色，再导出成片。本项目是 [Toshihiko-Lin / Open-Revelare](https://github.com/Toshihiko-Lin/Open-Revelare) 的独立维护分支，基于 [v1.12.3 · bdfd10f](https://github.com/Toshihiko-Lin/Open-Revelare/tree/bdfd10f685770490ad17cd9434aef2e80f8f7739)。原项目提供胶片反转、卷管理、色彩管线与桌面编辑器。本分支重点改进片基识别、胶片颗粒保护、预览与导出一致性，以及 Mac 上的编辑体验。

**本分支只支持 macOS。** 当前发布 Apple Silicon 原生安装包，未提供 Intel Mac 版本。需要 Windows 或 Linux 版本请访问[上游项目](https://github.com/Toshihiko-Lin/Open-Revelare/releases)。

[下载 Apple Silicon 版 DMG](https://github.com/gdtydm/Open-Revelare/releases/download/v1.12.3.1/OpenRevelare-1.12.3.1-arm64.dmg) · [发布说明与 SHA-256](https://github.com/gdtydm/Open-Revelare/releases/tag/v1.12.3.1) · [English](README.en.md) · [使用指南](src/OpenRevelare.Gui/Assets/docs/FIRST-ROLL.md)

**分屏对比线** 已加入 `finishing-module-comparison` 分支。上方 v1.12.3.1 安装包发布于此功能之前。要使用分屏，请按[构建与验证](#构建与验证)从当前分支构建。

## 从负片到成片

| 翻拍输入 | 反转结果 |
| --- | --- |
| ![上游示例中的原始负片](docs/assets/reversal-raw.jpg) | ![上游示例中的反转结果](docs/assets/reversal-after.jpg) |

上图沿用上游仓库的工作流示例。下面的色卡由修复前后的代码分别渲染，专门展示本分支对校准偏色的修复。

### 拖动分界线，对比去色罩前后

在编辑界面打开一张负片，点击工具栏「负片」旁的 **分屏**，或按 **`Y`**。竖线左侧显示去色罩前的负片，右侧显示当前成片，包括已启用的 Finishing 调整。

| 操作 | 效果 |
| --- | --- |
| 左右拖动竖线或中央手柄 | 在同一位置检查两侧的颜色、亮部和阴影 |
| 双击分界线 | 回到当前可见画面的中间 |
| 缩放、平移或旋转 | 两侧保持对齐，放大时按需加载原图细节 |
| 按 `Esc` 或再次按 `Y` | 退出分屏。切换照片也会自动退出 |

分屏只改变预览。拖动时复用两侧画面，直方图继续反映成片，导出不含负片或分界线。启用镜头畸变校正时，左侧放大后沿用已对齐的预览，以免原图局部与成片错位。若只想比较调色前后，使用 **Finishing 对比** 即可保留去色罩效果。

## 安装

1. 下载上方 DMG。应用内含 .NET 运行环境，日常使用无需安装 SDK。
2. 如需校验，把 DMG 与同一 Release 的 [SHA256SUMS.txt](https://github.com/gdtydm/Open-Revelare/releases/download/v1.12.3.1/SHA256SUMS.txt) 放到同一目录，在该目录执行 `shasum -a 256 -c SHA256SUMS.txt`。校验不通过时请停止安装。
3. 退出旧版，打开 DMG，将 **OpenRevelare.app** 拖到 **Applications**，推出磁盘映像后从「应用程序」启动。与上游安装包同名，同时保留两版时请先备份旧版。
4. 该版本采用本地 ad-hoc 签名，未经过 Apple 公证。如果 macOS 拦截首次启动，请在确认下载来源和校验结果后，查看「系统设置 → 隐私与安全性」中的提示。遇到文件损坏或校验错误请重新下载。

本分支的应用更新指向 [gdtydm/Open-Revelare Releases](https://github.com/gdtydm/Open-Revelare/releases)。原项目和可选模型的发布渠道独立维护。

## 相比上游做了哪些修改

### 1. 片边识别和整卷反转

- **移除橙色色罩门槛。** 窄片边与宽片边都按亮度分布、边缘连续性、画面边界的亮度变化和采样区 RGB 稳定性判断。各通道无需满足特定大小顺序。支持中性、浅色及偏青、偏绿、偏紫的片基候选。
- **部分照片没有片边也能整卷处理。** 保留灯板阈值内的亮度众数估计和整卷中位数。能识别到片边时，汇总有效样本并统计相互一致的帧数。没有可用片边时仍可从画面估算，也可手动指定黑端和亮端。
- **减少误判。** 排除零散亮点、平滑暗角和部分漏光条带。过曝、裁切过紧或形状像片边的画面仍可能干扰自动判断。不要把整卷一致的估计值当作已测得真实片基的保证。
- **两项反转修复。** 片基众数的二次取样遵守原始灯板阈值。单通道触顶时仅限制该通道，另外两个通道保留测量值。

**如何使用**　同卷、同一光源和扫描曝光的底片适合一起处理。先运行「自动（整卷）」，再检查中性区域和暗部。如果扫描店已经裁掉片边，选一张有参考物的照片复核。手动采样时选明亮均匀的未曝光片基，避开齿孔和灯板。整卷都没有清晰参考时可结合画面黑白端微调。已由扫描店反转成正像的文件请避免重复反转。

### 2. 偏色修复对比

两组受控实验分别用 [431877e](https://github.com/gdtydm/Open-Revelare/commit/431877e) 和 [7947548](https://github.com/gdtydm/Open-Revelare/commit/7947548) 的核心库估算片基。每行使用同一份合成负片、同一组亮端密度和 sRGB 编码。观察中间一排灰阶以及下方的暗部渐变。

| 触发条件 | 修复前 | 修复后 |
| --- | --- | --- |
| 灯板与片基亮度接近 | ![修复前，灯板污染片基估计](docs/assets/mac/board-before.png) | ![修复后，灯板被排除](docs/assets/mac/board-after.png) |
| 红通道触顶 | ![修复前，灰阶偏紫](docs/assets/mac/clip-before.png) | ![修复后，灰阶恢复中性](docs/assets/mac/clip-after.png) |

第一组的片基平均透射率为 0.49，灯板为 0.51，分界为 0.50。旧版把蓝通道从 0.220 抬到 0.317，新版恢复到 0.220。第二组的真实参考值为 `1.0 / 0.4 / 0.1`，旧版将绿蓝通道都改成 0.2，新版保留了 0.4 和 0.1。已经剪切的红通道细节仍无法恢复。

### 3. 预览、导出与局部放大

- 先处理原始采样点的非线性反转，再缩小正像。预览和导出共用线性光缩放逻辑，减少彩色颗粒、细线和高对比边缘的色差。
- 放大时核对照片、参数和请求区域，丢弃过期结果。局部 HSL 计算额外读取边缘邻域，再裁回显示范围。
- 导出读取已经确认的裁切和成片参数。加强了原片保护、文件写入失败处理与工程恢复。

### 4. 颗粒保护、历史与成片对比

- **八色 HSL** 使用 OKLCh 和邻域判断，让连续色块、细线与孤立彩色颗粒获得不同的调整强度。它不会抹除原片颗粒，大幅调色仍可能改变可见噪点。
- **历史与快照** 按照片保存。在「偏好设置 → 历史记录」中调整每张照片保留的最大步骤数，默认 50 步。命名快照单独保留。
- **Finishing 对比** 支持临时查看整组成片调整前的效果，导出继续使用已保存的编辑。单模块开关保留数值，关闭的模块在预览和导出中均跳过，再次打开即可恢复。
- **响应与内存** 加快首帧调度，复用输入、阶段缓存和 Metal 缓冲。根据可用内存回收可重新计算的内容。整卷分析对符合尺寸条件的样本复用缓冲区，最多并行处理 4 帧。

## 性能与画质数据

### 分屏拖动

在 Apple M4 Pro 上，用一张 6048 × 4011 的负片和 1378 × 814 的 Metal 预览区测试。每种缩放模式模拟 3 轮拖动，每轮以 120 Hz 更新分界线位置 240 次。下表比较分屏初版和省去重复布局后的版本，单位为毫秒。

| 预览模式 | 初版中位数 | 优化后中位数 | 初版 P95 | 优化后 P95 |
| --- | ---: | ---: | ---: | ---: |
| 适应窗口 | 6.18 | 6.25 | 15.95 | 8.65 |
| 100% 原大 | 7.39 | 6.61 | 17.93 | 9.17 |

计时从模拟输入入队到 Metal 纹理上传完成，仅统计实际提交的更新。系统未返回有效的上屏时间，因此不含显示器等待时间。同一张样片开关分屏各导出一次 1800 × 1194 的 16 位 sRGB TIFF，两份文件逐字节一致。

### 片基分析

Apple M4 Pro，.NET 8 Release。基线为两处反转修复完成后的工作区，新版加入不依赖片基颜色的识别、有限并行和亮端筛选。每次 12 张 512 × 342 合成分析图，预热 3 次后计时 21 次，共 3 轮，取各轮中位数的中位数。仅计内存中的片基估算，不含文件读取、解码、预览渲染和导出。

| 12 张一组 | 优化前 | 优化后 | 识别结果 |
| --- | ---: | ---: | --- |
| 橙色窄片边 | 4.10 ms | 1.05 ms | 数值一致 |
| 橙色宽片边 | 9.13 ms | 2.55 ms | 数值一致 |
| 中性片边 | 136.14 ms | 1.03 ms | 从画面估算改为识别片边 |
| 青色片边 | 138.11 ms | 1.05 ms | 从画面估算改为识别片边 |
| 已有灯板阈值 | 4.54 ms | 1.27 ms | 数值一致 |
| 8 张露边，4 张裁去片边 | 8.90 ms | 2.44 ms | 两版均有 8 张支持 |
| 全部无片边 | 140.44 ms | 7.08 ms | 数值一致 |

中性和青色样本的耗时差异包含识别路径的变化。对没有片边的扫描件，新版先筛选亮端候选，再用原始精度排序。遇到并列边界或异常峰值时恢复完整排序。180 组随机、量化和过曝输入的画面估算结果与原算法相同。

### 预览与导出一致性

早期对照使用同一张 6048 × 4008 的 16 位 TIFF，Managed V2、sRGB、GPU 自动、HSL 归零。各版本以自身稳定预览尺寸导出同尺寸的无锐化 TIFF，再比较 RGB 样本。数据来自历史提交，未将不同尺寸当作同画质速度对比。

| 指标 | 上游 bdfd10f | 本分支 39925ab |
| --- | ---: | ---: |
| 比较尺寸 | 1512 × 1002 | 1600 × 1060 |
| 通道平均绝对差，满量程 65535 | 1831.17 | 0.124 |
| 任一通道绝对差超过 257 的像素比例 | 55.79% | 0% |

结果只代表这一组输入和输出设置。显示器 ICC、输出色域、HDR、锐化和有损编码都会影响视觉比较。发布前还在一张 6048 × 4011 的真实负片上验证了单张自动反转，边缘算法优化前后的 1800 × 1194、16 位 sRGB TIFF 逐像素相同。

## 构建与验证

在 Apple Silicon Mac 上安装 .NET 8 SDK、Xcode Command Line Tools、CMake 和 Python 3.12+。首次构建需要联网取得项目锁定的原生依赖。请从同一份源码构建 Metal 库和托管程序。

```bash
git clone --branch finishing-module-comparison https://github.com/gdtydm/Open-Revelare.git
cd Open-Revelare
bash packaging/lcms/build-unix.sh
bash packaging/libraw/build-unix.sh
python3 packaging/compute/build.py
MACOSX_DEPLOYMENT_TARGET=11.0 python3 packaging/heif/build.py
bash packaging/macos/build-macos-presenter.sh
python3 packaging/ci/verify-native.py osx-arm64
dotnet test OpenRevelare.sln -c Release
bash packaging/macos/build-app.sh --arch arm64 --dmg
```

应用在 `publish/OpenRevelare.app`，磁盘映像在 `installer/`。详细流程见 [macOS 打包任务](.github/workflows/release.yml)。可查阅[片基回归测试](src/OpenRevelare.Core.Tests/Core/Calibration/CalibrationConfidenceTests.cs)、[HSL 测试](src/OpenRevelare.Core.Tests/Core/Color/HslMixerTests.cs)和[预览一致性测试](src/OpenRevelare.Tests/Gui/ViewModels/PhotoPreviewParityTests.cs)。

## 来源与许可

感谢 [Toshihiko-Lin 与原项目贡献者](https://github.com/Toshihiko-Lin/Open-Revelare/graphs/contributors)。本分支沿用 [GPL-3.0-only](LICENSE)，第三方组件见 [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt)。自动除尘相关工作来自 [PURE Neg](https://github.com/easonzhangbin/PURENeg) 和 [film-dust](https://github.com/magholmes/film-dust)。可选 Deep-WB 模型权重未包含在安装包内，单独适用 [模型许可](models/README.md)。
