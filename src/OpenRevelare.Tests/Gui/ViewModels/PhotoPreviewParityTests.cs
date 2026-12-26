using BitMiracle.LibTiff.Classic;
using OpenRevelare.Application;
using OpenRevelare.ColorManagement;
using OpenRevelare.Core;
using OpenRevelare.Gui.Models;
using OpenRevelare.Gui.Services;
using OpenRevelare.Gui.ViewModels;
using Xunit;

namespace OpenRevelare.Tests;

public sealed class PhotoPreviewParityTests
{
    [Fact]
    public void Active_decode_budget_is_bounded_and_respects_memory_pressure()
    {
        const long bytes = 7200L * 4800 * 12;
        Assert.False(MainViewModel.CanKeepPhotoSource(bytes, null));
        Assert.False(MainViewModel.CanKeepPhotoSource(1024, 1L << 30));
        Assert.False(MainViewModel.CanKeepPhotoSource(bytes, 3L << 30));
        Assert.True(MainViewModel.CanKeepPhotoSource(bytes, 4L << 30));
        Assert.False(MainViewModel.CanKeepPhotoSource(769L << 20, 32L << 30));
    }

    [Fact]
    public void Auxiliary_budget_scales_with_machine_size_and_available_memory()
    {
        const long gib = 1L << 30;
        Assert.Equal(0, MainViewModel.PhotoAuxiliaryBudget(16 * gib, gib / 2));
        Assert.Equal(gib / 2, MainViewModel.PhotoAuxiliaryBudget(16 * gib, 2 * gib));
        Assert.Equal(gib, MainViewModel.PhotoAuxiliaryBudget(8 * gib, 6 * gib));
        Assert.Equal(1536L << 20, MainViewModel.PhotoAuxiliaryBudget(32 * gib, 24 * gib));
        Assert.Equal(768L << 20, MainViewModel.PhotoAuxiliaryBudget(16 * gib, null));
    }

    [Fact]
    public void Idle_pressure_sheds_master_before_source_then_rebuilds_with_identical_pixels()
    {
        string path = Path.Combine(TestDataIsolation.Root, Guid.NewGuid().ToString("N") + ".tif");
        SourceRevisionTests.WriteTiff(path, 120);
        var p = new FrameParams { ExposureEv = .3 };
        var key = new PreparedPreviewKey(new RollFrame(path), SourceStamp.Capture(path), "whole",
            PreviewParametersKey.Create(p), ColorPipelineVersion.ManagedV2, null);
        long free = 4L << 30;
        using var vm = new MainViewModel(() => free);
        RenderedFrame Render() => vm.PreparePhotoPreview(key, p.Clone(), null, TiffInputAssumption.Linear,
            default, retain: true).Data.Rendered;
        object? Buffer(string name) => typeof(MainViewModel).GetField(name,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(vm);
        var expected = Render();
        var source = Buffer("_photoPreviewSource");
        Assert.NotNull(source);
        Assert.NotNull(Buffer("_photoPreviewMaster"));
        free = 1536L << 20;
        vm.TrimIdlePreviewMemory();
        Assert.Null(Buffer("_photoPreviewMaster"));
        Assert.Same(source, Buffer("_photoPreviewSource"));
        free = 512L << 20;
        vm.TrimIdlePreviewMemory();
        Assert.Null(Buffer("_photoPreviewSource"));
        free = 4L << 30;
        Assert.Equal(expected.Fingerprint, Render().Fingerprint);
        Assert.NotNull(Buffer("_photoPreviewMaster"));
    }

    [Theory]
    [InlineData("sRGB")]
    [InlineData("DisplayP3")]
    public void Zoomed_fit_preview_matches_exported_16_bit_tiff(string space)
    {
        string dir = Directory.CreateDirectory(Path.Combine(TestDataIsolation.Root, Guid.NewGuid().ToString("N"))).FullName;
        string path = Path.Combine(dir, "source.tif"), output = Path.Combine(dir, "output.tif");
        var image = new ImageBuffer(2600, 1650);
        for (int i = 0; i < image.Data.Length; i++) image.Data[i] = .08f + .71f * (i % 313 / 313f);
        TiffIO.ExportTiff16(image, path, TiffIO.CompressionMode.None);
        var p = new FrameParams
        {
            OutputSpace = space, ExposureEv = .15, DisplayReferredStage2 = true,
            Hsl = default(HslSettings).With(HslBand.Red, new HslAdjustment(.4, .12, .45))
                .With(HslBand.Aqua, new(-.25, -.15, -.2)),
        };
        const ColorPipelineVersion version = ColorPipelineVersion.ManagedV2;
        using var vm = new MainViewModel(() => 4L << 30);
        var key = new PreparedPreviewKey(new RollFrame(path), SourceStamp.Capture(path), "whole",
            PreviewParametersKey.Create(p), version, null);
        var (data, patch) = vm.PreparePhotoPreview(key, p.Clone(), null, TiffInputAssumption.Linear,
            default, retain: true, roi: new RegionRender.Roi(.2, .2, .1, .1), useMetal: true);
        Assert.Equal((image.Width, image.Height), data.PhotoSize);
        Assert.NotNull(patch);
        Assert.Equal(520, (int)Math.Round(patch.Realised.X * image.Width));
        Assert.Equal(330, (int)Math.Round(patch.Realised.Y * image.Height));
        Assert.InRange(patch.Image.Width, 260, 261);
        Assert.InRange(patch.Image.Height, 165, 166);
        using var cmm = new LittleCmsEngine();
        var exported = PhotoExportService.Export(new PhotoExportRequest
        {
            Working = ImageIo.LoadWorking(path, version, cmm, TiffInputAssumption.Linear),
            Parameters = p, OutputPath = output, Container = PhotoExportContainer.Tiff,
            Downsample = true, MaxLongEdge = 1600, TiffCompression = TiffIO.CompressionMode.None,
        }, cmm).Master;
        Assert.Equal(exported.Encoding, data.Rendered.Encoding);
        var preview = data.Rendered.Pixels;
        using var tiff = Tiff.Open(output, "r")!;
        Assert.Equal(16, tiff.GetField(TiffTag.BITSPERSAMPLE)[0].ToInt());
        Assert.Equal(preview.Width, tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt());
        Assert.Equal(preview.Height, tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt());
        var profile = Assert.IsType<FieldValue[]>(tiff.GetField(TiffTag.ICCPROFILE));
        Assert.Equal(data.Rendered.OutputProfile.IccBytes.ToArray(), profile[1].ToByteArray());
        byte[] row = new byte[tiff.ScanlineSize()];
        int maxDelta = 0;
        for (int y = 0; y < preview.Height; y++)
        {
            Assert.True(tiff.ReadScanline(row, y));
            for (int i = 0; i < preview.Width * 3; i++)
            {
                float sample = preview.Data[y * preview.Width * 3 + i];
                int code = (int)(Math.Clamp(sample, 0, 1) * 65535f + .5f);
                maxDelta = Math.Max(maxDelta, Math.Abs(code - BitConverter.ToUInt16(row, i * 2)));
            }
        }
        Assert.InRange(maxDelta, 0, 13);
    }
}
