using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Kvasir.Desktop.ViewModels;
using Windows.Media;

namespace Kvasir.Desktop.Services;

internal sealed class WindowsMediaControls : IDisposable
{
    private const int WmAppCommand = 0x0319;
    private readonly HwndSource _source;
    private readonly ControlViewModel _player;
    private readonly SystemMediaTransportControls? _controls;
    private bool _disposed;
    private (string Status, string Title, string Artist, bool Previous, bool Seek) _lastState;

    public WindowsMediaControls(HwndSource source, ControlViewModel player)
    {
        _source = source;
        _player = player;
        _source.AddHook(WindowMessage);
        try
        {
            _controls = SystemMediaTransportControlsInterop.GetForWindow(source.Handle);
        }
        catch (COMException)
        {
            // Foreground media keys still work if the Windows media session is unavailable.
            return;
        }
        _controls.ButtonPressed += MediaButtonPressed;
        _player.PropertyChanged += PlayerChanged;
        UpdateSession();
    }

    private void PlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ControlViewModel.MediaPlaybackState)) UpdateSession();
    }

    private void UpdateSession()
    {
        if (_controls == null) return;
        string status = _player.MediaPlaybackState;
        bool active = status is "Playing" or "Paused";
        var state = (Status: status, Title: _player.CurrentTitle, Artist: _player.CurrentDetail,
            Previous: _player.CanGoPrevious, Seek: _player.Duration > 0);
        if (state == _lastState) return;
        if (active && (state.Title != _lastState.Title || state.Artist != _lastState.Artist || _lastState.Status == "None"))
        {
            var display = _controls.DisplayUpdater;
            display.Type = MediaPlaybackType.Music;
            display.MusicProperties.Title = state.Title;
            display.MusicProperties.Artist = state.Artist;
            display.Update();
        }
        _controls.IsPlayEnabled = active;
        _controls.IsPauseEnabled = active;
        _controls.IsNextEnabled = active;
        _controls.IsPreviousEnabled = active && state.Previous;
        _controls.IsRewindEnabled = active && state.Seek;
        _controls.IsFastForwardEnabled = active && state.Seek;
        _controls.PlaybackStatus = status switch
        {
            "Playing" => MediaPlaybackStatus.Playing,
            "Paused" => MediaPlaybackStatus.Paused,
            _ => MediaPlaybackStatus.Closed,
        };
        _controls.IsEnabled = active;
        _lastState = state;
    }

    private void MediaButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        string? command = args.Button switch
        {
            SystemMediaTransportControlsButton.Play => "resume",
            SystemMediaTransportControlsButton.Pause => "pause",
            SystemMediaTransportControlsButton.Next => "skip",
            SystemMediaTransportControlsButton.Previous => "previous",
            SystemMediaTransportControlsButton.Rewind => "seek-backward",
            SystemMediaTransportControlsButton.FastForward => "seek-forward",
            _ => null,
        };
        if (command != null) _ = _source.Dispatcher.InvokeAsync(() => TryExecute(command));
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmAppCommand) return IntPtr.Zero;
        string? command = DecodeAppCommand(lParam);
        handled = command != null && TryExecute(command);
        return handled ? new IntPtr(1) : IntPtr.Zero;
    }

    internal static string? DecodeAppCommand(IntPtr lParam) => ((lParam.ToInt64() >> 16) & 0x0fff) switch
    {
        8 => "toggle-mute",     // APPCOMMAND_VOLUME_MUTE
        11 => "skip",           // APPCOMMAND_MEDIA_NEXTTRACK
        12 => "previous",       // APPCOMMAND_MEDIA_PREVIOUSTRACK
        14 => "toggle-play",    // APPCOMMAND_MEDIA_PLAY_PAUSE
        46 => "resume",         // APPCOMMAND_MEDIA_PLAY
        47 => "pause",          // APPCOMMAND_MEDIA_PAUSE
        49 => "seek-forward",   // APPCOMMAND_MEDIA_FAST_FORWARD
        50 => "seek-backward",  // APPCOMMAND_MEDIA_REWIND
        _ => null,
    };

    private bool TryExecute(string command)
    {
        if (_disposed || !_player.GuildEnabled || !_player.ActionCommand.CanExecute(command)) return false;
        if (command != "toggle-mute" && _player.MediaPlaybackState == "None") return false;
        if (command == "previous" && !_player.CanGoPrevious) return false;
        if ((command is "seek-backward" or "seek-forward") && !_player.CanSeek) return false;
        _player.ActionCommand.Execute(command);
        return true;
    }

    public void Dispose()
    {
        _disposed = true;
        _source.RemoveHook(WindowMessage);
        if (_controls == null) return;
        _player.PropertyChanged -= PlayerChanged;
        _controls.ButtonPressed -= MediaButtonPressed;
        _controls.IsEnabled = false;
    }
}
