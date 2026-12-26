using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using OpenRevelare.ColorManagement;
using OpenRevelare.Core;
using OpenRevelare.Gui;
using OpenRevelare.Gui.Controls;
using OpenRevelare.Gui.Models;
using OpenRevelare.Gui.Services;
using OpenRevelare.Gui.ViewModels;
using OpenRevelare.Gui.Views;

internal static class WorkspacePreview
{
    internal static void Run(string output, bool frameVersionsOnly = false)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        foreach (string language in new[] { "zh", "en" })
        foreach (bool dark in new[] { false, true })
        {
            Loc.Apply(language);
            App.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            using var vm = new MainViewModel();
            var frame = new RollFrame("sample.tif") { Params = new FrameParams { ExposureEv = 0.3, CropRect = (0.1, 0.1, 0.8, 0.8), SplitCell = (0, 0, 0.5, 1) } };
            vm.Frames.Add(frame);
            vm.GetType().GetField("_currentFrame", flags)!.SetValue(vm, frame);
            vm.GetType().GetField("_paramsLoaded", flags)!.SetValue(vm, true);
            vm.GetType().GetMethod("LoadParams", flags)!.Invoke(vm, [frame.Params]);
            vm.HasImage = true; vm.EnterDevelop();
            using var sample = new Bitmap(Path.GetFullPath("devtools/stageshow/src/frame.jpg"));
            vm.PreviewImage = sample;
            var window = new MainWindow { DataContext = vm };
            window.Show();
            if (frameVersionsOnly)
            {
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                VerifyFrameVersions(window, vm, frame, output, language, dark, Click);
                window.DataContext = null;
                window.Close();
                Dispatcher.UIThread.RunJobs();
                continue;
            }
            foreach (var (width, height) in new[] { (800, 520), (1000, 700), (1280, 800), (1440, 900), (800, 700) })
            {
                window.Width = width; window.Height = height;
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                var preview = window.FindControl<Border>("PreviewViewport")!;
                var inspector = window.FindControl<Grid>("InspectorWorkspace")!;
                var rail = window.FindControl<Border>("FilmRail")!;
                var toggle = window.FindControl<ToggleButton>("CompactFilmRailButton")!;
                var pages = window.FindControl<TabControl>("PanelTabs")!;
                void Inside(Control control)
                {
                    var pos = control.TranslatePoint(default, window)!.Value;
                    if (pos.X < -1 || pos.Y < -1 || pos.X + control.Bounds.Width > window.ClientSize.Width + 1
                        || pos.Y + control.Bounds.Height > window.ClientSize.Height + 1 || control.Bounds.Height < 1)
                        throw new Exception($"{control.Name} outside workspace {width}x{height}: {pos}, {control.Bounds}, client={window.ClientSize}");
                }
                Inside(preview); Inside(inspector);
                bool scopesExpanded = window.FindControl<ToggleButton>("ScopeCollapseBtn")!.IsChecked == true;
                if (height < 650 && scopesExpanded)
                    throw new Exception("Short workspace did not collapse auxiliary analysis");
                var bezel = window.FindControl<Border>("ScopeBezel")!;
                if (bezel.IsVisible != scopesExpanded || (scopesExpanded && bezel.Child!.Bounds.Height != 132))
                    throw new Exception("Scope bezel did not preserve the 132px viewport or follow the collapse toggle");
                if (window.FindControl<ScrollViewer>("PanelScroll")!.Bounds.Height < 90)
                    throw new Exception("Parameter scroll area is too small");
                Inside(window.FindControl<Grid>("NavigationActions")!);
                if (preview.Bounds.Width < 240 || preview.Bounds.Height < 140) throw new Exception("Preview became unusably small");
                if (Grid.GetRow(inspector) != 0) throw new Exception("Inspector moved below image");
                pages.SelectedIndex = 1; Dispatcher.UIThread.RunJobs();
                Inside(window.FindControl<Button>("SceneSyncFooter")!);
                VerifyPaneRails(window, rail.IsVisible);
                if (width == 800)
                {
                    if (rail.IsVisible || !toggle.IsVisible) throw new Exception($"Narrow workspace did not collapse film rail: window={window.Bounds}, rail={rail.IsVisible}, toggle={toggle.IsVisible}");
                    Click(toggle); Dispatcher.UIThread.RunJobs();
                    if (!rail.IsVisible) throw new Exception("Film rail cannot be opened");
                    Inside(rail); Inside(preview); Inside(inspector);
                    VerifyPaneRails(window, filmRailVisible: true);
                    VerifyOrientationTools(window);
                    Click(toggle); Dispatcher.UIThread.RunJobs();
                    if (rail.IsVisible) throw new Exception("Film rail cannot be closed");
                }
                else if (!rail.IsVisible) throw new Exception("Wide workspace lost film rail");
                if (!ReferenceEquals(vm.CurrentFrame, frame) || vm.ExposureEv != 0.3 || frame.Params.SplitCell != (0, 0, 0.5, 1))
                    throw new Exception("Layout changed frame or editing data");
                using var bitmap = new RenderTargetBitmap(new PixelSize(width, height));
                bitmap.Render(window);
                string name = $"workspace-{language}-{(dark ? "dark" : "light")}-{width}x{height}";
                bitmap.Save(Path.Combine(output, name + ".png"));
                var viewport = window.FindControl<Grid>("ViewPort")!;
                Rect CanvasBounds() => new(viewport.TranslatePoint(default, window)!.Value, viewport.Bounds.Size);
                var canvas = CanvasBounds();
                var summary = window.FindControl<Button>("RenderSummaryButton")!;
                VerifyOrientationTools(window);
                VerifyScopeHeader(window);
                if (window.FindControl<Border>("WorkspaceSwitcher")!.Bounds.Height != 26 ||
                    window.FindControl<Border>("StatusBar")!.Bounds.Height != 26)
                    throw new Exception("Unexpected workspace chrome height");
                Click(window.FindControl<ToggleButton>("DustToolBtn")!);
                if (!window.FindControl<StackPanel>("DustToolbar")!.IsEffectivelyVisible ||
                    inspector.IsEnabled || inspector.Opacity != 0.55 || summary.IsEffectivelyVisible ||
                    !window.FindControl<Button>("InfraredDustButton")!.IsEffectivelyVisible ||
                    window.FindControl<Button>("InfraredDustButton")!.IsEnabled || CanvasBounds() != canvas)
                    throw new Exception("Entering dust mode changed canvas bounds or showed incorrect controls");
                var settings = window.FindControl<Button>("DustOptionsBtn")!;
                var tools = settings.FindAncestorOfType<ScrollViewer>()!;
                if (tools.Extent.Width > tools.Viewport.Width)
                {
                    var overTools = tools.TranslatePoint(new Point(12, 12), window)!.Value;
                    window.MouseWheel(overTools, new Vector(0, -20), RawInputModifiers.None);
                    window.UpdateLayout();
                    if (tools.Offset.X <= 0) throw new Exception("Narrow dust toolbar cannot be scrolled");
                }
                if (width == 1280)
                {
                    bitmap.Render(window);
                    bitmap.Save(Path.Combine(output, name + "-dust.png"));
                }
                Click(window.FindControl<Button>("DustApplyBtn")!);
                if (!inspector.IsEnabled || inspector.Opacity != 1 || !summary.IsEffectivelyVisible || CanvasBounds() != canvas)
                    throw new Exception("Leaving dust mode did not restore the workspace");
                if (width == 800 && height == 700)
                {
                    var quickCrop = window.FindControl<ToggleButton>("QuickCropBtn")!;
                    var crop = window.FindControl<ToggleButton>("CropBtn")!;
                    Click(quickCrop);
                    if (crop.IsChecked != true || quickCrop.IsChecked != true)
                        throw new Exception("Crop entry points lost their shared checked state");
                    var cancel = window.FindControl<Button>("CropCancelBtn")!;
                    if (!cancel.IsEffectivelyVisible) throw new Exception("Crop transaction actions missing");
                    Inside(cancel); Inside(window.FindControl<Button>("CropApplyBtn")!); Inside(preview);
                    Click(cancel);
                    if (vm.CropEditing || crop.IsChecked == true || quickCrop.IsChecked == true)
                        throw new Exception("Crop cancellation did not restore editing state");
                }
                Console.WriteLine(name + ": pane alignment, orientation, scopes, rail toggle and resize preservation passed");
            }

            window.Width = 1280;
            window.Height = 900;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            VerifyInspectorSpine(window, output, language, dark);
            VerifySliderReadout(window);
            VerifyAutoCalibration(window, vm, language, Click);
            VerifyPureNegBranding(window, Click);
            VerifySyncLabels(window, vm);
            window.DataContext = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            void Click(Control control)
            {
                var root = TopLevel.GetTopLevel(control)!;
                var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root)!.Value;
                root.MouseDown(point, MouseButton.Left); root.MouseUp(point, MouseButton.Left);
                window.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            }
        }
    }

    private static void VerifyFrameVersions(MainWindow window, MainViewModel vm, RollFrame frame,
        string output, string language, bool dark, Action<Control> click)
    {
        var defaults = new FrameParams();
        var redEndpoint = new FrameParams { DMinPerChannel = [0.125, 0.0, 0.0] };
        var linkedEndpoint = new FrameParams { DMaxPerChannel = [2.125, 2.125, 2.125] };
        var blackPoint = new FrameParams { BlackPoint = -0.1 };
        if (FrameHistoryDescription.Describe(defaults, redEndpoint) != ("D_min R", $"{0.0:F3} → {0.125:F3}") ||
            FrameHistoryDescription.Describe(defaults, linkedEndpoint) != ("D_max", $"{2.0:F3} → {2.125:F3}") ||
            FrameHistoryDescription.Describe(defaults, blackPoint) != (Loc.T("黑场"), $"{0.0:F2} → {0.2:F2}"))
            throw new Exception("History did not report calibration channels and black level in the slider's units");

        var toggle = window.FindControl<ToggleButton>("FrameVersionsButton")!;
        var pane = window.FindControl<FrameVersionsPane>("FrameHistoryPane")!;
        var preview = window.FindControl<Border>("PreviewViewport")!;
        var previousExposure = vm.ExposureEv;
        click(toggle);
        if (!pane.IsEffectivelyVisible || toggle.IsChecked != true || TopLevel.GetTopLevel(pane) != window)
            throw new Exception("The history toolbar button did not open an embedded pane");

        click(pane.FindControl<Button>("NewSnapshotButton")!);
        string snapshotName = language == "zh" ? "初调" : "Initial grade";
        var nameInput = pane.FindControl<TextBox>("SnapshotName")!;
        if (!nameInput.IsEffectivelyVisible || !nameInput.IsFocused)
            throw new Exception("The snapshot name field did not open in the pane");
        nameInput.Text = snapshotName;
        Dispatcher.UIThread.RunJobs();
        click(pane.FindControl<Button>("SaveSnapshotButton")!);
        vm.ApplyScenePreset(frame, new ScenePreset("Test", DateTimeOffset.UtcNow, new() { ExposureEv = 0.8 }));
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        var snapshots = pane.FindControl<ItemsControl>("Snapshots")!;
        var history = pane.FindControl<ItemsControl>("History")!;
        var exposureStep = history.Items.OfType<FrameVersionRow>().First();
        if (snapshots.Items.OfType<FrameVersionRow>().Single().Label != snapshotName ||
            exposureStep.Label != Loc.T("曝光") || exposureStep.Details != $"{0.3:F2} → {0.8:F2} EV" ||
            !exposureStep.IsCurrent || exposureStep.Version.Params.ExposureEv != 0.8 ||
            history.Items.OfType<FrameVersionRow>().Last().Label != Loc.T("最早保留的状态"))
            throw new Exception("The open pane did not show the exposure change and its previous saved state");

        vm.ApplyScenePreset(frame, new ScenePreset("Test", DateTimeOffset.UtcNow, new()
        {
            ExposureEv = 0.8, Contrast = 0.25,
            CurveHasEndpoints = true, CurvePointsR = [(0, 0), (0.4, 0.6), (1, 1)],
        }));
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var combinedStep = history.Items.OfType<FrameVersionRow>().First();
        string curvePoint = $"({0.4:0.###}, {0.6:0.###})";
        if (!combinedStep.IsCurrent || combinedStep.Label != Loc.F($"调整了 {2} 项") ||
            combinedStep.Details is not { } details || !details.Contains($"{Loc.T("反差")}  {0.0:F2} → {0.25:F2}") ||
            !details.Contains($"{Loc.T("色调曲线")} R  {Loc.F($"新增控制点 {curvePoint}")}"))
            throw new Exception($"The combined history step did not show the contrast and red-curve changes: {combinedStep.AccessibleName}");

        var historyButton = history.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == exposureStep.AccessibleName);
        historyButton.BringIntoView();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        var historyCenter = historyButton.TranslatePoint(new Point(historyButton.Bounds.Width / 2, historyButton.Bounds.Height / 2), window)!.Value;
        var historyHit = window.InputHitTest(historyCenter);
        click(historyButton);
        if (vm.ExposureEv != 0.8 || vm.Contrast != 0.0 || frame.Params.CurvePointsR.Count != 0)
            throw new Exception($"Clicking an earlier history step did not restore all of its values ({language}, dark={dark}, hit={historyHit}, exposure={vm.ExposureEv}, contrast={vm.Contrast}, points={frame.Params.CurvePointsR.Count})");

        var snapshot = snapshots.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == snapshotName);
        var snapshotCenter = snapshot.TranslatePoint(new Point(snapshot.Bounds.Width / 2, snapshot.Bounds.Height / 2), window)!.Value;
        var snapshotHit = window.InputHitTest(snapshotCenter);
        click(snapshot);
        if (vm.ExposureEv != previousExposure || !pane.IsEffectivelyVisible)
            throw new Exception($"Snapshot {snapshotName} did not restore exposure {previousExposure} in place. Exposure={vm.ExposureEv}, pane visible={pane.IsEffectivelyVisible}, button hit={snapshotHit}, enabled={snapshot.IsEnabled}, status={vm.StatusText}");

        var addSnapshot = pane.FindControl<Button>("NewSnapshotButton")!;
        var saveSnapshot = pane.FindControl<Button>("SaveSnapshotButton")!;
        string defaultName = language == "zh" ? "快照1" : "Snapshot 1";
        string nextName = language == "zh" ? "快照2" : "Snapshot 2";
        click(addSnapshot);
        if (!string.IsNullOrEmpty(nameInput.Text) || nameInput.Watermark != defaultName ||
            !saveSnapshot.IsEnabled || !nameInput.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.IsEffectivelyVisible && text.Text == defaultName))
            throw new Exception("The focused, empty snapshot input did not show an actionable default name");
        click(saveSnapshot);
        click(addSnapshot);
        if (nameInput.Watermark != nextName || !string.IsNullOrEmpty(nameInput.Text))
            throw new Exception("The snapshot editor did not suggest the next available name");
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();
        if (nameInput.IsEffectivelyVisible || !snapshots.Items.OfType<FrameVersionRow>().Select(row => row.Label)
            .SequenceEqual(new[] { nextName, defaultName, snapshotName }))
            throw new Exception("Confirming an empty name did not save both unique default names");

        int previousLimit = Settings.Current.FrameHistorySteps;
        try
        {
            Settings.Current.FrameHistorySteps = 2;
            vm.ApplyFrameHistoryLimit();
            var latest = history.Items.OfType<FrameVersionRow>().ToArray();
            if (latest.Length != 2 || latest.Any(row => row.Details is null) ||
                frame.EditVersions.Count(version => version.Name is null) != 3 ||
                !snapshots.Items.OfType<FrameVersionRow>().Select(row => row.Label)
                    .SequenceEqual(new[] { nextName, defaultName, snapshotName }))
                throw new Exception("The history limit did not preserve two labeled steps and all snapshots");
        }
        finally { Settings.Current.FrameHistorySteps = previousLimit; }

        window.Width = 800;
        window.Height = 520;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        if (preview.Bounds.Width < 240 || !pane.IsEffectivelyVisible)
            throw new Exception("The embedded history pane crowded out the preview at the minimum window size");
        using var bitmap = new RenderTargetBitmap(new PixelSize(800, 520));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(output, $"workspace-{language}-{(dark ? "dark" : "light")}-history.png"));

        var feedToggle = window.FindControl<ToggleButton>("CompactFilmRailButton")!;
        click(feedToggle);
        if (pane.IsEffectivelyVisible || !window.FindControl<Border>("FilmRail")!.IsEffectivelyVisible)
            throw new Exception("Switching to the film rail at minimum width did not free the history pane's space");
        click(toggle);
        if (!pane.IsEffectivelyVisible || window.FindControl<Border>("FilmRail")!.IsEffectivelyVisible)
            throw new Exception("Reopening history at minimum width crowded the preview with both side panes");
        click(toggle);
        click(feedToggle);
        window.Width = 1280;
        window.Height = 900;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        Console.WriteLine($"history-{language}: dock toggle, inline snapshot, live history, restore and compact layout passed");
    }

    private static void VerifyPaneRails(MainWindow window, bool filmRailVisible)
    {
        CheckRail("PreviewToolbar", "InspectorHeader", "FilmRailHeader");
        CheckRail("OutputToolbar", "InspectorSyncFooter", "FilmSelectionBar");

        void CheckRail(string previewName, string inspectorName, string filmName)
        {
            var previewBar = window.FindControl<Border>(previewName)!;
            double top = previewBar.TranslatePoint(default, window)!.Value.Y;
            foreach (var name in filmRailVisible ? new[] { previewName, inspectorName, filmName } : [previewName, inspectorName])
            {
                var bar = window.FindControl<Border>(name)!;
                if (bar.Bounds.Height != 34 || bar.TranslatePoint(default, window)!.Value.Y != top)
                    throw new Exception($"{name} did not align with the 34px {previewName} rail");
            }
        }
    }

    private static void VerifyOrientationTools(MainWindow window)
    {
        var orientation = window.FindControl<StackPanel>("PreviewOrientationTools")!;
        var viewport = orientation.FindAncestorOfType<ScrollContentPresenter>()!;
        double end = orientation.TranslatePoint(new Point(orientation.Bounds.Width, 0), viewport)!.Value.X;
        string[] labels = ["逆时针 90°", "顺时针 90°", "水平翻转", "竖直翻转"];
        var buttons = orientation.Children.OfType<Button>().ToArray();
        if (!buttons.Select(AutomationProperties.GetName).SequenceEqual(labels.Select(Loc.T)) ||
            buttons.Any(button => !button.IsEffectivelyVisible || !button.IsEnabled ||
                                  !Equals(ToolTip.GetTip(button), AutomationProperties.GetName(button))))
            throw new Exception("Preview orientation group is missing an accessible rotation or flip action");
        if (end > viewport.Bounds.Width)
            throw new Exception($"Preview orientation tools exceed the toolbar viewport ({end}px > {viewport.Bounds.Width}px)");
    }

    private static void VerifyScopeHeader(MainWindow window)
    {
        var switcher = window.FindControl<Border>("ScopeSwitcher")!;
        var clipping = window.FindControl<ToggleButton>("ClippingBtn")!;
        double gap = clipping.TranslatePoint(default, window)!.Value.X -
            switcher.TranslatePoint(new Point(switcher.Bounds.Width, 0), window)!.Value.X;
        if (gap < 8)
            throw new Exception($"Scope segments crowd the clipping tools ({gap}px gap)");
    }

    private static void VerifyInspectorSpine(MainWindow window, string output, string language, bool dark)
    {
        var tone = window.FindControl<Expander>("FinishingToneSection")!;
        tone.IsExpanded = true;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        string[] labels = ["曝光", "反差", "饱和度", "色温（标签）", "色调", "黑场", "阴影", "高光", "白场"];
        var scroll = window.FindControl<ScrollViewer>("PanelScroll")!;
        var rows = scroll.GetVisualDescendants().OfType<SliderRow>().Where(row => row.IsEffectivelyVisible).ToArray();
        var aligned = labels.Select(label => rows.Single(row => row.Label == Loc.T(label))).ToArray();
        var exposure = aligned[0];
        foreach (var row in aligned)
        {
            if (row.Bounds.Width != exposure.Bounds.Width || TrackLeft(row) != TrackLeft(exposure) ||
                ReadoutRight(row) != ReadoutRight(exposure))
                throw new Exception($"{row.Label} does not align with the exposure slider and numeric readout");
        }

        using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.ClientSize.Width, (int)window.ClientSize.Height));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(output, $"workspace-{language}-{(dark ? "dark" : "light")}-inspector.png"));
        tone.IsExpanded = false;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        double TrackLeft(SliderRow row) => row.FindControl<Slider>("Sld")!.TranslatePoint(default, window)!.Value.X;
        double ReadoutRight(SliderRow row)
        {
            var spin = row.FindControl<NumericUpDown>("Spin")!;
            return spin.TranslatePoint(new Point(spin.Bounds.Width, 0), window)!.Value.X;
        }
    }

    private static void VerifySyncLabels(MainWindow window, MainViewModel vm)
    {
        Check("CalibrationSyncFooter", Loc.T("应用底片校准"));
        Check("SceneSyncFooter", Loc.T("应用成片调整"));
        Check("GeometrySyncFooter", Loc.T("同步构图 ▾"));

        var other = new RollFrame("other.tif");
        vm.Frames.Add(other);
        if (vm.ContextTargetCount != 1 || vm.CalibrationApplyLabel != Loc.F($"应用底片校准到 {1} 帧") ||
            vm.SceneApplyLabel != Loc.F($"应用成片调整到 {1} 帧") ||
            vm.CompositionSyncButtonLabel != Loc.F($"同步构图到 {Loc.F($"其余 {1} 帧")} ▾"))
            throw new Exception("Available sync actions lost their target counts");
        vm.Frames.Remove(other);

        void Check(string name, string label)
        {
            var button = window.FindControl<Button>(name)!;
            if (!Equals(button.Content, label) || button.IsEnabled || !ToolTip.GetShowOnDisabled(button) ||
                !Equals(ToolTip.GetTip(button), Loc.T("卷中至少需要两帧才能同步。")))
                throw new Exception($"{name} did not explain its disabled state");
        }
    }

    private static void VerifySliderReadout(MainWindow window)
    {
        var row = window.FindControl<ScrollViewer>("PanelScroll")!.GetVisualDescendants()
            .OfType<SliderRow>().First(control => control.IsEffectivelyVisible);
        var spin = row.FindControl<NumericUpDown>("Spin")!;
        var thumb = row.GetVisualDescendants().OfType<Thumb>().Single();
        var face = spin.GetVisualDescendants().OfType<Border>().Single(border => border.TemplatedParent is ButtonSpinner);
        var editorFace = spin.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_BorderElement");
        if (thumb.Bounds.Size != new Size(12, 12) || spin.Bounds.Size != new Size(56, 22))
            throw new Exception($"Unexpected precision slider or readout dimensions: thumb={thumb.Bounds.Size}, readout={spin.Bounds.Size}");

        window.MouseMove(new Point(1, 1));
        CheckReadout(Colors.Transparent, Colors.Transparent);
        var point = spin.TranslatePoint(new Point(28, 11), window)!.Value;
        window.MouseMove(point);
        CheckReadout(BrushColor("GrooveBrush"), BrushColor("BorderBrush2"));
        spin.GetVisualDescendants().OfType<TextBox>().Single().Focus(NavigationMethod.Tab);
        window.MouseMove(new Point(1, 1));
        CheckReadout(BrushColor("GrooveBrush"), BrushColor("AccentBrush"));
        spin.IsEnabled = false;
        CheckReadout(Colors.Transparent, Colors.Transparent);
        spin.ClearValue(InputElement.IsEnabledProperty);

        void CheckReadout(Color background, Color border)
        {
            if ((face.Background as ISolidColorBrush)?.Color != background ||
                (face.BorderBrush as ISolidColorBrush)?.Color != border ||
                (editorFace.Background as ISolidColorBrush)?.Color.A != 0 ||
                (editorFace.BorderBrush as ISolidColorBrush)?.Color.A != 0)
                throw new Exception($"Numeric readout expected {background}/{border}, got {face.Background}/{face.BorderBrush} " +
                    $"with editor {editorFace.Background}/{editorFace.BorderBrush}");
        }

        Color BrushColor(string key)
        {
            window.TryFindResource(key, window.ActualThemeVariant, out var brush);
            return ((ISolidColorBrush)brush!).Color;
        }
    }

    private static void VerifyAutoCalibration(MainWindow window, MainViewModel vm, string language, Action<Control> click)
    {
        window.FindControl<TabControl>("PanelTabs")!.SelectedIndex = 0;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var primary = window.FindControl<Button>("AutoCalPrimaryBtn")!;
        var label = window.FindControl<TextBlock>("AutoCalPrimaryLabel")!;
        var more = window.FindControl<Button>("AutoCalMoreBtn")!;
        more.BringIntoView();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var menu = (MenuFlyout)more.Flyout!;
        var modes = menu.Items.OfType<MenuItem>().ToArray();
        string[] labels = language == "zh"
            ? ["自动校准 · 整卷", "自动校准 · 单张", "自动校准 · 逐帧"]
            : ["Auto · Roll", "Auto · Frame", "Auto · Per-Frame"];

        void Check(int active, string expectedLabel)
        {
            var (runTip, switchTip) = Loc.Current == "zh"
                ? ($"点击运行「{expectedLabel}」。", "切换自动校准模式")
                : ($"Click to run “{expectedLabel}”.", "Switch auto-calibration mode");
            if (label.Text != expectedLabel || !Equals(ToolTip.GetTip(primary), runTip) ||
                !Equals(ToolTip.GetTip(more), switchTip) ||
                !modes.Select(item => item.IsChecked).SequenceEqual(modes.Select((_, index) => index == active)))
                throw new Exception($"Auto-calibration did not retain {expectedLabel}");
        }

        // Roll and per-frame calibration both signal an attempt through progress or status.
        // The progress guard lets us exercise the primary dispatch without decoding files.
        const string progress = "Workspace preview";
        vm.RollAnalysisProgress = progress;
        vm.StatusText = "";
        void SelectMode(int active)
        {
            click(more);
            click(modes[active]);
            Check(active, labels[active]);
            if (vm.RollAnalysisProgress != progress || vm.StatusText.Length != 0 || vm.HasLongTask)
                throw new Exception($"Selecting {labels[active]} started calibration");
        }

        Check(0, labels[0]);
        SelectMode(1);
        Loc.Apply(language == "zh" ? "en" : "zh");
        Check(1, language == "zh" ? "Auto · Frame" : "自动校准 · 单张");
        Loc.Apply(language);

        SelectMode(2);
        string blocked = Loc.T("请等整卷分析完成后再运行逐张校准。");
        click(primary);
        if (vm.StatusText != blocked)
            throw new Exception("Primary calibration button did not execute its remembered mode");

        Check(2, labels[2]);
        vm.StatusText = "";
        SelectMode(0);
        click(primary);
        if (vm.RollAnalysisProgress.Length != 0)
            throw new Exception("Primary calibration button did not execute the selected shared-roll mode");

        // Single-frame calibration needs a linear preview to get as far as reporting status.
        var negative = new ImageBuffer(120, 80);
        for (int y = 0; y < negative.Height; y++)
        for (int x = 0; x < negative.Width; x++)
        {
            float transmission = x < 4 || x >= negative.Width - 4 ? 1f : 0.12f + 0.58f * x / negative.Width;
            int offset = 3 * (y * negative.Width + x);
            negative.Data[offset] = 0.74f * transmission;
            negative.Data[offset + 1] = 0.53f * transmission;
            negative.Data[offset + 2] = 0.33f * transmission;
        }

        var encoding = new UncharacterizedPixelEncoding(CaptureKind.Synthetic, "Workspace preview",
            CompatibilityPolicy.LegacyTreatNumbersAsWorking, TransferState.Unknown, NumericRange.Extended);
        var working = new WorkingFrame(negative, WorkingSpaceId.LinearAcesCgV1,
            WorkingAdmission.LegacyUncharacterizedPassthrough, new SourceDescriptor("preview", "preview", encoding, "preview"));
        var previewWorking = typeof(MainViewModel).GetField("_previewWorking", BindingFlags.NonPublic | BindingFlags.Instance)!;
        previewWorking.SetValue(vm, working);
        vm.RollAnalysisProgress = progress;
        try
        {
            SelectMode(1);
            click(primary);
            if (vm.StatusText.Length == 0 || vm.RollAnalysisProgress != progress)
                throw new Exception("Primary calibration button did not execute the selected single-frame mode");
        }
        finally
        {
            previewWorking.SetValue(vm, null);
            vm.RollAnalysisProgress = "";
        }
    }

    private static void VerifyPureNegBranding(MainWindow window, Action<Control> click)
    {
        click(window.FindControl<ToggleButton>("DustToolBtn")!);
        var logo = window.FindControl<Viewbox>("PureNegButtonLogo")!;
        if (logo is not { Bounds.Width: 17, Bounds.Height: 17, Child: Grid clip } ||
            clip.Children.Single() is not Image { Source: Bitmap })
            throw new Exception("PURENeg toolbar icon is missing");

        var options = window.FindControl<Button>("DustOptionsBtn")!;
        click(options);
        var settings = window.FindControl<StackPanel>("DustSettingsPanel")!;
        CheckPlate(settings.GetVisualDescendants().OfType<Image>().Single());
        options.Flyout!.Hide();

        var dialog = new PureNegInfoDialog();
        dialog.Show();
        Dispatcher.UIThread.RunJobs();
        CheckPlate(dialog.GetVisualDescendants().OfType<Image>().Single());
        dialog.Close();
        click(window.FindControl<Button>("DustApplyBtn")!);

        static void CheckPlate(Image logo)
        {
            if (logo is not { Source: Bitmap, Parent: Border { Background: ISolidColorBrush plate } } ||
                plate.Color != Color.Parse("#1B1D20"))
                throw new Exception("PURENeg lockup is missing its dark plate");
        }
    }
}
