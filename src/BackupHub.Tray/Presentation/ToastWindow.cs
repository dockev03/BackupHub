using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Presentation;

/// <summary>
/// A toast: a small pill at the bottom right of the work area, without focus and without a taskbar button, that goes
/// away by itself. A click opens the status window. It carries a title and one line, never a file name or an error text.
/// </summary>
internal sealed class ToastWindow : Window
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(8);
    private readonly DispatcherTimer _timer = new() { Interval = Lifetime };
    private readonly bool _reducedMotion;

    public ToastWindow(ToastRequest request, ThemeVariant? variant, bool reducedMotion, Action onClick)
    {
        _reducedMotion = reducedMotion;
        var palette = TrayTokens.For(variant);
        RequestedThemeVariant = variant;
        Width = 360;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        WindowDecorations = WindowDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Focusable = false;

        var state = request.Kind == ToastKind.Failed ? TrayState.Failed : TrayState.Ok;
        var icon = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(20),
            Background = Ui.Brush(request.Kind == ToastKind.Failed ? palette.DangerSoft : palette.SuccessSoft),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Image { Source = TrayIconRenderer.Render(state, 0, TrayIconRenderer.DefaultSize), Width = 24, Height = 24 },
        };
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Ui.Text(request.Title, palette, 14, FontWeight.SemiBold));
        text.Children.Add(Ui.Text(request.Message, palette, 12.5, muted: true));
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        row.Children.Add(icon);
        Grid.SetColumn(text, 1);
        text.Margin = new Thickness(14, 0, 0, 0);
        row.Children.Add(text);

        var pill = new Border
        {
            Margin = new Thickness(8),
            Padding = new Thickness(16, 14),
            CornerRadius = new CornerRadius(26),
            Background = Ui.Brush(palette.Surface),
            BorderBrush = Ui.Brush(palette.Border),
            BorderThickness = new Thickness(1),
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 6, Blur = 24, Color = TrayTokens.Shadow }),
            Child = row,
        };
        Content = pill;
        pill.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(pill).Properties.IsLeftButtonPressed)
            {
                onClick();
                Close();
            }
        };
        _timer.Tick += (_, _) => Close();
        Opened += (_, _) => PlaceAndShow();
        Closed += (_, _) => _timer.Stop();
    }

    private void PlaceAndShow()
    {
        var area = Screens.Primary?.WorkingArea;
        if (area is { } work)
        {
            var scale = DesktopScaling;
            var width = (int)Math.Round(Bounds.Width * scale);
            var height = (int)Math.Round(Bounds.Height * scale);
            Position = new PixelPoint(work.Right - width, work.Bottom - height);
        }

        if (!_reducedMotion)
        {
            Opacity = 0;
            Transitions = [new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(250) }];
            Dispatcher.UIThread.Post(() => Opacity = 1);
        }

        _timer.Start();
    }
}
