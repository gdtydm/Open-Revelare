using System.Diagnostics;
using System.Text.Json;
using OpenRevelare.Application;
using OpenRevelare.ColorManagement;
using OpenRevelare.Core;
using OpenRevelare.Gui.Models;
using OpenRevelare.Gui.Services;
using OpenRevelare.Gui.ViewModels;

// --photo [height=4800] [availableGiB=auto] [Auto|Off] [fit|zoom] [sRGB|DisplayP3] [hsl|neutral] [edits=12]
// Run each configuration in a fresh process. This measures managed GUI preparation,
// including decode on a miss, scene and histogram, excluding UI dispatch and presentation.
internal static class PhotoPreviewBenchmark
{
    internal static void Run(string[] args)
    {
        int height = int.Parse(args.ElementAtOrDefault(0) ?? "4800");
        string memory = args.ElementAtOrDefault(1) ?? "auto";
        int? gib = memory == "auto" ? null : int.Parse(memory);
        bool hsl = args.ElementAtOrDefault(5) != "neutral";
        var mode = Enum.Parse<GpuAccelerationMode>(args.ElementAtOrDefault(2) ?? "Auto", true);
        RegionRender.Roi? roi = (args.ElementAtOrDefault(3) ?? "fit") switch
        {
            "fit" => null,
            "zoom" => new RegionRender.Roi(.2, .2, .1, .1),
            _ => throw new ArgumentException("Expected fit or zoom."),
        };
        string space = args.ElementAtOrDefault(4) ?? "sRGB";
        int edits = int.Parse(args.ElementAtOrDefault(6) ?? "12");
        if (edits < 1) throw new ArgumentOutOfRangeException(nameof(edits));
        string root = Directory.CreateTempSubdirectory("revelare-photo-").FullName;
        Environment.SetEnvironmentVariable("OPENREVELARE_CONFIG_DIR", Path.Combine(root, "config"));
        Environment.SetEnvironmentVariable("OPENREVELARE_DATA_DIR", Path.Combine(root, "data"));
        try
        {
            string path = Path.Combine(root, "negative.tif");
            WriteFixture(path, height);
            GpuAcceleration.Mode = mode;
            const ColorPipelineVersion version = ColorPipelineVersion.ManagedV2;
            var p = new FrameParams
            {
                Hsl = hsl ? default(HslSettings).With(HslBand.Red, new HslAdjustment(.4, 0, 0)) : default,
                DisplayReferredStage2 = true, OutputSpace = space,
            };
            var frame = new RollFrame(path);
            var stamp = SourceStamp.Capture(path);
            var samples = new (double Ms, long Bytes)[checked(edits + 1)];
            var workingSets = new List<long>();
            CachedPreviewData last;
            RenderedRegion? patch;
            CachedPreviewData? first = null;
            long free, previewWorkingSet;
            using (var vm = gib is int fixedGiB ? new MainViewModel(() => (long)fixedGiB << 30) : new MainViewModel())
            {
                GC.Collect();
                PhysicalMemory.TryGetAvailableBytes(out free);
                for (int i = 0; ; i++)
                {
                    p.ExposureEv = i % 7 * .05;
                    var key = new PreparedPreviewKey(frame, stamp, "whole", PreviewParametersKey.Create(p), version, null);
                    long bytes = GC.GetTotalAllocatedBytes(true);
                    long start = Stopwatch.GetTimestamp();
                    (last, patch) = vm.PreparePhotoPreview(key, p.Clone(), null, TiffInputAssumption.Linear,
                        default, retain: true, roi, useMetal: true);
                    samples[i] = (Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetTotalAllocatedBytes(true) - bytes);
                    first ??= last;
                    if (i % 4 == 0) workingSets.Add(Environment.WorkingSet);
                    if (i == samples.Length - 1) break;
                }
                // PeakWorkingSet64 is unavailable on macOS. Sample before export
                // verification allocates an independent full-resolution reference.
                previewWorkingSet = Environment.WorkingSet;
            }

            string diagnostics = GpuAcceleration.Diagnostics;
            var measurements = GpuAcceleration.Measurements();
            GpuAcceleration.Mode = GpuAccelerationMode.Off;
            using var cmm = new LittleCmsEngine();
            var working = ImageIo.LoadWorking(path, version, cmm, TiffInputAssumption.Linear);
            var master = Pipeline.Render(working, p, version, cmm);
            if (roi is not null && patch is null) throw new InvalidDataException("Missing zoom patch.");
            float patchError = 0;
            if (patch is not null)
            {
                int x = (int)Math.Round(patch.Realised.X * master.Pixels.Width);
                int y = (int)Math.Round(patch.Realised.Y * master.Pixels.Height);
                int row = patch.Image.Width * 3;
                for (int j = 0; j < patch.Image.Height; j++)
                    patchError = Math.Max(patchError, MaxError(patch.Image.Data.AsSpan(j * row, row),
                        master.Pixels.Data.AsSpan(((j + y) * master.Pixels.Width + x) * 3, row)));
            }
            var result = PhotoExportService.Export(new PhotoExportRequest
            {
                Working = working, Parameters = p, PreRenderedMaster = master,
                Container = PhotoExportContainer.Tiff, TiffCompression = TiffIO.CompressionMode.None,
                OutputPath = Path.Combine(root, "output.tif"), Downsample = true, MaxLongEdge = 1600,
            }, cmm);
            float fitError = MaxError(last.Rendered.Pixels.Data, result.Master.Pixels.Data);
            var initial = p.Clone();
            initial.ExposureEv = 0;
            var reference = Resample.ResizeRendered(Pipeline.Render(working, initial, version, cmm),
                initial.ResolvedOutputSpace, 1600, allowUpscale: false, preserveSource: false);
            float firstError = MaxError(first!.Rendered.Pixels.Data, reference.Pixels.Data);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                height, gib, mode = mode.ToString(), zoom = roi.HasValue, space, diagnostics,
                hsl, measurements, availableBytes = free, previewWorkingSetBytes = previewWorkingSet,
                workingSetBytesEveryFourFrames = workingSets,
                firstMs = samples[0].Ms, firstBytes = samples[0].Bytes, firstError16 = firstError * 65535,
                warmMs = samples.Skip(1).Select(s => s.Ms),
                warmBytes = samples.Skip(1).Select(s => s.Bytes),
                fitError16 = fitError * 65535, patchError16 = patchError * 65535,
            }));
            if (first.Rendered.Encoding != reference.Encoding || firstError > 13f / 65535
                || last.Rendered.Encoding != result.Master.Encoding || fitError > 13f / 65535 || patchError > 13f / 65535)
                throw new InvalidDataException("Preview differs from CPU export.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static float MaxError(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length) throw new InvalidDataException("Preview size differs from export.");
        float error = 0;
        for (int i = 0; i < a.Length; i++) error = Math.Max(error, Math.Abs(a[i] - b[i]));
        if (!float.IsFinite(error)) throw new InvalidDataException("Invalid sample.");
        return error;
    }

    private static void WriteFixture(string path, int height)
    {
        var image = new ImageBuffer(checked(height * 3 / 2), height);
        for (int i = 0; i < image.Data.Length; i++) image.Data[i] = .08f + .71f * (i % 313 / 313f);
        TiffIO.ExportTiff16(image, path, TiffIO.CompressionMode.None);
    }
}
