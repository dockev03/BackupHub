using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using BackupHub.Tray.Presentation;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Tests;

public sealed class TrayIconRendererTests
{
    /// <summary>The pixel (x, y) of a bitmap as B, G, R, A (premultiplied, the format of the render target).</summary>
    internal static byte[] Pixel(Bitmap bitmap, int x, int y)
    {
        var size = bitmap.PixelSize;
        var stride = size.Width * 4;
        var buffer = Marshal.AllocHGlobal(stride * size.Height);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, size.Width, size.Height), buffer, stride * size.Height, stride);
            var pixel = new byte[4];
            Marshal.Copy(buffer + (y * stride) + (x * 4), pixel, 0, 4);
            return pixel;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static TheoryData<TrayState> States => new(Enum.GetValues<TrayState>());

    [Theory]
    [MemberData(nameof(States))]
    public async Task EachState_IsADiscInItsColour_WithATransparentCorner(TrayState state)
    {
        var (top, corner) = await HeadlessHost.RunAsync(() =>
        {
            using var bitmap = TrayIconRenderer.Render(state);
            return (Pixel(bitmap, 16, 3), Pixel(bitmap, 0, 0));
        });

        var expected = TrayIconRenderer.ColorOf(state);
        top[2].Should().Be(expected.R);
        top[1].Should().Be(expected.G);
        top[0].Should().Be(expected.B);
        top[3].Should().Be(255);
        corner[3].Should().Be(0);
    }

    [Fact]
    public void TheFiveStates_HaveFiveDifferentColours() =>
        Enum.GetValues<TrayState>().Select(TrayIconRenderer.ColorOf).Distinct().Should().HaveCount(5);

    [Fact]
    public async Task TheRunningIcon_TurnsFrameAfterFrame()
    {
        var frames = await HeadlessHost.RunAsync(() => Enumerable.Range(0, TrayIconRenderer.RunningFrames).Select(f =>
        {
            using var bitmap = TrayIconRenderer.Render(TrayState.Running, f);
            // The two arcs sit on a circle around the centre: sample 8 points of that circle, every 45 degrees.
            return string.Join(',', Enumerable.Range(0, 8).Select(i =>
            {
                var angle = i * Math.PI / 4;
                return Pixel(bitmap, (int)Math.Round(16 + (8 * Math.Cos(angle))), (int)Math.Round(16 + (8 * Math.Sin(angle))))[2];
            }));
        }).ToList());

        frames.Distinct().Count().Should().BeGreaterThan(1);
        frames.Should().HaveCount(TrayIconRenderer.RunningFrames);
    }

    [Fact]
    public async Task TheGlyphIsNotJustAColour_EachStateDrawsSomethingInTheMiddle()
    {
        var centres = await HeadlessHost.RunAsync(() => Enum.GetValues<TrayState>().ToDictionary(
            s => s,
            s =>
            {
                using var bitmap = TrayIconRenderer.Render(s);
                return string.Join(',', Enumerable.Range(10, 12).Select(x => Pixel(bitmap, x, 16)[2]));
            }));

        centres.Values.Distinct().Count().Should().BeGreaterThan(2);
    }
}
