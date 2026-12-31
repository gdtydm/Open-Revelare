using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenRevelare.Core;
using OpenRevelare.Gui.Controls;
using OpenRevelare.Gui.Services;
using OpenRevelare.Gui.ViewModels;
using OpenRevelare.Gui.Views;
using OpenRevelare.Presentation;

internal static class InteractiveHistogramPreview
{
    internal static void Run()
    {
        const int previewWidth = 1600;
        const ColorPipelineVersion pipeline = ColorPipelineVersion.ManagedV2;
        Directory.CreateDirectory(Settings.DataDir);
        string source = Path.Combine(Settings.DataDir, "histogram-negative.tif");
        string project = Path.Combine(Settings.DataDir, "histogram.ncproj");
        var pixels = new ImageBuffer(previewWidth * 2, 960);
        for (int y = 0; y < pixels.Height; y++)
        for (int x = 0; x < pixels.Width; x++)
        {
            int offset = (y * pixels.Width + x) * 3;
            float density = 0.3f + 1.5f * x / pixels.Width + (x % 2 == 0 ? 0.25f : -0.25f);
            for (int c = 0; c < 3; c++)
                pixels.Data[offset + c] = MathF.Pow(10, -density - c * 0.12f);
        }
        TiffIO.ExportTiff16(pixels, source, TiffIO.CompressionMode.Lzw);
        Project.Save(project, new Project.Data
        {
            Meta = new() { InputType = "tiff", TiffIsLinear = true },
            Frames = [new() { SourcePath = source }],
        });

        using var vm = new MainViewModel();
        Task open = vm.OpenProjectAsync(project);
        WaitUntil(() => open.IsCompleted && !vm.IsBusy && vm.PreviewScene?.Size.Width == previewWidth
            && vm.ScheduledRenderTask.IsCompleted, "initial settled render");
        open.GetAwaiter().GetResult();
        var cmm = vm.PresentationColorManagement;
        WorkingFrame fullSource = ImageIo.LoadWorkingPreview(source, previewWidth, pipeline, cmm, TiffInputAssumption.Linear).Preview;
        WorkingFrame exportSource = ImageIo.LoadWorking(source, pipeline, cmm, TiffInputAssumption.Linear);
        void VerifyExportMatch(string stage)
        {
            var p = vm.RenderParamsForTest();
            if (!vm.FinishingPreviewApplied) p.BypassedFinishingModules = FinishingModule.All;
            RenderedFrame master = Pipeline.Render(exportSource, p, pipeline, cmm);
            var linear = new ImageBuffer(master.Pixels.Width, master.Pixels.Height, (float[])master.Pixels.Data.Clone());
            OutputRender.Decode(linear.Data, p.ResolvedOutputSpace);
            var resized = Resample.ToLongEdge(linear, previewWidth, allowUpscale: false);
            OutputRender.Encode(resized.Data, p.ResolvedOutputSpace);
            RenderedFrame scaled = master.WithPixels(resized);
            PresentationScene expected = CanonicalPreviewConverter.Convert(scaled, cmm, 1f);
            VerifyHistogram(vm.Histogram!, HistogramData.FromFrame(scaled, p.ResolvedOutputTarget.HighlightHeadroom), stage);
            if (!vm.PreviewScene!.LinearExtendedSrgbRgba.AsSpan().SequenceEqual(expected.LinearExtendedSrgbRgba.AsSpan()))
                throw new InvalidOperationException($"The {stage} preview does not match a downscaled export render");
            if (vm.Patch is { } patch)
            {
                int x0 = (int)Math.Round(patch.X * master.Pixels.Width);
                int y0 = (int)Math.Round(patch.Y * master.Pixels.Height);
                var pixels = patch.Frame.Pixels;
                for (int row = 0; row < pixels.Height; row++)
                {
                    var expectedRow = master.Pixels.Data.AsSpan(((y0 + row) * master.Pixels.Width + x0) * 3, pixels.Width * 3);
                    if (!pixels.Data.AsSpan(row * pixels.Width * 3, pixels.Width * 3).SequenceEqual(expectedRow))
                        throw new InvalidOperationException($"The zoomed area changed independently of the {stage} export render");
                }
            }
        }

        void VerifyOnePublication(Action select, string stage)
        {
            PresentationScene? previous = vm.PreviewScene;
            int framesShown = 0, histogramsShown = 0;
            void TrackPublication(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(MainViewModel.PreviewScene)) framesShown++;
                if (e.PropertyName == nameof(MainViewModel.Histogram)) histogramsShown++;
            }

            vm.PropertyChanged += TrackPublication;
            try
            {
                select();
                if (!ReferenceEquals(previous, vm.PreviewScene))
                    throw new InvalidOperationException($"Applying {stage} did not keep the previous scene while rendering");
                WaitUntil(() => vm.ScheduledRenderTask.IsCompleted, stage);
                if (framesShown != 1 || histogramsShown != 1)
                    throw new InvalidOperationException($"Applying {stage} published {framesShown} scenes and {histogramsShown} histograms");
                VerifyExportMatch(stage);
            }
            finally { vm.PropertyChanged -= TrackPublication; }
        }

        var fastRendered = Pipeline.Render(fullSource, vm.RenderParamsForTest(), pipeline, cmm);
        var fastScene = CanonicalPreviewConverter.Convert(fastRendered, cmm, 1f);
        if (vm.PreviewScene!.LinearExtendedSrgbRgba.AsSpan().SequenceEqual(fastScene.LinearExtendedSrgbRgba.AsSpan()))
            throw new InvalidOperationException("The negative did not reproduce a different color after early downsampling");
        VerifyExportMatch("initial settled");
        VerifyOnePublication(() => vm.OutputSpaceIndex = 1, "Display P3");
        VerifyOnePublication(() => { vm.OutputSpaceIndex = 0; vm.OutputSpaceIndex = 2; }, "Adobe RGB after a rapid reselection");
        VerifyOnePublication(() => vm.OutputSpaceIndex = 0, "sRGB");

        Task zoom = vm.RequestSharpPatchAsync(new(.3, .3, .25, .25));
        WaitUntil(() => zoom.IsCompleted && vm.Patch is not null, "zoom");
        VerifyOnePublication(() =>
        {
            vm.ExposureEv += 0.35;
            if (vm.Patch is null) throw new InvalidOperationException("Exposure dropped the zoom detail while rendering");
        }, "zoomed exposure change");
        if (vm.Patch is null) throw new InvalidOperationException("Exposure discarded the finished zoom detail");
        var zoomed = vm.Patch;
        var storedBeforeCompare = vm.RenderParamsForTest();
        VerifyOnePublication(vm.ShowBeforeEdits, "zoomed before-finishing comparison");
        if (vm.Patch is not { } beforePatch || (zoomed.X, zoomed.Y, zoomed.W, zoomed.H) !=
            (beforePatch.X, beforePatch.Y, beforePatch.W, beforePatch.H))
            throw new InvalidOperationException("Finishing comparison changed the original-resolution region");
        VerifyOnePublication(vm.ShowAfterEdits, "zoomed after-finishing comparison");
        if (!FrameEditVersion.SameEdits(storedBeforeCompare, vm.RenderParamsForTest()))
            throw new InvalidOperationException("Finishing comparison changed the stored edit parameters");
        vm.ClearSharpPatch();

        VerifyOnePublication(() => vm.Saturation += 0.15, "saturation change");

        var initialTile = vm.CurrentFrame!.Thumbnail;
        vm.BeginInteractive();
        vm.DMinLevel += .02;
        WaitUntil(() => vm.InteractiveRenderTask.IsCompleted, "linked density drag");
        if (!ReferenceEquals(initialTile, vm.CurrentFrame.Thumbnail))
            throw new InvalidOperationException("The filmstrip refreshed during the density drag");
        VerifyExportMatch("linked density drag");
        var currentScene = vm.PreviewScene;
        vm.EndInteractive();
        WaitUntil(() => vm.ScheduledRenderTask.IsCompleted, "linked density release");
        var settledTile = vm.CurrentFrame.Thumbnail;
        if (settledTile is null || ReferenceEquals(initialTile, settledTile) || !ReferenceEquals(currentScene, vm.PreviewScene))
            throw new InvalidOperationException("Release should update just the filmstrip after the final preview landed");

        foreach (Action adjustment in new Action[]
        {
            () => vm.DMinR += 0.08,
            () => vm.DMaxG -= 0.25,
            () => vm.SetCurves([], [(0, 0), (0.45, 0.58), (1, 1)], [], [], preserveHue: true),
            () => { vm.SelectedHslBandIndex = (int)HslBand.Blue; vm.HslSaturation = -50; },
        })
        {
            HistogramData before = vm.Histogram!;
            vm.BeginInteractive();
            adjustment();
            WaitUntil(() => vm.InteractiveRenderTask.IsCompleted && !ReferenceEquals(before, vm.Histogram), "live drag");
            PresentationScene during = vm.PreviewScene!;
            HistogramData histogram = vm.Histogram!;
            VerifyExportMatch("while dragging");
            if (histogram.R.SequenceEqual(before.R) && histogram.G.SequenceEqual(before.G) && histogram.B.SequenceEqual(before.B))
                throw new InvalidOperationException("An adjustment did not change the histogram");
            vm.EndInteractive();
            WaitUntil(() => vm.ScheduledRenderTask.IsCompleted, "release");
            if (!ReferenceEquals(during, vm.PreviewScene) || !ReferenceEquals(histogram, vm.Histogram))
                throw new InvalidOperationException("Release republished an already current preview");
        }

        var previousTile = vm.CurrentFrame.Thumbnail;
        VerifyOnePublication(() =>
        {
            vm.BeginInteractive();
            vm.DMaxLevel -= 0.3;
            vm.DMaxB -= 0.1;
            vm.EndInteractive(); // Only the final edit should publish after release.
        }, "rapid edits and release");
        if (ReferenceEquals(previousTile, vm.CurrentFrame.Thumbnail))
            throw new InvalidOperationException("A rapid release lost the final density thumbnail");

        HistogramData settled = vm.Histogram!;
        vm.AnalysisPlotIndex = 1;
        vm.AnalysisPlotIndex = 0;
        if (!ReferenceEquals(settled, vm.Histogram))
            throw new InvalidOperationException("Switching scopes replaced the settled histogram");
        VerifyHistogramScaleMenu(vm, exportSource, VerifyOnePublication);
        Console.WriteLine("Export-matched previews, single-publication adjustments, and interactive histogram passed.");
    }

    private static void VerifyHistogramScaleMenu(MainViewModel vm, WorkingFrame exportSource, Action<Action, string> verifyEdit)
    {
        vm.EnterDevelop();
        var window = new MainWindow { DataContext = vm };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var plot = window.GetVisualDescendants().OfType<HistogramView>().Single();
        if (plot.IsLinear) throw new InvalidOperationException("Histogram should default to logarithmic");

        var position = plot.TranslatePoint(new Point(35, 35), window)!.Value;
        var data = vm.Histogram;
        window.MouseDown(position, MouseButton.Right);
        window.MouseUp(position, MouseButton.Right);
        WaitUntil(() => plot.ContextMenu!.IsOpen, "histogram scale menu");
        var action = (MenuItem)plot.ContextMenu!.Items[0]!;
        var popup = TopLevel.GetTopLevel(action)!;
        var center = action.TranslatePoint(new Point(action.Bounds.Width / 2, action.Bounds.Height / 2), popup)!.Value;
        popup.MouseDown(center, MouseButton.Left);
        popup.MouseUp(center, MouseButton.Left);
        WaitUntil(() => vm.HistogramLinear && plot.IsLinear, "linear scale selection");
        if (!Settings.Current.HistogramLinear || !ReferenceEquals(data, vm.Histogram))
            throw new InvalidOperationException("Changing the axis did not just update the display preference");
        window.FindControl<TabControl>("PanelTabs")!.SelectedIndex = 1;
        var hsl = window.FindControl<Expander>("HslExpander")!;
        hsl.IsExpanded = true;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var tabs = window.FindControl<ListBox>("HslTabs")!;
        SliderRow[] Rows() => hsl.GetVisualDescendants().OfType<SliderRow>().ToArray();
        tabs.SelectedIndex = 1;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var saturation = Rows().Single(row => row.DataContext is MainViewModel.HslSlider { Band: HslBand.Blue });
        if (!hsl.IsEffectivelyVisible || Rows().Length != 8 || saturation.Value != -50)
            throw new InvalidOperationException("The saturation tab did not show all eight saved color ranges");

        tabs.SelectedIndex = 3;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        if (Rows().Length != 24) throw new InvalidOperationException("All mode did not expose all 24 HSL sliders");
        tabs.SelectedIndex = 0;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var hue = Rows().Single(row => row.DataContext is MainViewModel.HslSlider { Band: HslBand.Red });
        verifyEdit(() => hue.SetCurrentValue(SliderRow.ValueProperty, 25d), "HSL hue slider");
        if (vm.RenderParamsForTest().Hsl.Red.Hue != 0.25 || vm.RenderParamsForTest().Hsl.Blue.Saturation != -0.5)
            throw new InvalidOperationException("The HSL slider overwrote another color range");

        var p = vm.RenderParamsForTest();
        p.Hsl = default;
        var positive = Pipeline.Render(exportSource, p, ColorPipelineVersion.ManagedV2, vm.PresentationColorManagement);
        var rect = (X: .36, Y: .30, W: .18, H: .26);
        var expected = HslMixer.PickBand(positive, rect) ?? throw new InvalidOperationException("The sample fixture is neutral");
        var overlay = window.FindControl<Canvas>("Overlay")!;
        var bitmap = vm.PreviewImage!;
        double fit = Math.Min(overlay.Bounds.Width / bitmap.PixelSize.Width, overlay.Bounds.Height / bitmap.PixelSize.Height);
        double width = bitmap.PixelSize.Width * fit, height = bitmap.PixelSize.Height * fit;
        Point At(double x, double y) => overlay.TranslatePoint(new Point((overlay.Bounds.Width - width) / 2 + width * x,
            (overlay.Bounds.Height - height) / 2 + height * y), window)!.Value;
        var sample = window.FindControl<ToggleButton>("HslSampleBtn")!;
        sample.BringIntoView();
        window.UpdateLayout();
        var sampleCenter = sample.TranslatePoint(new Point(sample.Bounds.Width / 2, sample.Bounds.Height / 2), window)!.Value;
        var sceneBefore = vm.PreviewScene;
        var histogramBefore = vm.Histogram;
        var hslBefore = vm.RenderParamsForTest().Hsl;
        vm.SelectedHslBandIndex = ((int)expected + 1) % 8;
        window.MouseDown(sampleCenter, MouseButton.Left);
        window.MouseUp(sampleCenter, MouseButton.Left);
        if (sample.IsChecked != true) throw new InvalidOperationException("The HSL picker failed to arm");
        var start = At(rect.X, rect.Y);
        var end = At(rect.X + rect.W, rect.Y + rect.H);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end);
        window.MouseUp(end, MouseButton.Left);
        WaitUntil(() => vm.SelectedHslBandIndex == (int)expected, "HSL region picking");
        if (!Rows().Any(row => row.DataContext is MainViewModel.HslSlider { IsSelected: true } slider && slider.Band == expected)
            || !ReferenceEquals(sceneBefore, vm.PreviewScene) || !ReferenceEquals(histogramBefore, vm.Histogram)
            || vm.RenderParamsForTest().Hsl != hslBefore)
            throw new InvalidOperationException("Picking a positive region should select a matching row without editing the image");

        void ClickToggle(ToggleButton button)
        {
            button.BringIntoView();
            window.UpdateLayout();
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }

        var hslToggle = window.FindControl<ToggleButton>("FinishingHslToggle")!;
        if (!hslToggle.GetVisualDescendants().OfType<Icon>().Any(icon => icon.Data is not null))
            throw new InvalidOperationException("The HSL module toggle is missing its icon");
        verifyEdit(() => ClickToggle(hslToggle), "disable HSL from the module header");
        if (vm.FinishingHslEnabled || !hsl.IsExpanded || vm.RenderParamsForTest().Hsl != hslBefore)
            throw new InvalidOperationException("The HSL toggle discarded stored values or collapsed the module");
        verifyEdit(() => ClickToggle(hslToggle), "restore HSL from the module header");
        if (!vm.FinishingHslEnabled) throw new InvalidOperationException("The HSL module could not be restored");
        verifyEdit(vm.Undo, "undo HSL module restore");
        if (vm.FinishingHslEnabled) throw new InvalidOperationException("Undo did not restore the HSL bypass");
        verifyEdit(vm.Redo, "redo HSL module restore");
        if (!vm.FinishingHslEnabled) throw new InvalidOperationException("Redo did not restore the HSL module");

        void CompareShortcut()
        {
            overlay.Focusable = true;
            overlay.Focus();
            window.KeyPress(Key.OemPipe, RawInputModifiers.None, PhysicalKey.Backslash, "\\");
            window.KeyRelease(Key.OemPipe, RawInputModifiers.None, PhysicalKey.Backslash, "\\");
        }
        verifyEdit(CompareShortcut, "before-finishing keyboard comparison");
        if (vm.FinishingPreviewApplied || vm.RenderParamsForTest().BypassedFinishingModules != FinishingModule.None)
            throw new InvalidOperationException("The before-finishing shortcut changed module settings");
        var compare = window.FindControl<ToggleButton>("FinishingPreviewToggle")!;
        if (compare.IsChecked == true) throw new InvalidOperationException("The preview toggle did not reflect the keyboard comparison");
        verifyEdit(() => ClickToggle(compare), "restore finishing from the panel");
        if (!vm.FinishingPreviewApplied) throw new InvalidOperationException("The panel did not restore finishing");

        window.DataContext = null;
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static void VerifyHistogram(HistogramData actual, HistogramData expected, string stage)
    {
        if (!actual.R.SequenceEqual(expected.R) || !actual.G.SequenceEqual(expected.G) ||
            !actual.B.SequenceEqual(expected.B) || !actual.L.SequenceEqual(expected.L))
            throw new InvalidOperationException($"Histogram used the wrong pixels or parameters {stage}");
    }

    private static void WaitUntil(Func<bool> ready, string stage)
    {
        var elapsed = Stopwatch.StartNew();
        while (!ready())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(15))
                throw new TimeoutException($"No preview publication during {stage}");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        }
    }
}
