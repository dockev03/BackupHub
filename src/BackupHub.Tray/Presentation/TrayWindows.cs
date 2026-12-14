using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using BackupHub.Tray.Localization;
using BackupHub.Tray.Resources;

namespace BackupHub.Tray.Presentation;

/// <summary>The windows of the tray (status and toasts), created on first use and kept in sync with what the agent says.</summary>
internal sealed class TrayWindows(string productName, bool reducedMotion, Action cancelRun, Action openConsole, Action<LanguageChoice> languageChanged) : IDisposable
{
    private readonly Color _accent = TrayTokens.AccentOf(BrandInfo.TrayAccent());
    private StatusWindow? _status;
    private ToastWindow? _toast;
    private StatusWindowModel? _model;
    private LanguageChoice _choice;
    private Bitmap? _logo;
    private bool _logoLoaded;

    public void Update(StatusWindowModel model, LanguageChoice choice)
    {
        _model = model;
        _choice = choice;
        _status?.Update(model, choice);
    }

    public void ShowStatus()
    {
        _status ??= new StatusWindow(productName, _accent, Logo(), cancelRun, openConsole, languageChanged);
        if (_model is not null)
        {
            _status.Update(_model, _choice);
        }

        if (!_status.IsVisible)
        {
            _status.Show();
        }

        _status.WindowState = WindowState.Normal;
        _status.Activate();
    }

    public void Toast(ToastRequest request)
    {
        // One toast at a time: a newer one replaces the one still showing.
        _toast?.Close();
        var toast = new ToastWindow(request, Application.Current?.ActualThemeVariant, reducedMotion, ShowStatus);
        toast.Closed += (_, _) =>
        {
            if (ReferenceEquals(_toast, toast))
            {
                _toast = null;
            }
        };
        _toast = toast;
        toast.Show();
    }

    public void Dispose()
    {
        _toast?.Close();
        if (_status is not null)
        {
            // The only real close: the tray is ending (see the Closing handler of the window).
            _status.Close();
        }

        _logo?.Dispose();
    }

    private Bitmap? Logo()
    {
        if (_logoLoaded)
        {
            return _logo;
        }

        _logoLoaded = true;
        try
        {
            using var stream = BrandInfo.OpenLogo();
            _logo = stream is null ? null : new Bitmap(stream);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or NotSupportedException)
        {
            _logo = null;
        }

        return _logo;
    }
}
