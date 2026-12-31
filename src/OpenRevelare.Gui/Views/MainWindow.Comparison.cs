using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using OpenRevelare.Gui.ViewModels;
using OpenRevelare.Presentation;

namespace OpenRevelare.Gui.Views;

public partial class MainWindow
{
    private MainViewModel.NegativeComparison? Comparison => Vm?.Comparison;
    private double _comparisonFraction = 0.5;
    private IPointer? _comparisonPointer;
    private double _comparisonGrabOffset;

    private void OnComparisonClick(object? sender, RoutedEventArgs e)
    {
        if (Comparison is not null || Vm is not { HasImage: true, IsNegativeFilm: true, IsLibraryMode: false })
        {
            CloseComparison();
            return;
        }
        if (DustToolbar.IsVisible) CloseDustToolbar();
        if (_mode != SampleMode.None) ExitMode();
        if (ViewNegBtn.IsChecked == true) ToggleNegative();
        _comparisonFraction = 0.5;
        RefreshComparison();
        QueueWindowsPresentation();
    }

    private void RefreshComparison()
    {
        var next = Vm?.PrepareNegativeComparison();
        if (next is null || PreviewBitmap is null)
        {
            CloseComparison();
            return;
        }
        if (!ReferenceEquals(Comparison, next))
        {
            Vm!.SetComparison(next);
            if (WantsSharpPatch()) SyncSharpPatch();
        }
        CompareSplitBtn.IsChecked = true;
        ComparisonImg.Source = next.Fallback;
        LayoutComparison();
    }

    private void CloseComparison()
    {
        CompareSplitBtn.IsChecked = false;
        if (Comparison is null) return;
        _comparisonPointer?.Capture(null);
        Vm!.SetComparison(null);
        ComparisonPatchImg.Source = null;
        ComparisonLayer.IsVisible = false;
        ComparisonImg.Source = null;
        QueueWindowsPresentation();
    }

    // The fraction belongs to the visible part of the image. Even at 100% or
    // while panning a portrait, the grip stays within reach and off the gutters.
    private Rect? ComparisonBounds()
    {
        if (LetterboxRect() is not { } box) return null;
        var image = new Rect(box.X * _zoom + _pan.X, box.Y * _zoom + _pan.Y,
                             box.Width * _zoom, box.Height * _zoom);
        var visible = image.Intersect(new Rect(ViewPort.Bounds.Size));
        return visible.Width > 0 && visible.Height > 0 ? visible : null;
    }

    private double ComparisonX(Rect bounds) => bounds.X + bounds.Width * _comparisonFraction;

    private void LayoutComparison()
    {
        if (Comparison is null) return;
        if (ComparisonBounds() is not { } bounds || LetterboxRect() is not { } box)
        {
            ComparisonLayer.IsVisible = false;
            return;
        }
        ComparisonLayer.IsVisible = true;
        double x = ComparisonX(bounds);
        Canvas.SetLeft(ComparisonHandle, x - ComparisonHandle.Width / 2);
        Canvas.SetTop(ComparisonHandle, bounds.Y);
        ComparisonHandle.Height = bounds.Height;

        // The native surface draws both images and the divider. Only the transparent
        // hit target is needed above it. Keep the bitmap path for presenter fallback.
        bool fallback = ActivePreview?.IsPresenterAvailable != true;
        ComparisonGrip.IsVisible = ComparisonPhoto.IsVisible = fallback;
        if (!fallback) return;
        double left = box.X * _zoom + _pan.X;
        Canvas.SetLeft(ComparisonPhoto, left);
        Canvas.SetTop(ComparisonPhoto, box.Y * _zoom + _pan.Y);
        ComparisonImg.Width = box.Width * _zoom;
        ComparisonImg.Height = box.Height * _zoom;
        ComparisonPhoto.Width = ComparisonImg.Width;
        ComparisonPhoto.Height = ComparisonImg.Height;
        ComparisonPhoto.Clip = new RectangleGeometry(new Rect(0, 0, Math.Max(0, x - left), ComparisonImg.Height));
        if (Vm is { ComparisonPatch: { } patch } vm &&
            MainViewModel.ShouldPresentSharpPatch(vm.ShowClipping, vm.ShowSprocketMask))
        {
            ComparisonPatchImg.Source = patch.Image;
            ComparisonPatchImg.Width = patch.W * ComparisonImg.Width;
            ComparisonPatchImg.Height = patch.H * ComparisonImg.Height;
            Canvas.SetLeft(ComparisonPatchImg, patch.X * ComparisonImg.Width);
            Canvas.SetTop(ComparisonPatchImg, patch.Y * ComparisonImg.Height);
        }
        else ComparisonPatchImg.Source = null;
    }

    private void OnComparisonPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(ViewPort).Properties.IsLeftButtonPressed ||
            ComparisonBounds() is not { } bounds) return;
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            MoveComparison(0.5);
            LayoutComparison();
            return;
        }
        _comparisonGrabOffset = e.GetPosition(ViewPort).X - ComparisonX(bounds);
        _comparisonPointer = e.Pointer;
        e.Pointer.Capture(ComparisonHandle);
    }

    private void OnComparisonMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _comparisonPointer || ComparisonBounds() is not { } bounds) return;
        MoveComparison((e.GetPosition(ViewPort).X - _comparisonGrabOffset - bounds.X) / bounds.Width);
        e.Handled = true;
    }

    private void OnComparisonReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _comparisonPointer) return;
        OnComparisonMoved(sender, e);
        e.Pointer.Capture(null);
    }

    private void OnComparisonCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _comparisonPointer = null;
        LayoutComparison();
    }

    private void MoveComparison(double fraction)
    {
        double next = Math.Clamp(fraction, 0, 1);
        if (next == _comparisonFraction) return;
        _comparisonFraction = next;
        // During capture the pointer is routed to the handle wherever it moves.
        // Reposition the hit target on release, without a layout pass per event.
        if (ActivePreview?.IsPresenterAvailable != true) LayoutComparison();
        QueueWindowsPresentation();
    }

    // The native view covers Avalonia's drawing but passes pointer events through.
    // Draw the same grab affordance in physical pixels on the final scene.
    private static void AddComparisonHandle(List<PresentationRasterPrimitive> lines,
        Rect bounds, int x, double scale)
    {
        double mid = bounds.Center.Y * scale;
        var white = SrgbPremultiplied(Colors.White);
        var shadow = SrgbPremultiplied(Color.FromArgb(130, 0, 0, 0));
        AddSolid(lines, x - 1.5 * scale, bounds.Y * scale, 3 * scale, bounds.Height * scale, shadow);
        AddSolid(lines, x - 0.5 * scale, bounds.Y * scale, scale, bounds.Height * scale, white);
        AddSolid(lines, x - 21 * scale, mid - 14 * scale, 42 * scale, 28 * scale, shadow);
        for (int side = -1; side <= 1; side += 2)
            for (int dy = -1; dy <= 1; dy += 2)
                lines.Add(new PresentationLine(new PreviewPoint(x + side * 12 * scale, mid),
                    new PreviewPoint(x + side * 6 * scale, mid + dy * 6 * scale), 1.6 * scale, white));
    }
}
