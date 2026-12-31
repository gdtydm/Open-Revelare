<p align="center"><img src="docs/assets/logo.png" width="80" alt="OpenRevelare"></p>

# OpenRevelare for macOS

从相机翻拍的 RAW 或扫描仪正扫的负像 TIFF 开始，整卷去色罩，逐张调色，再导出成片。这个 Apple Silicon 分支基于 [Toshihiko-Lin / Open-Revelare v1.12.3](https://github.com/Toshihiko-Lin/Open-Revelare/tree/v1.12.3)，重点改进了片基识别、胶片颗粒调色和预览与导出的颜色一致性。

[下载 Apple Silicon DMG · v1.12.3.2](https://github.com/gdtydm/Open-Revelare/releases/download/v1.12.3.2/OpenRevelare-1.12.3.2-arm64.dmg) · [发布说明与校验文件](https://github.com/gdtydm/Open-Revelare/releases/tag/v1.12.3.2) · [安装](#安装) · [第一卷指南](src/OpenRevelare.Gui/Assets/docs/FIRST-ROLL.md) · [实测数据](docs/performance/macos/README.md) · [English](README.en.md)

> **v1.12.3.2 新增分屏对比**　安装后在 Develop 中打开一张负片，按 `Y` 即可对比去色罩前后的画面。本版还优化了 Dmin 和 Dmax 拖动预览，支持缩小到原图的 25%，并保留「适应窗口」。本仓库仅维护 Apple Silicon Mac 版，其他平台请参阅[上游发布页](https://github.com/Toshihiko-Lin/Open-Revelare/releases)。

![OpenRevelare 分屏实测。左侧是蓝天花树的原始负片，右侧是同一帧反转后的成片，分界线位于画面中央。](docs/assets/mac/split-view.png)

也可以点击「负片」旁的「分屏」。拖动竖线检查同一处细节，双击居中，按 `Esc` 退出。左右画面同步缩放、平移和旋转。直方图始终反映成片，导出文件不含分界线。

## 相比原版，改变了什么

上游已经提供负片反转、卷管理、调色和导出。下表以 [v1.12.3 · bdfd10f](https://github.com/Toshihiko-Lin/Open-Revelare/tree/bdfd10f685770490ad17cd9434aef2e80f8f7739) 为起点，覆盖本分支[截至分屏版的代码改动](https://github.com/gdtydm/Open-Revelare/compare/bdfd10f685770490ad17cd9434aef2e80f8f7739...4f23fa2c7da09ecef9b5c65919bd9d7eba5c84e9)。

| 修图环节 | 原版行为或限制 | 本分支的改进 |
| --- | --- | --- |
| 整卷去色罩 | 彩负窄片边识别依赖橙色特征，容易漏掉其他底色 | 按片边形态和透射率判断，兼顾窄边、宽边和部分裁边的胶卷 |
| 片基取样 | 灯板可能混入片基，单通道触顶可能连带改变另两个通道 | 二次取样沿用灯板阈值，只限制触顶通道 |
| 预览与导出 | 先缩小负片再反转，颗粒和高反差边缘的颜色可能随尺寸变化 | 先反转原始采样点，再在线性光下缩小正像。缩小导出共用这套计算 |
| 局部调色 | 缺少按色段调整并保护孤立颗粒的工具 | 新增八色 HSL、画面取色与邻域判断，放大局部和全图采用相同规则 |
| 反复试色 | 需要手动记录多个方案或来回修改参数 | 新增逐帧历史、命名快照、跨工程成片预设和七个独立调色开关 |
| 检查效果 | 可切换查看负片，难以同时核对同一位置 | 增加负片与成片分屏，以及保留反转结果的 Finishing 整体对比 |
| 安全导出 | 编辑裁切时可能读取临时视图参数 | 使用已确认的裁切，阻止覆盖原片、工程和参考文件，包括指向这些文件的符号链接 |

**实测摘要**　同一张扫描在本分支拖动时显示的像素量约为上游的 4.48 倍。预览与导出相差超过一个 8 位色阶的像素比例从 55.79% 降到 0%。在分支内保持这一预览尺寸继续优化，首帧耗时降低了 21.1%。[查看耗时与画质取舍](#性能与资源消耗)

## 画质对照

### 预览里调好的颜色，导出后还一样吗？

胶片颗粒里相邻的明暗像素，先平均再反转，与分别反转再平均会得到不同颜色。原版预览和导出在这一步采用了不同顺序。本分支统一了运算顺序，还修复了放大时旧的局部渲染结果覆盖新调整的问题。

在同一张 6048 × 4008 的 16 位 TIFF 上，每个版本分别按自己的稳定预览尺寸导出无锐化 TIFF，再逐像素比较预览与文件。测试采用 Managed V2、sRGB、GPU 自动，HSL 归零。

| 预览与本版导出之间的差异 | 上游 v1.12.3 | 本分支 39925ab |
| --- | ---: | ---: |
| 稳定预览与导出尺寸 | 1512 × 1002 | 1600 × 1060 |
| 通道平均绝对差，满量程 65535 | 1831.17 | 0.124 |
| 任一通道差值超过一个 8 位色阶的像素 | 845,280 / 1,515,024 | 0 / 1,696,000 |
| 对应比例 | **55.79%** | **0%** |

这里的 0% 表示这张样片没有像素超过阈值，最大通道差仍有 1.922 个 16 位码值。显示器 ICC、HDR、锐化和有损编码都可能改变观感。[测试方法与原始记录](docs/performance/macos/README.md#预览与导出)

### 提亮红色时，暗部会不会冒出红点？

在 Finishing → HSL 中分别调整红、橙、黄、绿、青、蓝、紫和洋红的色相、饱和度与明度，也可以从照片中框选颜色。算法在 OKLCh 中计算色彩变化，参考周围 8 个像素的色度方向来决定调整幅度。邻域只控制调色强度，保留原始颗粒和细线。

**从左到右为未调整、分支早期 HSL、新版 HSL。** 中、右两列的红色明度都调到 +20。看中排的红色日期数字，再看上排阴影和下排窗口是否多出红点。

<p align="center"><a href="docs/assets/mac/hsl-red20.png"><img src="docs/assets/mac/hsl-red20.png" width="820" alt="同为红色明度加 20，早期 HSL 提亮了暗部红色颗粒，新版减少了这种变化"></a></p>

相同滑块数值下，早期算法对红色主体的提亮也更强。为减少这个影响，另做了[主体提亮接近的对比图](docs/assets/mac/hsl-matched.png)。早期 +6 与新版 +20 分别让红色主体平均提亮 6.39 和 7.15 级，而暗部低色差区域的红通道变化均方根从 12.534 降至 0.000。数值按 0–255 计，限于这张样片。相邻同色颗粒仍可能被选中。

### 去色罩时，如何减少偏色？

两行均为受控合成负片。每行只改变片基估算代码，固定亮端密度和 sRGB 编码。观察灰阶和底部暗部渐变。

| 触发条件 | 修复前 · 431877e | 修复后 · 7947548 |
| --- | --- | --- |
| 灯板与片基亮度接近 | ![灯板混入片基估计](docs/assets/mac/board-before.png) | ![排除灯板后的灰阶](docs/assets/mac/board-after.png) |
| 红通道触顶 | ![另外两个通道被修改，灰阶偏紫](docs/assets/mac/clip-before.png) | ![保留绿蓝测量值后的灰阶](docs/assets/mac/clip-after.png) |

第一行中，灯板使蓝通道透射率从 0.220 偏移到 0.317，修复后回到 0.220。第二行中，绿、蓝通道原本分别为 0.4 和 0.1，旧算法把两者都改成了 0.2。新版保留了两个有效测量值，已剪切的红通道细节仍无法恢复。

## 整卷处理与逐张调色

1. **在 Film 里统一去色罩。** 将同卷、同光源和同扫描曝光的负片放在一起，运行「自动（整卷）」。窄边和宽边都按边缘连续性、边界亮度变化与 RGB 稳定性筛选，无需指定橙色底片。部分帧被裁去片边时，仍可汇总其他帧的有效样本。
2. **检查黑白端。** 整卷都没有片边时，程序可以根据画面估算。检查中性区域和阴影，必要时手动指定黑端与高光。真实片基应选均匀的未曝光区域，避开齿孔和灯板。扫描店已反转的正像应按正片导入。
3. **在 Finishing 里调整。** 按 <kbd>\</kbd> 暂时查看调色前的正像，保留胶片校准和裁切。需要只比较一项时，分别开关曝光、对比度、饱和度、白平衡、影调、曲线或 HSL。单项关闭会保留数值，预览和导出都会跳过该项。整组临时对比只影响预览。
4. **保留多个方案。** 在「快照与历史」中保存、恢复和删除命名快照。到「偏好设置 → 历史记录 → 每张照片保留的历史步数」调整上限，默认 50 步，最少 1 步。命名快照独立保留。用「成片预设」跨工程复用调色，避免带入其他照片的裁切、除尘和镜头校正。

RGB 直方图共享纵轴，可切换线性或对数计数。计算纵轴峰值时排除纯黑首档，减少扫描黑边对读图的影响。常用滑块支持双击复位。

## 性能与资源消耗

以下为 Apple M4 Pro 上各阶段的实测。每行都标明比较对象。[完整数据、测试条件和 CSV](docs/performance/macos/README.md) 包括首次操作、连续编辑和较慢的样本。

| 操作 | 比较对象 | 优化前 → 后 | 改善 |
| --- | --- | ---: | ---: |
| 打开工程到首帧就绪 | 同为 1600 × 1060 的高精度预览 | 908.14 → 716.55 ms | 耗时降低 21.1% |
| 连续调整曝光 | 同上，中位数 | 40.76 → 34.76 ms | 耗时降低 14.7% |
| 连续调整青色色相 | Metal，HSL 重构前后 | 42.84 → 34.44 ms | 耗时降低 19.6% |
| 12 帧片基估算，8 帧露边 | 同一组合成图，片边优化前后 | 8.90 → 2.44 ms | 处理速度约为原来的 3.6 倍 |
| 12 帧片基估算，全部裁边 | 同上，仅计内存中的估算 | 140.44 → 7.08 ms | 处理速度约为原来的 19.8 倍 |
| 100% 缩放时拖动分界线 | 分屏初版与优化版，提交延迟 P95 | 17.93 → 9.17 ms | 耗时降低 48.8% |

**和上游直接比，画质提升也有代价。** 样片拖动预览从 756 × 501 提升到 1600 × 1060，像素量约为原来的 4.48 倍。打开工程的中位耗时从 292 ms 增至 717 ms，连续调曝光从 13.38 ms 增至 34.76 ms。最后一帧已经就绪时，松手后等待稳定预览的时间从约 42 ms 降到 0.48 ms。

- **首帧和连续编辑**　适用时直接解码 TIFF 到目标行，重叠执行 CPU 校验与 Metal 初始化，复用负片反转、曲线和 HSL 的阶段结果。硬件、精度或内存条件不满足时保留 CPU 路径。
- **内存**　根据总内存和当前可用内存动态调整缓存预算，空闲时优先回收可重算内容。批量片基分析复用缓冲，符合条件时最多并行处理 4 帧。
- **分屏**　拖动时复用两侧画面。放大后按需读取原图局部。启用镜头畸变校正时，负片侧保留已对齐的预览，以免局部错位。

## 安装

1. 下载上方 DMG。应用内含 .NET 运行环境，日常使用无需安装 SDK。
2. 如需校验，把 DMG 与同一 Release 的 [SHA256SUMS.txt](https://github.com/gdtydm/Open-Revelare/releases/download/v1.12.3.2/SHA256SUMS.txt) 放到同一目录，在该目录执行 `shasum -a 256 -c SHA256SUMS.txt`。校验不通过时请停止安装。
3. 退出旧版，打开 DMG，将 **OpenRevelare.app** 拖到 **Applications**，推出磁盘映像后从「应用程序」启动。与上游安装包同名，同时保留两版时请先备份旧版。
4. 该版本采用本地 ad-hoc 签名，未经过 Apple 公证。如果 macOS 拦截首次启动，请在确认下载来源和校验结果后，查看「系统设置 → 隐私与安全性」中的提示。遇到文件损坏或校验错误请重新下载。

本分支的应用更新指向 [gdtydm/Open-Revelare Releases](https://github.com/gdtydm/Open-Revelare/releases)。原项目和可选模型的发布渠道独立维护。

## 构建与验证

在 Apple Silicon Mac 上安装 .NET 8 SDK、Xcode Command Line Tools、CMake 和 Python 3.12+。首次构建需要联网取得项目锁定的原生依赖。请从同一份源码构建 Metal 库和托管程序。

```bash
git clone --branch main https://github.com/gdtydm/Open-Revelare.git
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
