using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Threading;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Ipc;
using BackupHub.Tray.Localization;
using BackupHub.Tray.Resources;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Presentation;

/// <summary>
/// Turns what the agent says into what the user sees: the icon of the state, its tooltip and the menu, and carries the
/// few actions of the menu back to the agent. It owns no logic of its own about states or entries (see
/// <see cref="TrayStateResolver"/> and <see cref="TrayMenuModel"/>) and never talks to the server.
/// </summary>
internal sealed class TrayController : IDisposable
{
    private static readonly TimeSpan NoticeLifetime = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(400);

    private readonly AgentLink _link;
    private readonly IpcClient _client;
    private readonly IShellLauncher _shell;
    private readonly TimeProvider _time;
    private readonly string _productName;
    private readonly bool _reducedMotion;
    private readonly TraySettingsStore _settings;
    private readonly CultureInfo _systemCulture;
    private readonly TrayWindows _windows;
    private readonly ToastPolicy _toasts = new();
    private LanguageChoice _language;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<(TrayState, int), WindowIcon> _icons = [];
    private readonly DispatcherTimer _animation = new() { Interval = FrameInterval };
    private AgentSnapshot _snapshot = new(null, null, DateTimeOffset.MinValue);
    private TrayState _state = TrayState.Stopped;
    private int _frame;
    private string? _notice;
    private DateTimeOffset _noticeAt;

    public TrayController(AgentLink link, IpcClient client, IShellLauncher shell, TimeProvider time, string productName, bool reducedMotion, TraySettingsStore settings)
    {
        _link = link;
        _client = client;
        _shell = shell;
        _time = time;
        _productName = productName;
        _reducedMotion = reducedMotion;
        _settings = settings;
        _systemCulture = Strings.UiCulture;
        _language = settings.LoadLanguage();
        Strings.UiCulture = Localization.Localization.Resolve(_language, _systemCulture);
        _windows = new TrayWindows(
            productName,
            reducedMotion,
            () => _ = ExecuteAsync(new MenuEntry(TrayMenuIds.CancelRun, string.Empty, true, MenuAction.CancelRun)),
            () => _ = ExecuteAsync(new MenuEntry(TrayMenuIds.OpenConsole, string.Empty, true, MenuAction.OpenConsole)),
            ChangeLanguage);
        Icon = new TrayIcon { IsVisible = true };
        _animation.Tick += (_, _) =>
        {
            _frame = (_frame + 1) % TrayIconRenderer.RunningFrames;
            ShowIcon();
        };
        Icon.Clicked += (_, _) => _windows.ShowStatus();
        _link.Changed += snapshot => Dispatcher.UIThread.Post(() =>
        {
            Apply(snapshot);
            foreach (var toast in _toasts.Evaluate(snapshot.Status))
            {
                _windows.Toast(toast);
            }
        });
        Apply(_snapshot);
    }

    public TrayIcon Icon { get; }

    public void Start() => _ = _link.RunAsync(_lifetime.Token);

    public void Dispose()
    {
        _lifetime.Cancel();
        _animation.Stop();
        _windows.Dispose();
        Icon.IsVisible = false;
        Icon.Dispose();
        _lifetime.Dispose();
    }

    internal void Apply(AgentSnapshot snapshot)
    {
        _snapshot = snapshot;
        var assessment = TrayStateResolver.Resolve(snapshot.Status, _time.GetUtcNow());
        if (assessment.State != _state)
        {
            _frame = 0;
        }

        _state = assessment.State;
        if (_notice is not null && _time.GetUtcNow() - _noticeAt > NoticeLifetime)
        {
            _notice = null;
        }

        ShowIcon();
        if (_state == TrayState.Running && !_reducedMotion)
        {
            _animation.Start();
        }
        else
        {
            _animation.Stop();
        }

        _windows.Update(StatusWindowModel.Build(assessment, snapshot.Status, _notice), _language);
        Icon.ToolTipText = TooltipFormatter.Format(_productName, assessment, snapshot.Status);
        Icon.Menu = ToNative(TrayMenuModel.Build(new TrayMenuContext(assessment, snapshot.Status, snapshot.LogPath, _notice, _productName)));
    }

    private void ShowIcon()
    {
        var key = (_state, _state == TrayState.Running ? _frame : 0);
        if (!_icons.TryGetValue(key, out var icon))
        {
            icon = new WindowIcon(TrayIconRenderer.Render(key.Item1, key.Item2));
            _icons[key] = icon;
        }

        Icon.Icon = icon;
    }

    private NativeMenu ToNative(IReadOnlyList<MenuEntry> entries)
    {
        var menu = new NativeMenu();
        foreach (var entry in entries)
        {
            if (entry.IsSeparator)
            {
                menu.Add(new NativeMenuItemSeparator());
                continue;
            }

            var item = new NativeMenuItem(entry.Text) { IsEnabled = entry.Enabled };
            if (entry.Children is { Count: > 0 } children)
            {
                item.Menu = ToNative(children);
            }
            else if (entry.Action != MenuAction.None)
            {
                var captured = entry;
                item.Click += (_, _) => _ = ExecuteAsync(captured);
            }

            menu.Add(item);
        }

        return menu;
    }

    private async Task ExecuteAsync(MenuEntry entry)
    {
        string? notice = null;
        try
        {
            switch (entry.Action)
            {
                case MenuAction.RunJob when entry.JobId is { } jobId:
                    await _client.RunJobNowAsync(jobId, _lifetime.Token).ConfigureAwait(true);
                    break;
                case MenuAction.ShowStatus:
                    _windows.ShowStatus();
                    break;
                case MenuAction.CancelRun:
                    await _client.CancelRunAsync(_lifetime.Token).ConfigureAwait(true);
                    break;
                case MenuAction.OpenConsole when ShellTargets.TryParseConsoleUrl(_snapshot.Status?.ServerUrl) is { } url:
                    _shell.Open(url.AbsoluteUri);
                    break;
                case MenuAction.OpenLogs when ShellTargets.TryParseLogFolder(_snapshot.LogPath) is { } folder:
                    _shell.Open(folder);
                    break;
                default:
                    break;
            }
        }
        catch (IpcRefusedException ex)
        {
            notice = NoticeFor(ex.Code);
        }
        catch (Exception ex) when (ex is AgentUnreachableException or Win32Exception or IOException or InvalidOperationException)
        {
            notice = Strings.Get("Notice_Failed");
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (notice is not null)
        {
            _notice = notice;
            _noticeAt = _time.GetUtcNow();
        }

        _link.RequestRefresh();
        Apply(_snapshot);
    }

    /// <summary>The user picked a language in the status window: kept for the session and saved for the next ones.</summary>
    private void ChangeLanguage(LanguageChoice choice)
    {
        _language = choice;
        Strings.UiCulture = Localization.Localization.Resolve(choice, _systemCulture);
        _settings.SaveLanguage(choice);
        Apply(_snapshot);
    }

    internal static string NoticeFor(string code) => Strings.Get(code switch
    {
        IpcErrors.Forbidden => "Notice_Forbidden",
        IpcErrors.Busy => "Notice_Busy",
        IpcErrors.NotFound => "Notice_NotFound",
        IpcErrors.NotRunning => "Notice_NotRunning",
        _ => "Notice_Failed",
    });
}
