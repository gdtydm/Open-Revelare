# OpenRevelare for macOS

[简体中文](README.md) · [Download the Apple Silicon DMG](https://github.com/gdtydm/Open-Revelare/releases/download/v1.12.3.1/OpenRevelare-1.12.3.1-arm64.dmg) · [Release notes and checksum](https://github.com/gdtydm/Open-Revelare/releases/tag/v1.12.3.1) · [Your first roll](src/OpenRevelare.Gui/Assets/docs/FIRST-ROLL.en.md)

This independent macOS fork builds on [Toshihiko-Lin/Open-Revelare v1.12.3](https://github.com/Toshihiko-Lin/Open-Revelare/tree/v1.12.3). The upstream application provides camera RAW and scanner TIFF import, film inversion, roll management and a desktop darkroom. This fork focuses on negative calibration, film grain, preview and export consistency, and editing on Apple Silicon. The [upstream project](https://github.com/Toshihiko-Lin/Open-Revelare/releases) maintains other platforms.

## Installation

Download the DMG and SHA256SUMS.txt from the same release. Run `shasum -a 256 -c SHA256SUMS.txt` in the download directory. Stop if verification fails. Quit any running copy and back it up if needed. Open the DMG and drag OpenRevelare.app to Applications. The app includes the .NET runtime. This release is ad-hoc signed and has no Apple notarization. If macOS blocks the first launch, verify the source and checksum before reviewing the prompt in System Settings → Privacy & Security.

## Changes in this fork

- **Film base.** Thin and wide margins use spatial continuity, a sharp transition into the picture and stable transmission. No orange mask or fixed RGB order is required. Frames with visible edges can support an entire roll. A tightly cropped roll still uses image content as a fallback. Check the endpoints manually when the film edge is missing or ambiguous.
- **Calibration.** The averaging pass respects the original light-board threshold. A saturated channel no longer changes the measured values of the other two.
- **Rendering.** Preview and export apply nonlinear inversion before downsampling and share linear-light resampling. Zoomed regions include a neighbourhood for HSL. Export uses the confirmed crop.
- **Editing.** Eight OKLCh colour bands use surrounding pixels to reduce changes to isolated grain. Named snapshots are separate from the per-frame history limit. Temporary Finishing comparison leaves exports alone. Bypassing a module preserves its values and applies to both preview and export.
- **Performance.** The application reuses Metal buffers, trims caches under memory pressure and processes up to four eligible analysis frames in parallel.

## Controlled comparison

Each row uses one synthetic negative, fixed highlight densities and the same sRGB encoding. Look at the neutral steps and shadow ramp. The outputs come from the actual calibration and inversion routines in the two revisions.

| Condition | Before · 431877e | After · 7947548 |
| --- | --- | --- |
| Board near the film base in brightness | ![Light board contamination](docs/assets/mac/board-before.png) | ![Board excluded](docs/assets/mac/board-after.png) |
| Clipped red channel | ![Magenta cast](docs/assets/mac/clip-before.png) | ![Measured green and blue preserved](docs/assets/mac/clip-after.png) |

On an Apple M4 Pro, estimating the base of twelve 512 × 342 frames with eight visible margins took 8.90 ms before the edge changes and 2.44 ms after. The number of supporting frames stayed at eight. A fully cropped synthetic roll went from 140.44 ms to 7.08 ms with identical estimates. Each figure is the median of three runs of 21 timed calls after warmup. These timings exclude file decoding, rendering and export. See the [full results and build commands](README.md) and [macOS packaging workflow](.github/workflows/release.yml).

## Licensing

OpenRevelare is [GPL-3.0-only](LICENSE). See [third-party notices](THIRD_PARTY_NOTICES.txt) and [optional model licences](models/README.md). The optional Deep-WB weights are distributed separately. Thanks to the upstream contributors, [PURE Neg](https://github.com/easonzhangbin/PURENeg) and [film-dust](https://github.com/magholmes/film-dust).
