using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using BackupHub.Tray.Localization;
using BackupHub.Tray.Resources;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Presentation;

/// <summary>
/// The status window of the tray: state, jobs of this machine with their last result and next due time, the backup in
/// progress, and the language. It follows the theme of Windows. Closing it hides it; nothing in it quits or stops the
/// client or the service: the only action on a backup is cancelling the one in progress (same as the menu).
/// </summary>
internal sealed class StatusWindow : Window
{
    private readonly string _productName;
    private readonly Color _accent;
    private readonly Action _cancelRun;
    private readonly Action _openConsole;
    private readonly Action<LanguageChoice> _languageChanged;
    private readonly Bitmap? _logo;
    private StatusWindowModel? _model;
    private LanguageChoice _choice;
    private bool _building;

    public StatusWindow(string productName, Color accent, Bitmap? logo, Action cancelRun, Action openConsole, Action<LanguageChoice> languageChanged)
    {
        _productName = productName;
        _accent = accent;
        _logo = logo;
        _cancelRun = cancelRun;
        _openConsole = openConsole;
        _languageChanged = languageChanged;
        Title = productName;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = Ui.Font;
        if (logo is not null)
        {
            Icon = new WindowIcon(logo);
        }

        ActualThemeVariantChanged += (_, _) => Rebuild();
        // The X of the window hides it: the client itself lives with the session, nobody closes it from here.
        Closing += (_, e) =>
        {
            if (e.CloseReason == WindowCloseReason.WindowClosing)
            {
                e.Cancel = true;
                Hide();
            }
        };
        Rebuild();
    }

    public void Update(StatusWindowModel model, LanguageChoice choice)
    {
        _model = model;
        _choice = choice;
        Rebuild();
    }

    private ThemePalette Palette => TrayTokens.For(ActualThemeVariant);

    private void Rebuild()
    {
        var palette = Palette;
        Background = Ui.Brush(palette.Background);
        if (_model is null)
        {
            Content = new Border();
            return;
        }

        _building = true;
        try
        {
            Content = BuildContent(_model, palette);
        }
        finally
        {
            _building = false;
        }
    }

    private StackPanel BuildContent(StatusWindowModel model, ThemePalette palette)
    {
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
        root.Children.Add(Header(model, palette));
        if (model.Running is { } running)
        {
            root.Children.Add(RunningCard(running, palette));
        }

        root.Children.Add(JobsCard(model, palette));
        if (model.Notice is { } notice)
        {
            root.Children.Add(new Border
            {
                Background = Ui.Brush(palette.SoftOf(TrayTokens.Warning)),
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(14, 8),
                Child = Ui.Text(notice, palette, 12.5),
            });
        }

        root.Children.Add(Footer(model, palette));
        return root;
    }

    private Grid Header(StatusWindowModel model, ThemePalette palette)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var title = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(Ui.Text(_productName, palette, 18, FontWeight.SemiBold));
        title.Children.Add(StateBadge(model, palette));
        if (_logo is not null)
        {
            grid.Children.Add(new Image { Source = _logo, Width = 40, Height = 40, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center });
        }

        Grid.SetColumn(title, 1);
        grid.Children.Add(title);
        return grid;
    }

    private static Border StateBadge(StatusWindowModel model, ThemePalette palette)
    {
        var colour = Ui.StateColour(model.Assessment.State);
        var soft = model.Assessment.State switch
        {
            TrayState.Ok => palette.SuccessSoft,
            TrayState.Failed => palette.DangerSoft,
            _ => palette.SoftOf(colour),
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Ui.Dot(colour, 9));
        row.Children.Add(Ui.Text(model.StateText, palette, 12, FontWeight.SemiBold));
        return new Border { Background = Ui.Brush(soft), CornerRadius = new CornerRadius(999), Padding = new Thickness(12, 5), HorizontalAlignment = HorizontalAlignment.Left, Child = row };
    }

    private Border RunningCard(StatusRunning running, ThemePalette palette)
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(Ui.Text(running.JobName, palette, 14, FontWeight.SemiBold));
        var bar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 8,
            CornerRadius = new CornerRadius(999),
            Foreground = Ui.Brush(_accent),
            Background = Ui.Brush(palette.Surface2),
            IsIndeterminate = running.Percent is null,
            Value = running.Percent ?? 0,
            ShowProgressText = false,
        };
        stack.Children.Add(bar);
        stack.Children.Add(Ui.Text(running.Text, palette, 12, muted: true));
        // Cancels the backup in progress only (CancelRun): the same request as the menu entry, never the service.
        stack.Children.Add(Ui.Pill(Strings.Get("Menu_CancelRun"), palette.Surface, palette.Surface2, palette.Text, palette.Border, _cancelRun));
        return Ui.Card(palette, stack);
    }

    private static Border JobsCard(StatusWindowModel model, ThemePalette palette)
    {
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(new TextBlock { Text = Strings.Get("Window_Jobs"), FontFamily = Ui.Font, FontSize = 12, Foreground = Ui.Brush(palette.MutedText), Margin = new Thickness(0, 0, 0, 6) });
        if (model.Jobs.Count == 0)
        {
            stack.Children.Add(Ui.Text(Strings.Get("Window_NoJobs"), palette, 13, muted: true));
        }

        for (var i = 0; i < model.Jobs.Count; i++)
        {
            var job = model.Jobs[i];
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 8) };
            var dot = Ui.Dot(Ui.ResultColour(job.Result), 10);
            dot.Margin = new Thickness(0, 4, 12, 0);
            dot.VerticalAlignment = VerticalAlignment.Top;
            row.Children.Add(dot);
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(Ui.Text(job.Name, palette, 13.5, FontWeight.SemiBold));
            text.Children.Add(Ui.Text(job.ResultText, palette, 12, muted: true));
            if (job.NextText is { } next)
            {
                text.Children.Add(Ui.Text(next, palette, 12, muted: true));
            }

            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            stack.Children.Add(i == 0 ? row : new Border { BorderBrush = Ui.Brush(palette.Border), BorderThickness = new Thickness(0, 1, 0, 0), Child = row });
        }

        return Ui.Card(palette, stack);
    }

    private StackPanel Footer(StatusWindowModel model, ThemePalette palette)
    {
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(Ui.Pill(Strings.Get("Menu_OpenConsole"), _accent, TrayTokens.Blend(_accent, palette.Ink, 0.85), TrayTokens.OnColor, _accent, _openConsole, model.CanOpenConsole));

        var language = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var label = Ui.Text(Strings.Get("Window_Language"), palette, 12, muted: true);
        label.VerticalAlignment = VerticalAlignment.Center;
        language.Children.Add(label);
        var combo = new ComboBox
        {
            FontFamily = Ui.Font,
            FontSize = 12,
            CornerRadius = new CornerRadius(999),
            MinWidth = 170,
            Background = Ui.Brush(palette.Surface),
            Foreground = Ui.Brush(palette.Text),
            BorderBrush = Ui.Brush(palette.Border),
            ItemsSource = new[] { Strings.Get("Language_System"), Strings.Get("Language_French"), Strings.Get("Language_English") },
            SelectedIndex = (int)_choice,
        };
        combo.SelectionChanged += (_, _) =>
        {
            if (!_building && combo.SelectedIndex is >= 0 and <= 2 && (LanguageChoice)combo.SelectedIndex != _choice)
            {
                var choice = (LanguageChoice)combo.SelectedIndex;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => _languageChanged(choice));
            }
        };
        Grid.SetColumn(combo, 1);
        language.Children.Add(combo);
        stack.Children.Add(language);
        stack.Children.Add(Ui.Text(model.AgentVersionText, palette, 11, muted: true));
        return stack;
    }
}
