using OpenRevelare.Gui.Controls;
using OpenRevelare.Gui.ViewModels;
using Xunit;

namespace OpenRevelare.Tests;

public sealed class AnalysisScopeTests
{
    [Fact]
    public void Histogram_uses_one_rgb_peak_in_both_scales_and_excludes_the_black_bin()
    {
        var histogram = new HistogramData
        {
            R = [500, 10, 0],
            G = [0, 40, 0],
            B = [0, 0, 100],
            L = [0, 0, 900],
        };
        float peak = HistogramView.SharedPeak(histogram);
        Assert.Equal(100f, peak);
        Assert.Equal(0.1, HistogramView.AxisCount(histogram.R[1], linear: true) / peak, 10);
        Assert.Equal(Math.Log(11) / Math.Log(101),
            HistogramView.AxisCount(histogram.R[1], linear: false) / HistogramView.AxisCount(peak, linear: false), 10);
        Assert.Equal(0f, HistogramView.SharedPeak(new HistogramData
        {
            R = [100, 0], G = [100, 0], B = [100, 0], L = [100, 0],
        }));
    }

    [Fact]
    public void Analysis_tabs_select_one_plot_at_a_time()
    {
        using var vm = new MainViewModel();
        Assert.True(vm.ShowHistogram);

        vm.AnalysisPlotIndex = 2;
        Assert.False(vm.ShowHistogram);
        Assert.False(vm.ShowWaveform);
        Assert.True(vm.ShowScope);
        Assert.False(vm.ShowVectorscope);

        vm.AnalysisPlotIndex = 3;
        Assert.False(vm.ShowHistogram);
        Assert.False(vm.ShowWaveform);
        Assert.False(vm.ShowScope);
        Assert.True(vm.ShowVectorscope);

        vm.AnalysisPlotIndex = 1;
        Assert.False(vm.ShowHistogram);
        Assert.True(vm.ShowWaveform);
        Assert.False(vm.ShowScope);
        Assert.False(vm.ShowVectorscope);
    }
}
