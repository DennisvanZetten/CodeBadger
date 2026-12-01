using CodeBadger.Models;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;

namespace CodeBadger.Services;

/// <summary>Creates and tracks native windows hosting a repository workspace.</summary>
public sealed class RepositoryDetachedWindowService(
    WindowTitleBarService titleBar,
    ILogger<RepositoryDetachedWindowService> logger)
{
    private readonly Dictionary<Guid, Window> _windows = [];
    private readonly Dictionary<string, Window> _utilityWindows = [];
    private readonly HashSet<Guid> _docking = [];
    private readonly HashSet<Guid> _preservingSessions = [];
    private readonly Dictionary<Guid, (int PointerX, int PointerY, int WindowX, int WindowY)> _windowDrags = [];
    private readonly Dictionary<Guid, (int PointerX, int PointerY)> _pendingWindowDrags = [];

    public event Action? StateChanged;
    public event Action<Guid>? DockRequested;
    public event Action<bool>? DockDragChanged;

    public bool IsDetached(Guid repositoryId) => _windows.ContainsKey(repositoryId) && !_docking.Contains(repositoryId);

    public bool ShouldPreserveSession(Guid repositoryId) => _preservingSessions.Contains(repositoryId);

    public bool IsDocking(Guid repositoryId) => _docking.Contains(repositoryId);

    public void SetDockDragActive(bool active) => DockDragChanged?.Invoke(active);

    public void BeginDetachedWindowDrag(Guid repositoryId, int pointerX, int pointerY)
    {
#if WINDOWS
        if (_windows.TryGetValue(repositoryId, out var window) &&
            window.Handler?.PlatformView is Microsoft.UI.Xaml.Window nativeWindow)
        {
            var position = nativeWindow.AppWindow.Position;
            var start = _pendingWindowDrags.Remove(repositoryId, out var pending) ? pending : (pointerX, pointerY);
            _windowDrags[repositoryId] = (start.Item1, start.Item2, position.X, position.Y);
            MoveDetachedWindow(repositoryId, pointerX, pointerY);
        }
#endif
    }

    public bool MoveDetachedWindow(Guid repositoryId, int pointerX, int pointerY)
    {
#if WINDOWS
        if (!_windowDrags.ContainsKey(repositoryId))
            BeginDetachedWindowDrag(repositoryId, pointerX, pointerY);
        if (_windowDrags.TryGetValue(repositoryId, out var drag) && _windows.TryGetValue(repositoryId, out var window) &&
            window.Handler?.PlatformView is Microsoft.UI.Xaml.Window nativeWindow)
        {
            nativeWindow.AppWindow.Move(new Windows.Graphics.PointInt32(
                drag.WindowX + pointerX - drag.PointerX,
                drag.WindowY + pointerY - drag.PointerY));
            return true;
        }
#endif
        return false;
    }

    public void EndDetachedWindowDrag(Guid repositoryId) => _windowDrags.Remove(repositoryId);

    public bool TryDockAtCursor(Guid repositoryId)
    {
        EndDetachedWindowDrag(repositoryId);
        var overMainWindow = false;
#if WINDOWS
        if (GetCursorPos(out var cursor))
        {
            var mainWindow = Application.Current?.Windows.FirstOrDefault(window =>
                window.Page is MainPage page && page.DetachedRepositoryId is null);
            if (mainWindow?.Handler?.PlatformView is Microsoft.UI.Xaml.Window nativeWindow)
            {
                var position = nativeWindow.AppWindow.Position;
                var size = nativeWindow.AppWindow.Size;
                overMainWindow = cursor.X >= position.X && cursor.X < position.X + size.Width &&
                                 cursor.Y >= position.Y && cursor.Y < position.Y + size.Height;
            }
        }
#endif
        DockDragChanged?.Invoke(false);
        if (!overMainWindow)
            return false;
        Dock(repositoryId);
        return true;
    }

#if WINDOWS
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }
#endif

    public void BeginTransfer(Guid repositoryId) => _preservingSessions.Add(repositoryId);

    public void MarkWorkspaceAttached(Guid repositoryId)
    {
        _docking.Remove(repositoryId);
        _ = ClearSessionTransferAsync(repositoryId);
    }

    private async Task ClearSessionTransferAsync(Guid repositoryId)
    {
        await Task.Delay(5000);
        _preservingSessions.Remove(repositoryId);
    }

    public void RegisterDetached(Guid repositoryId, Window window)
    {
        if (_windows.TryGetValue(repositoryId, out var registered) && ReferenceEquals(registered, window))
            return;
        _windows[repositoryId] = window;
        window.Destroying += (_, _) =>
        {
            if (_windows.TryGetValue(repositoryId, out var current) && ReferenceEquals(current, window))
            {
                _windows.Remove(repositoryId);
                if (_docking.Contains(repositoryId))
                {
                    StateChanged?.Invoke();
                    return;
                }
                // Closing the floating window returns its workspace to the main tab strip.
                _docking.Add(repositoryId);
                _preservingSessions.Add(repositoryId);
                DockRequested?.Invoke(repositoryId);
                StateChanged?.Invoke();
            }
        };
        StateChanged?.Invoke();
    }

    private bool Toggle(RepositoryEntry repository)
    {
        if (_windows.TryGetValue(repository.Id, out var existing))
        {
            try
            {
                Activate(existing);
                return true;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Could not activate detached repository window {RepositoryId}.", repository.Id);
                return false;
            }
        }

        var page = new MainPage($"/repository/{repository.Id}");
        var window = new Window(page)
        {
            Title = string.IsNullOrWhiteSpace(repository.Name) ? repository.Path : repository.Name,
            Width = 1100,
            Height = 760
        };
        try
        {
            ConfigureInitialMacSize(window, 1100, 760);
            titleBar.Configure(window, showSettings: false, title: window.Title);
            RegisterDetached(repository.Id, window);
            var application = Application.Current
                ?? throw new InvalidOperationException("The application is not available to open a repository window.");
            application.OpenWindow(window);
            return true;
        }
        catch (Exception exception)
        {
            var windowWasOpened = Application.Current?.Windows.Any(candidate => ReferenceEquals(candidate, window)) == true;
            if (windowWasOpened)
                return true;

            if (_windows.TryGetValue(repository.Id, out var registered) && ReferenceEquals(registered, window))
            {
                _windows.Remove(repository.Id);
                StateChanged?.Invoke();
            }
            _docking.Remove(repository.Id);
            _preservingSessions.Remove(repository.Id);
            _pendingWindowDrags.Remove(repository.Id);
            logger.LogError(exception, "Could not open detached repository window {RepositoryId}.", repository.Id);
            return false;
        }
    }

    public void OpenManualWindow()
    {
        OpenUtilityWindow("/manual", "CodeBadger — Manual", 920, 760);
    }

    public void OpenLogsWindow()
    {
        OpenUtilityWindow("/logs", "CodeBadger — Logs", 1100, 760);
    }

    public void CloseUtilityWindow(string path)
    {
        if (!_utilityWindows.TryGetValue(path, out var window))
            return;

        Application.Current?.CloseWindow(window);
    }

    public void CloseUtilityWindows()
    {
        foreach (var window in _utilityWindows.Values.ToArray())
            Application.Current?.CloseWindow(window);
    }

    private void OpenUtilityWindow(string path, string title, double width, double height)
    {
        var trackWindow = OperatingSystem.IsMacCatalyst();
        if (trackWindow && _utilityWindows.TryGetValue(path, out var existing))
        {
            Activate(existing);
            return;
        }

        var window = new Window(new MainPage(path))
        {
            Title = title,
            Width = width,
            Height = height
        };
        ConfigureInitialMacSize(window, width, height);
        titleBar.Configure(window, showSettings: false, title: window.Title);
        if (trackWindow)
        {
            _utilityWindows[path] = window;
            window.Destroying += (_, _) =>
            {
                if (_utilityWindows.TryGetValue(path, out var current) && ReferenceEquals(current, window))
                    _utilityWindows.Remove(path);
            };
        }
        Application.Current?.OpenWindow(window);
    }

    private static void ConfigureInitialMacSize(Window window, double width, double height)
    {
#if MACCATALYST
        // Apply size restrictions only after the native scene is activated.
        // Catalyst's initial Width/Height alone can leave the content geometry
        // stale until the first user resize. Restore the original restrictions
        // after the native window has processed the requested size.
        EventHandler? activated = null;
        EventHandler? destroying = null;
        var closed = false;
        activated = (_, _) =>
        {
            window.Activated -= activated;
            window.Dispatcher.Dispatch(() =>
            {
                if (closed)
                    return;
                var minimumWidth = window.MinimumWidth;
                var minimumHeight = window.MinimumHeight;
                var maximumWidth = window.MaximumWidth;
                var maximumHeight = window.MaximumHeight;
                window.MaximumWidth = width;
                window.MaximumHeight = height;
                window.MinimumWidth = width;
                window.MinimumHeight = height;
                window.Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(200), () =>
                {
                    if (!closed)
                    {
                        window.MinimumWidth = minimumWidth;
                        window.MinimumHeight = minimumHeight;
                        window.MaximumWidth = maximumWidth;
                        window.MaximumHeight = maximumHeight;
                    }
                    window.Destroying -= destroying;
                });
            });
        };
        destroying = (_, _) =>
        {
            closed = true;
            window.Activated -= activated;
            window.Destroying -= destroying;
        };
        window.Activated += activated;
        window.Destroying += destroying;
#endif
    }

    public Task<bool> Undock(RepositoryEntry repository, int? pointerX = null, int? pointerY = null)
    {
        return MainThread.InvokeOnMainThreadAsync(() =>
        {
            if (IsDetached(repository.Id))
            {
                Focus(repository.Id);
                return true;
            }

            BeginTransfer(repository.Id);
            if (pointerX is { } x && pointerY is { } y)
                _pendingWindowDrags[repository.Id] = (x, y);
            return Toggle(repository);
        });
    }

    public void Focus(Guid repositoryId)
    {
        if (_windows.TryGetValue(repositoryId, out var window))
            Activate(window);
    }

    public void Dock(Guid repositoryId)
    {
        if (!_windows.TryGetValue(repositoryId, out var window))
            return;
        _docking.Add(repositoryId);
        BeginTransfer(repositoryId);
        DockRequested?.Invoke(repositoryId);
        Application.Current?.CloseWindow(window);
        _ = ClearDockingAsync(repositoryId);
    }

    private async Task ClearDockingAsync(Guid repositoryId)
    {
        await Task.Delay(1500);
        if (_windows.ContainsKey(repositoryId))
            _docking.Remove(repositoryId);
    }

    private static void Activate(Window window)
    {
#if WINDOWS
        if (window.Handler?.PlatformView is Microsoft.UI.Xaml.Window nativeWindow)
            nativeWindow.Activate();
#elif MACCATALYST
        if (window.Handler?.PlatformView is UIKit.UIWindow nativeWindow)
            nativeWindow.MakeKeyAndVisible();
#endif
    }
}
