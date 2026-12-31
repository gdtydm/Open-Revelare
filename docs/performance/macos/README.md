# macOS 画质与性能实测

[返回中文首页](../../../README.md) · [English overview](../../../README.en.md)

这些数据来自开发过程中保存的分阶段实验，硬件为 Apple M4 Pro，使用 macOS arm64 和 .NET 8 Release。各项实验的起点不同。只有第一组包含上游 v1.12.3 的实测。后面三组分别衡量 HSL 重构、整卷片基估算和分屏拖动的变化。百分比按 CSV 中的原始计时计算，表中耗时经过四舍五入。

| 本地记录 | 内容 | 样本量 |
| --- | --- | ---: |
| [preview-timing.csv](preview-timing.csv) | 打开工程、曝光、松手与 16 位像素误差 | 3 个版本 × 5 个进程 |
| [hsl-timing.csv](hsl-timing.csv) | 色相和明度的首次及连续操作 | 620 次更新 |
| [film-base.csv](film-base.csv) | 片基估算时间、托管分配、证据类型、支持帧数、RGB | 42 组统计 |
| [split-latency.csv](split-latency.csv) | 分屏位置更新入队到 Metal 上传完成的延迟 | 2,852 次已提交更新 |

## 预览与导出

[上游 bdfd10f](https://github.com/Toshihiko-Lin/Open-Revelare/tree/bdfd10f685770490ad17cd9434aef2e80f8f7739) → [统一渲染 c74e9a7](https://github.com/gdtydm/Open-Revelare/commit/c74e9a7) → [优化后 39925ab](https://github.com/gdtydm/Open-Revelare/commit/39925ab)。每个版本使用对应的 Metal 库。机器内存为 24 GiB，SDK 为 8.0.419。

测试把同一扫描的 16 位 TIFF 副本从 6048 × 4011 裁到 6048 × 4008，避开旧版整数缩放时不完整的末行。每版在无窗口 Avalonia 环境中打开同一工程，使用 Managed V2、sRGB、GPU 自动、HSL 归零。上游版与优化版交替运行，统一渲染版单独复测。未清空操作系统文件或着色器缓存。

### 颜色误差

以该版本松手后的稳定预览尺寸导出无锐化、不嵌入 ICC 的 16 位 TIFF。解码后与该版本自己的预览 RGB 逐像素比较，取 16 位码值的绝对差。任一通道差值 **大于 257** 算一个超阈值像素。257 对应一个 8 位色阶。

| 指标 | 上游 bdfd10f | 统一渲染 c74e9a7 | 优化后 39925ab |
| --- | ---: | ---: | ---: |
| 对照尺寸 | 1512 × 1002 | 1600 × 1060 | 1600 × 1060 |
| 通道平均绝对差 | 1831.17 | 0.124 | 0.124 |
| 单通道最大绝对差 | 44,072 | 1.922 | 1.922 |
| 超阈值像素 | 845,280 / 1,515,024 | 0 / 1,696,000 | 0 / 1,696,000 |
| 超阈值比例 | 55.79% | 0% | 0% |

这些数值反映同一版本内部的像素一致性。它们不能换算为感知色差 ΔE，其他照片、输出空间和 HDR 需要单独验证。[颜色一致性测试](../../../src/OpenRevelare.Tests/Gui/ViewModels/PhotoPreviewParityTests.cs) · [线性光缩放测试](../../../src/OpenRevelare.Core.Tests/Core/Imaging/ExactResampleTests.cs)

### 操作耗时

每轮曝光从 0 调到 +0.21 EV，每次增加 0.01 EV。等预览和直方图更新后再调整。连续样本取每轮第 2 至 21 次，共 100 个值。P95 取升序排列的第 95 个样本。计时包含准备、传输和发布，未计入显示器刷新。

| 指标 | 上游 bdfd10f | 统一渲染 c74e9a7 | 优化后 39925ab |
| --- | ---: | ---: | ---: |
| 打开工程到预览就绪，中位数 | 291.98 ms | 908.14 ms | 716.55 ms |
| 拖动预览尺寸 | 756 × 501 | 1600 × 1060 | 1600 × 1060 |
| 连续曝光，中位数 | 13.38 ms | 40.76 ms | 34.76 ms |
| 连续曝光，P95 | 16.46 ms | 49.60 ms | 42.97 ms |
| 最后一次更新完成后松手，中位数 | 41.99 ms | 0.67 ms | 0.48 ms |

打开工程从调用 `OpenProjectAsync` 开始计时，不含启动应用。快速松手时，如果最后一次调整仍在计算，还要等待它完成。高精度路径优化后，首帧、连续曝光中位数及 P95 分别降低 21.1%、14.7% 和 13.4%。旧版拖动预览更小，因此用同尺寸的后两列计算优化幅度。

## HSL 与颗粒

[重构前 7acaa54](https://github.com/gdtydm/Open-Revelare/commit/7acaa54) 与 [重构后 39925ab](https://github.com/gdtydm/Open-Revelare/commit/39925ab) 对应 CSV 中的 `baseline` 和 `new`。使用一张 6048 × 4011 的扫描，预览 1600 × 1061。每轮先调青色色相 −60 到 +60，再导出，随后调红色明度 −45 到 +45。计时到预览和直方图更新为止。Metal 每版 3 轮，CPU 每版 2 轮。每轮每项取 `step=0` 为首次，后 30 次计入连续操作。

| 调整 | 首次中位数，前 → 后 | 连续中位数，前 → 后 |
| --- | ---: | ---: |
| Metal 青色色相 | 44.3 → 60.6 ms | 42.84 → 34.44 ms |
| Metal 红色明度 | 75.0 → 93.4 ms | 34.61 → 29.12 ms |
| CPU 青色色相 | 441.9 → 428.7 ms | 143.95 → 88.58 ms |
| CPU 红色明度 | 155.7 → 116.0 ms | 158.19 → 101.82 ms |

Metal 首次调整耗时上升，连续调整更快。CPU 和 Metal 使用相同的 HSL 颜色增量表。放大局部额外读取一圈邻域，处理后再截回请求区域。[HSL 算法](../../../src/OpenRevelare.Core/Color/HslMixer.cs) · [孤立像素、细线和色块测试](../../../src/OpenRevelare.Core.Tests/Core/Color/HslMixerTests.cs)

### 怎样看对比图

以未调整的照片固定选区。暗部样本取 RGB 最大值小于 48、极差小于 16 的 1,983,277 个像素，统计红通道变化的均方根。红色主体选取红通道在 130 至 230 之间、绿蓝均小于红的 45% 且绿蓝差小于 25 的 18,742 个像素。按 0.2126、0.7152、0.0722 对编码值加权，统计平均增量。两种统计均折算至 0–255。

| 观察方式 | 暗部红通道变化，前 → 后 | 红色主体提亮，前 → 后 |
| --- | ---: | ---: |
| [明度均为 +20](../../assets/mac/hsl-red20.png) | 41.779 → 0.000 | 23.12 → 7.15 |
| [主体提亮接近，+6 → +20](../../assets/mac/hsl-matched.png) | 12.534 → 0.000 | 6.39 → 7.15 |

三列依次为未调整、重构前、重构后。第一组同时包含滑块响应幅度变化，第二组更适合观察相近提亮程度下的颗粒。选区中也有真实物体，不能把均方根解释为噪点数量或降噪率。

## 片基估算

基线为 [431877e](https://github.com/gdtydm/Open-Revelare/commit/431877e) 加上灯板阈值和单通道裁切修复。随后在同一工作区加入片边识别、有限并行和亮端筛选，合入 [7947548](https://github.com/gdtydm/Open-Revelare/commit/7947548)。每组取 12 帧 512 × 342 合成图像，只计内存中的片基估算。每轮预热 3 次，计时 21 次取中位数，下表取 3 轮结果的中位数。

| 场景 | 耗时，前 → 后 | 每次托管分配，前 → 后 | 识别结果 |
| --- | ---: | ---: | --- |
| 橙色窄边 | 4.10 → 1.05 ms | 16,826.1 → 18.7 KB | 数值一致 |
| 橙色宽边 | 9.13 → 2.55 ms | 16,879.9 → 68.2 KB | 数值一致 |
| 中性窄边 | 136.14 → 1.03 ms | 84,120.2 → 18.7 KB | 画面估算 → 片边 |
| 青色窄边 | 138.11 → 1.05 ms | 84,118.6 → 18.7 KB | 画面估算 → 片边 |
| 已知灯板阈值 | 4.54 → 1.27 ms | 28.7 → 31.6 KB | 数值一致 |
| 8 帧有片边、4 帧无片边 | 8.90 → 2.44 ms | 16,843.2 → 34.3 KB | 均有 8 帧支持 |
| 全部无片边 | 140.44 → 7.08 ms | 84,118.6 → 324.9 KB | 数值一致 |

中性与青色样本改变了识别路径。完全无片边时，先筛选亮端候选，再按原精度排序，遇到并列边界或异常峰值时恢复完整排序。独立校验的 180 组随机、量化与过曝输入得到相同的画面估算结果。表中未计读盘、解码、渲染或导出。分配量按 1 KB = 1000 字节换算，包含进程内其他线程，复用的缓存仍占内存。[片基测试](../../../src/OpenRevelare.Core.Tests/Core/Calibration/CalibrationConfidenceTests.cs)

## 分屏拖动

初版与[省去重复布局后的分屏版](https://github.com/gdtydm/Open-Revelare/commit/58982e1) 使用相同的 6048 × 4011 样片与 1378 × 814 的 Metal 预览区。每种缩放模式模拟 3 轮，每轮以 120 Hz 更新分界线位置 240 次。合并过期请求后，每次真正提交的更新在 CSV 中保留一行。P95 取零基升序索引 `round(0.95 × (样本数 − 1))`。

| 模式 | 提交样本，前 → 后 | 中位数，前 → 后 | P95，前 → 后 |
| --- | ---: | ---: | ---: |
| 适应窗口 | 716 → 712 | 6.18 → 6.25 ms | 15.95 → 8.65 ms |
| 100% 原大 | 704 → 720 | 7.39 → 6.61 ms | 17.93 → 9.17 ms |

计时从模拟输入入队到 Metal 纹理上传完成。系统未给出有效的上屏时间，无法推算物理输入到显示的总延迟。另用同一张样片开关分屏各导出一次 1800 × 1194、16 位 sRGB TIFF，两份文件逐字节一致。[合成测试](../../../src/OpenRevelare.Core.Tests/Presentation/ComposedBaseCacheTests.cs) · [缩放与对齐测试](../../../src/OpenRevelare.Tests/Gui/ViewModels/SplitCropAndDustAlignmentTests.cs)

## 在自己的 Mac 上测量

完成[原生依赖构建](../../../README.md#构建与验证)后，可在仓库根目录执行下面的合成基准。每条命令用独立进程运行，分别覆盖 GPU 自动选择和纯 CPU。参数依次为图像高度、可用内存策略、GPU 模式、视图、色彩空间、HSL 和编辑次数。

```bash
dotnet run -c Release --project benchmarks/OpenRevelare.PreviewBenchmark -- --photo 4008 auto Auto fit sRGB neutral 21
dotnet run -c Release --project benchmarks/OpenRevelare.PreviewBenchmark -- --photo 4008 auto Off fit sRGB neutral 21
```

[基准程序](../../../benchmarks/OpenRevelare.PreviewBenchmark/PhotoPreviewBenchmark.cs) 会生成测试输入，测量预览准备和直方图计算。它适合比较本机不同配置，输入和计时范围与上面的实拍工程不同。
