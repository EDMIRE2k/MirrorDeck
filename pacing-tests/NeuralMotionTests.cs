using System.Diagnostics;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using MirrorDeck.Core.Models;
using MirrorDeck.PreviewHost;

internal static class NeuralMotionTests
{
    const int W = 960, H = 540;
    private sealed record Metrics(double Speed, double ResidualFrameDelta, double Effect, double HudDelta, double MedianMs, double P95Ms);
    internal static void Run(string[] args)
    {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        string folder = Path.Combine(AppContext.BaseDirectory, "nr-motion", args.Contains("--baseline") ? "before" : "after");
        Directory.CreateDirectory(folder);
        using var window = new Form { Text = "NR moving-scene verification", ClientSize = new Size(W, H) };
        Exception? failure = null;
        Task? worker = null;
        window.Shown += (_, _) =>
        {
            var handle = window.Handle;
            worker = Task.Run(() =>
            {
                try
                {
                    using var renderer = new D3D12PreviewRenderer(handle, new Size(W, H), Console.WriteLine);
                    var settings = new PreviewRenderSettings { DisableProcessing = false, VSyncEnabled = false,
                        Scaling = new() { Filter = ScalingFilter.Dlss5, Sharpness = 0 },
                        Enhancement = new() { CleanUpscalingEnabled = false } };
                    settings.Scaling.Neural.WorkHeight = 360;
                    var drain = typeof(D3D12PreviewRenderer).GetMethod("WaitForGpu", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var results = new List<Metrics>();
                    foreach (double speed in new[] { 0.0, 0.75, 3.0 })
                    {
                        byte[]? previousSource = null, previousOutput = null;
                        double flicker = 0, effect = 0, hudFlicker = 0;
                        long samples = 0, hudSamples = 0;
                        var times = new List<double>();
                        for (int frame = 0; frame < 100; frame++)
                        {
                            byte[] source = Pattern(frame * speed);
                            using var timeout = new CancellationTokenSource(15000);
                            while (!renderer.WaitForPresentation(timeout.Token)) { }
                            var timer = Stopwatch.StartNew();
                            renderer.Render(source, W, H, W * 4, false, new Size(W, H), settings);
                            drain.Invoke(renderer, null);
                            if (!renderer.BackendName.Contains("DLSS 5 NR")) throw new Exception(renderer.BackendName);
                            if (frame > 24) times.Add(timer.Elapsed.TotalMilliseconds);
                            using var image = NativeDlssTests.ReadBack(renderer);
                            byte[] output = Pixels(image);
                            if (frame > 24 && previousOutput != null && previousSource != null)
                            {
                                for (int y = 90; y < H - 24; y += 2)
                                for (int x = 32; x < W - 32; x += 2)
                                for (int c = 0; c < 3; c++)
                                {
                                    int p = (y * W + x) * 4 + c;
                                    int x0 = (int)Math.Floor(x + speed);
                                    double f = x + speed - x0;
                                    int q = (y * W + x0) * 4 + c;
                                    double oldResidual = (previousOutput[q] - previousSource[q]) * (1 - f)
                                        + (previousOutput[q + 4] - previousSource[q + 4]) * f;
                                    double residual = output[p] - source[p];
                                    flicker += Math.Abs(residual - oldResidual);
                                    effect += Math.Abs(residual);
                                    samples++;
                                }
                                for (int y = 12; y < 60; y += 2)
                                for (int x = 24; x < 300; x += 2)
                                for (int c = 0; c < 3; c++)
                                {
                                    int p = (y * W + x) * 4 + c;
                                    hudFlicker += Math.Abs(output[p] - previousOutput[p]); hudSamples++;
                                }
                            }
                            previousSource = source; previousOutput = output;
                            if (frame is 60 or 61 or 62 or 99) image.Save(Path.Combine(folder, $"pan-{speed}-{frame}.png"));
                        }
                        times.Sort();
                        var result = new Metrics(speed, flicker / samples, effect / samples,
                            hudFlicker / hudSamples, times[times.Count / 2], times[(int)(times.Count * .95)]);
                        results.Add(result); Console.WriteLine(JsonSerializer.Serialize(result));
                        if (effect / samples < .5) throw new Exception("NR enhancement disappeared");
                    }
                    // A black cut must not inherit a visible trail from the preceding scene.
                    byte[] black = new byte[W * H * 4];
                    for (int p = 3; p < black.Length; p += 4) black[p] = 255;
                    renderer.Render(black, W, H, W * 4, false, new Size(W, H), settings);
                    using (var cut = NativeDlssTests.ReadBack(renderer))
                    {
                        var bytes = Pixels(cut);
                        double mean = bytes.Where((_, i) => i % 4 != 3).Average(v => (double)v);
                        Console.WriteLine($"Black cut mean={mean:F3}");
                        if (mean > 3) throw new Exception("Scene cut retained stale history");
                    }
                    if (args.Contains("--debug-gpu"))
                    {
                        var device = (Vortice.Direct3D12.ID3D12Device2)typeof(D3D12PreviewRenderer).GetField("_device", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(renderer)!;
                        using var info = device.QueryInterface<Vortice.Direct3D12.Debug.ID3D12InfoQueue>();
                        for (ulong i = 0; i < info.NumStoredMessages; i++)
                        {
                            var message = info.GetMessage(i);
                            if (message.Severity is Vortice.Direct3D12.Debug.MessageSeverity.Error or Vortice.Direct3D12.Debug.MessageSeverity.Corruption)
                                throw new Exception(message.Description);
                        }
                    }
                    File.WriteAllText(Path.Combine(folder, "metrics.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
                    if (args.Contains("--compare-baseline"))
                    {
                        var baseline = JsonSerializer.Deserialize<List<Metrics>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "nr-motion", "before", "metrics.json")))!;
                        foreach (var current in results)
                        {
                            var prior = baseline.Single(r => r.Speed == current.Speed);
                            if (current.ResidualFrameDelta > prior.ResidualFrameDelta * .85 || current.HudDelta > prior.HudDelta * .85)
                                throw new Exception("NR temporal stability did not improve: " + current.Speed);
                            if (current.Effect < prior.Effect * .7)
                                throw new Exception("Flicker reduction lost too much of the neural effect: " + current.Speed);
                        }
                        Console.WriteLine("PASS: at least 15% less temporal variation, at least 70% retained enhancement versus baseline");
                    }
                    Console.WriteLine("PASS: NR movement, retained enhancement, scene cut, GPU validation");
                }
                catch (Exception ex) { failure = ex; }
                finally { window.BeginInvoke(window.Close); }
            });
        };
        Application.Run(window);
        worker!.GetAwaiter().GetResult();
        if (failure != null) throw failure;
    }

    static byte[] Pattern(double offset)
    {
        byte[] pixels = new byte[W * H * 4];
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++)
        {
            double u = x + offset;
            double texture = 20 * Math.Sin(u * 1.1 + y * .7) + 15 * Math.Sin(u * .09 - y * .17);
            double lighting = 35 * Math.Sin(u * .013) * Math.Cos(y * .021);
            bool wall = ((int)(u / 47) + y / 39) % 2 == 0;
            int p = (y * W + x) * 4;
            pixels[p] = (byte)Math.Clamp(70 + texture + lighting, 0, 255);
            pixels[p+1] = (byte)Math.Clamp(110 + texture + lighting + (wall ? 20 : 0), 0, 255);
            pixels[p+2] = (byte)Math.Clamp(85 + texture + lighting + (wall ? 0 : 25), 0, 255);
            if (y < 72)
            {
                byte value = (byte)(y > 16 && y < 48 && x > 24 && x < 300 && x % 13 < 3 ? 230 : 28);
                pixels[p] = pixels[p+1] = pixels[p+2] = value;
            }
            pixels[p+3] = 255;
        }
        return pixels;
    }

    static byte[] Pixels(Bitmap image)
    {
        var bits = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] bytes = new byte[W * H * 4];
            for (int y = 0; y < H; y++) Marshal.Copy(bits.Scan0 + y * bits.Stride, bytes, y * W * 4, W * 4);
            return bytes;
        }
        finally { image.UnlockBits(bits); }
    }
}
