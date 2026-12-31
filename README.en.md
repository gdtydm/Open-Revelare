<p align="center"><img src="docs/assets/logo.png" width="80" alt="OpenRevelare"></p>

# OpenRevelare for macOS

Turn camera RAW files or positive-mode TIFF scans of negatives into finished photographs. Calibrate a roll, refine individual frames and check the result against the negative. This Apple Silicon fork builds on [Toshihiko-Lin/Open-Revelare v1.12.3](https://github.com/Toshihiko-Lin/Open-Revelare/tree/v1.12.3).

[简体中文](README.md) · [Apple Silicon DMG · v1.12.3.2](https://github.com/gdtydm/Open-Revelare/releases/download/v1.12.3.2/OpenRevelare-1.12.3.2-arm64.dmg) · [Release notes and checksum](https://github.com/gdtydm/Open-Revelare/releases/tag/v1.12.3.2) · [Your first roll](src/OpenRevelare.Gui/Assets/docs/FIRST-ROLL.en.md) · [Benchmarks and CSV files](docs/performance/macos/README.md)

> **New in v1.12.3.2** · The DMG now includes split view. Open a negative in Develop and press `Y` to compare it with the finished image. This release also improves preview updates while dragging Dmin or Dmax and adds 25% zoom alongside Fit. This fork maintains Apple Silicon Mac builds only. See [upstream releases](https://github.com/Toshihiko-Lin/Open-Revelare/releases) for other platforms.

![Split view of a flowering tree against the sky. The original negative is on the left and the finished image is on the right.](docs/assets/mac/split-view.png)

You can also click **Split** next to **Negative**. Drag the divider to compare the same detail, double-click to center it, or press `Esc` to exit. Zoom, pan and rotation stay aligned. The histogram and export use the finished image.

## What changed since upstream v1.12.3?

Upstream already provides inversion, roll management, editing and export. These are the [changes through the split-view build](https://github.com/gdtydm/Open-Revelare/compare/bdfd10f685770490ad17cd9434aef2e80f8f7739...4f23fa2c7da09ecef9b5c65919bd9d7eba5c84e9).

| Task | Changes in this fork |
| --- | --- |
| Calibrate a roll | Detect narrow and wide film margins by continuity, brightness transitions and RGB stability. Neutral and cyan bases can now qualify alongside orange ones. Frames with intact edges can support a partially cropped roll. |
| Check a color edit | Compare the negative with the finished image in split view, or press <kbd>\</kbd> to preview the inverted image before Finishing. Both comparisons leave exports unchanged. |
| Adjust individual colors | Sample colors in the image or edit hue, saturation and lightness across eight bands. Neighboring colors help distinguish isolated grains from continuous detail. |
| Save alternatives | Keep per-photo history, named snapshots and reusable finishing presets. Change the default 50 steps per photo in Preferences → History → History steps per photo. Snapshots are stored separately. |
| Isolate adjustments | Toggle exposure, contrast, saturation, white balance, tone, curves or HSL independently. Each toggle preserves values and affects both preview and export. |
| Check shadows | RGB histograms share a vertical scale with linear or logarithmic counts. Ignoring the first black bin when scaling helps keep film borders from obscuring the distribution. |
| Export safely | Use the confirmed crop. Protect source images, projects and reference files from overwrites, including through symlinks. |

## Image quality

### Does the export match the preview?

Averaging grains before nonlinear inversion can shift colors. The fork inverts the original samples first and downsamples the positive in linear light for both preview and resized export. It also prevents stale zoom patches from replacing newer edits.

We compared each version’s settled preview with its own unsharpened 16-bit TIFF export at the same size. Both used a 6048 × 4008 scan, Managed V2, sRGB, automatic GPU selection and neutral HSL.

| Difference within each version | Upstream bdfd10f | Fork 39925ab |
| --- | ---: | ---: |
| Preview and export dimensions | 1512 × 1002 | 1600 × 1060 |
| Mean absolute channel error on a 0–65535 scale | 1831.17 | 0.124 |
| Pixels differing by more than one 8-bit step in any channel | 845,280 / 1,515,024 | 0 / 1,696,000 |
| Share of pixels above this threshold | **55.79%** | **0%** |

The maximum channel error in the fork was still 1.922 on the 16-bit scale. These measurements cover one scan. Display profiles, HDR, sharpening and lossy encoding can affect the result.

### Red lightness and film grain

The columns show the unedited crop, the early HSL implementation and the revised mixer. Both edits use Red Lightness +20. Compare the red date stamp in the middle row with the shadows and window above and below it.

<p align="center"><a href="docs/assets/mac/hsl-red20.png"><img src="docs/assets/mac/hsl-red20.png" width="820" alt="Red lightness at +20 with the old and revised HSL mixer. Isolated red specks stand out less in the revised shadows."></a></p>

The revised slider also has a gentler response. In a [second comparison with similar subject brightness](docs/assets/mac/hsl-matched.png), +6 in the early mixer and +20 in the revised mixer brightened the red subject by 6.39 and 7.15 levels respectively. The RMS change in the red channel of dark, low-chroma pixels fell from 12.534 to 0.000 on a 0–255 scale for this scan. The mixer uses eight neighboring pixels to weight the OKLCh adjustment while retaining the original grain. Clusters of similarly colored grains may still respond.

### Two film-base fixes

These synthetic negatives isolate changes in the film-base estimate. Compare the neutral steps and the shadow gradients in each row.

| Condition | Before · 431877e | After · 7947548 |
| --- | --- | --- |
| Light panel near the film-base brightness | ![Light panel included in the estimate](docs/assets/mac/board-before.png) | ![Panel excluded during resampling](docs/assets/mac/board-after.png) |
| Red channel clipped | ![Other channels changed, introducing a purple cast](docs/assets/mac/clip-before.png) | ![Measured green and blue preserved](docs/assets/mac/clip-after.png) |

Reusing the light-panel threshold during resampling restored estimated blue transmission from 0.317 to 0.220. In the second case, the fix preserves green at 0.4 and blue at 0.1. The old code set both to 0.2. Clipped red detail cannot be recovered.

## Performance on Apple M4 Pro

Each row compares successive implementations **within this fork**. The [test notes and CSV files](docs/performance/macos/README.md) include first-use costs, sample counts and measurement boundaries.

| Operation | Before → after | Measurement |
| --- | ---: | --- |
| Open project to first preview | 908.14 → 716.55 ms | Median at 1600 × 1060, down 21.1% |
| Repeated exposure edits | 40.76 → 34.76 ms | Median at the same size, down 14.7% |
| Repeated Aqua Hue edits | 42.84 → 34.44 ms | Metal median, down 19.6%. First use took longer. |
| Estimate film base, 8 of 12 frames showing borders | 8.90 → 2.44 ms | In-memory synthetic roll, 3.6× speedup |
| Estimate film base, all 12 frames cropped | 140.44 → 7.08 ms | In-memory synthetic roll, 19.8× speedup |
| Drag the divider at 100% | 17.93 → 9.17 ms | P95 from enqueue to Metal upload, down 48.8% |

**Direct comparison with upstream.** During a drag, the fork processed 1600 × 1060 pixels versus 756 × 501 upstream, or 4.48× as many pixels. Median project opening time rose from 292 to 717 ms and continuous exposure updates from 13.38 to 34.76 ms. With the final update ready, settling after release fell from about 42 to 0.48 ms.

The editor reuses intermediate results and adjusts cache budgets to available memory. The divider reuses both images while dragging. At high zoom with lens distortion correction enabled, the negative retains the aligned preview to avoid misplacing fine detail.

## Installation

Download the DMG and SHA256SUMS.txt from the same release. Run `shasum -a 256 -c SHA256SUMS.txt` in the download directory. Stop if verification fails. Quit any running copy and back it up if needed. Open the DMG and drag OpenRevelare.app to Applications. The app includes the .NET runtime. This release is ad-hoc signed and has no Apple notarization. If macOS blocks the first launch, verify the source and checksum before reviewing the prompt in System Settings → Privacy & Security.

To build from source, follow the [Apple Silicon build and test commands](README.md#构建与验证) or see the [macOS packaging workflow](.github/workflows/release.yml).

## Licensing

OpenRevelare is [GPL-3.0-only](LICENSE). See [third-party notices](THIRD_PARTY_NOTICES.txt) and [optional model licences](models/README.md). The optional Deep-WB weights are distributed separately. Thanks to the upstream contributors, [PURE Neg](https://github.com/easonzhangbin/PURENeg) and [film-dust](https://github.com/magholmes/film-dust).
