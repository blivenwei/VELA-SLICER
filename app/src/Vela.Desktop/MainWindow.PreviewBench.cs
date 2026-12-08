using System.Diagnostics;
using System.Text.Json.Nodes;
using Vela.Application.Diagnostics;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    internal const string PreviewBenchVariable = "VELA_TEST_PREVIEW_BENCH";
    private bool previewBenchStarted;

    /// <summary>VELA_TEST_PREVIEW_BENCH=&lt;result.json&gt;: once a preview is on screen, drags the layer slider's upper handle from the
    /// top layer to the bottom and back and orbits the camera, timing each change until the viewport frame that shows it. The same
    /// run works for the GLES and the WebGPU preview.</summary>
    private async Task TestPreviewBenchAsync()
    {
        if (previewBenchStarted || Environment.GetEnvironmentVariable(PreviewBenchVariable) is not { Length: > 0 } output) return;
        previewBenchStarted = true;
        AppLog.Warning("test-hook", "test hook active: " + PreviewBenchVariable + "=" + output);
        var result = new JsonObject { ["renderer"] = webGpuLayer is null ? "gles" : "webgpu" };
        try
        {
            var deadline = DateTime.UtcNow.AddMinutes(10);
            while (!closing && !(previewOverlay is { IsVisible: true } overlay && overlay.LayerSlider.Maximum > 0 && viewport.PreviewSummary is not null
                && (webGpuLayer is null || webGpuLayer.Presenting)))
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("no preview on screen");
                await Task.Delay(250);
            }
            await Task.Delay(2000);
            var slider = previewOverlay!.LayerSlider;
            var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            var wall = Stopwatch.StartNew();
            var layers = new List<double>();
            var gen2 = GC.CollectionCount(2); var gen1 = GC.CollectionCount(1);
            var top = slider.Maximum;
            var step = Math.Max(1, top / 40);
            var values = Enumerable.Range(0, top / step + 1).Select(k => top - k * step).Concat(Enumerable.Range(0, top / step + 1).Select(k => k * step)).ToList();
            foreach (var value in values)
            {
                if (closing) return;
                layers.Add(await TimeFrameAsync(() => slider.Move(value, 1)));
            }
            if (webGpuLayer is not null) result["webgpuReducedFramesDuringLayerSweep"] = webGpuLayer.ReducedFrames;
            result["gcDuringLayerSweep"] = $"gen1 {GC.CollectionCount(1) - gen1}, gen2 {GC.CollectionCount(2) - gen2}";
            slider.Move(top, 1);
            var orbit = new List<double>();
            for (var k = 0; k < 60 && !closing; k++)
                orbit.Add(await TimeFrameAsync(() => { viewport.Camera.Orbit(Math.PI / 90, 0); viewport.RequestNextFrameRendering(); }));
            process.Refresh();
            result["layerSteps"] = layers.Count;
            result["layerLatencyMs"] = Stats(layers);
            result["orbitLatencyMs"] = Stats(orbit);
            result["cpuPercentOfOneCore"] = 100 * (process.TotalProcessorTime - cpu).TotalMilliseconds / wall.Elapsed.TotalMilliseconds;
            result["privateBytesMb"] = process.PrivateMemorySize64 / 1048576.0;
            result["viewport"] = $"{viewport.Bounds.Width}x{viewport.Bounds.Height} DIP x{RenderScaling}";
            result["vertexCount"] = viewport.PreviewSummary is { } summary ? summary.GetProperty("vertexCount").GetInt64() : 0;
            if (webGpuLayer is not null) result["webgpuRenderToBitmapMs"] = Stats(webGpuLayer.FrameLatencies.ToList());
            if (webGpuLayer is not null) result["webgpuBitmapPublishMs"] = Stats(webGpuLayer.PublishTimes.ToList());
        }
        catch (Exception ex) { result["error"] = ex.GetType().Name + ": " + ex.Message; }
        File.WriteAllText(output, result.ToJsonString(new() { WriteIndented = true }));
        AppLog.Info("test-hook", PreviewBenchVariable + " wrote " + output);
    }

    /// <summary>Milliseconds from the change to the end of the first viewport frame showing it: for GLES the next GL frame
    /// (it applies the command and draws), for WebGPU the first GL frame after a new WebGPU frame of the current state.</summary>
    private async Task<double> TimeFrameAsync(Action change)
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = false;
        var before = webGpuLayer?.PresentedFrames ?? 0;
        long target = 0;
        void Frame()
        {
            if (armed && (webGpuLayer is null || (webGpuLayer.Presenting && webGpuLayer.PresentedFrames > before && webGpuLayer.PresentedVersion >= target)))
                shown.TrySetResult();
        }
        viewport.FrameRendered += Frame;
        try
        {
            var started = Stopwatch.GetTimestamp();
            change();
            target = webGpuLayer?.SceneVersion ?? 0;
            armed = true;
            if (await Task.WhenAny(shown.Task, Task.Delay(5000)) != shown.Task) return 5000;
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        finally { viewport.FrameRendered -= Frame; }
    }

    private static JsonObject Stats(List<double> values)
    {
        if (values.Count == 0) return new();
        var sorted = values.Order().ToArray();
        double Q(double q) => sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(q * sorted.Length) - 1)];
        return new() { ["count"] = sorted.Length, ["p50"] = Q(.5), ["p95"] = Q(.95), ["max"] = sorted[^1], ["mean"] = sorted.Average() };
    }
}
