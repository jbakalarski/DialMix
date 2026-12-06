using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace DialMix;

public interface IAudioEngine : IDisposable
{
    event EventHandler<VolumeChange>? Changed;
    IReadOnlyList<AudioTargetInfo> EnumerateTargets();
    AudioTargetInfo? Get(string id);
    void SetVolume(string id, float volume);
    void SetMute(string id, bool muted);
    void ToggleMute(string id);
}

public sealed class WindowsAudioEngine : IAudioEngine
{
    private const string ActiveApplicationId = "active-application";
    private const uint MonitorDefaultToNearest = 2;
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly Dictionary<string, AudioTargetInfo> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, (AudioSessionControl Session, IAudioSessionEventsHandler Handler)> _sessionSubscriptions = [];
    private readonly object _sync = new();
    private readonly ILogger<WindowsAudioEngine> _logger;
    public event EventHandler<VolumeChange>? Changed;

    public WindowsAudioEngine(ILogger<WindowsAudioEngine> logger)
    {
        _logger = logger;
        _enumerator.RegisterEndpointNotificationCallback(new EndpointNotifications(this));
    }

    public IReadOnlyList<AudioTargetInfo> EnumerateTargets()
    {
        var result = new List<AudioTargetInfo>
        {
            ReadDefaultEndpoint("system", DataFlow.Render, "System volume", TargetType.System)
        };

        AddEndpoints(result, DataFlow.Render);
        AddEndpoints(result, DataFlow.Capture);
        foreach (var session in Sessions()) result.Add(session);
        result.Add(GetActiveApplicationTarget());
        lock (_sync) { _known.Clear(); foreach (var item in result) _known[item.Id] = item; }
        return result;
    }

    private void AddEndpoints(List<AudioTargetInfo> result, DataFlow flow)
    {
        try
        {
            foreach (var endpoint in _enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                try { result.Add(ReadEndpoint(endpoint.ID, endpoint)); }
                catch (Exception exception) { _logger.LogWarning(exception, "Unable to read {Flow} audio endpoint {EndpointId}.", flow, endpoint.ID); }
                finally { endpoint.Dispose(); }
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Unable to enumerate {Flow} audio endpoints.", flow);
        }
    }

    public AudioTargetInfo? Get(string id)
    {
        if (id.Equals("system", StringComparison.OrdinalIgnoreCase))
        {
            return ReadDefaultEndpoint(id, DataFlow.Render, "System volume", TargetType.System);
        }

        if (id.Equals(ActiveApplicationId, StringComparison.OrdinalIgnoreCase)) return GetActiveApplicationTarget();

        if (TryEndpoint(id, out var device))
        {
            using (device) return ReadEndpoint(id, device);
        }

        if (TrySession(id, out var session))
        {
            using (session)
            {
                var pid = (int)session.GetProcessID;
                string name;
                try { name = Process.GetProcessById(pid).ProcessName; } catch { return null; }
                return new AudioTargetInfo($"app:{pid}", name, TargetType.Application, session.SimpleAudioVolume.Volume, session.SimpleAudioVolume.Mute, true, name, ReadApplicationIcon(pid));
            }
        }

        return null;
    }

    public void SetVolume(string id, float volume)
    {
        volume = Math.Clamp(volume, 0, 1);
        if (id.Equals("system", StringComparison.OrdinalIgnoreCase))
        {
            using var endpoint = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            endpoint.AudioEndpointVolume.MasterVolumeLevelScalar = volume;
            Publish(id, volume, endpoint.AudioEndpointVolume.Mute);
            return;
        }
        if (TryEndpoint(id, out var device)) using (device) { device.AudioEndpointVolume.MasterVolumeLevelScalar = volume; Publish(id, volume, device.AudioEndpointVolume.Mute); return; }
        if (TrySession(id, out var session)) using (session) { session.SimpleAudioVolume.Volume = volume; Publish(id, volume, session.SimpleAudioVolume.Mute); }
    }

    public void SetMute(string id, bool muted)
    {
        if (id.Equals("system", StringComparison.OrdinalIgnoreCase))
        {
            using var endpoint = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            endpoint.AudioEndpointVolume.Mute = muted; Publish(id, endpoint.AudioEndpointVolume.MasterVolumeLevelScalar, muted); return;
        }
        if (TryEndpoint(id, out var device)) using (device) { device.AudioEndpointVolume.Mute = muted; Publish(id, device.AudioEndpointVolume.MasterVolumeLevelScalar, muted); return; }
        if (TrySession(id, out var session)) using (session) { session.SimpleAudioVolume.Mute = muted; Publish(id, session.SimpleAudioVolume.Volume, muted); }
    }

    public void ToggleMute(string id) { var target = Get(id); if (target is not null) SetMute(id, !target.Muted); }

    private AudioTargetInfo ReadEndpoint(string id, DataFlow flow, string name) { using var endpoint = _enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia); return ReadEndpoint(id, endpoint) with { Name = name, Type = flow == DataFlow.Capture ? TargetType.InputDevice : TargetType.System }; }
    private static AudioTargetInfo ReadEndpoint(string id, MMDevice endpoint) => new(id, endpoint.FriendlyName, endpoint.DataFlow == DataFlow.Capture ? TargetType.InputDevice : TargetType.OutputDevice, endpoint.AudioEndpointVolume.MasterVolumeLevelScalar, endpoint.AudioEndpointVolume.Mute, endpoint.State == DeviceState.Active);

    private AudioTargetInfo ReadDefaultEndpoint(string id, DataFlow flow, string name, TargetType type)
    {
        try
        {
            using var endpoint = _enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            return ReadEndpoint(id, endpoint) with { Name = name, Type = type };
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Unable to read the default {Flow} audio endpoint.", flow);
            return new AudioTargetInfo(id, name, type, 0, false, false);
        }
    }

    private IReadOnlyList<AudioTargetInfo> Sessions()
    {
        var result = new List<AudioTargetInfo>();
        MMDevice? endpoint = null;
        try
        {
            endpoint = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = endpoint.AudioSessionManager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                AudioSessionControl? session = null;
                var ownsSession = true;
                try
                {
                    session = sessions[i];
                    var pid = (int)session.GetProcessID;
                    if (pid == 0) { session.Dispose(); continue; }
                    string name; try { name = Process.GetProcessById(pid).ProcessName; } catch { session.Dispose(); continue; }
                    lock (_sync)
                    {
                        if (!_sessionSubscriptions.ContainsKey(pid))
                        {
                            var handler = new SessionEvents(pid, this);
                            session.RegisterEventClient(handler);
                            _sessionSubscriptions[pid] = (session, handler);
                            ownsSession = false;
                        }
                        else
                        {
                            session.Dispose();
                            session = _sessionSubscriptions[pid].Session;
                            ownsSession = false;
                        }
                    }
                    result.Add(new AudioTargetInfo($"app:{pid}", name, TargetType.Application, session.SimpleAudioVolume.Volume, session.SimpleAudioVolume.Mute, true, name, ReadApplicationIcon(pid)));
                }
                catch (Exception exception)
                {
                    if (ownsSession) session?.Dispose();
                    _logger.LogWarning(exception, "Unable to read an application audio session.");
                }
            }
        }
        catch (Exception exception) { _logger.LogWarning(exception, "Unable to enumerate application audio sessions."); }
        finally { endpoint?.Dispose(); }
        return result;
    }

    private static string? ReadApplicationIcon(int pid)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            var executable = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(executable)) return null;
            using var icon = Icon.ExtractAssociatedIcon(executable);
            using var bitmap = icon?.ToBitmap();
            if (bitmap is null) return null;
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            return $"data:image/png;base64,{Convert.ToBase64String(stream.ToArray())}";
        }
        catch { return null; }
    }

    private bool TryEndpoint(string id, out MMDevice endpoint)
    {
        endpoint = null!;
        try
        {
            endpoint = _enumerator.EnumerateAudioEndPoints(DataFlow.All, DeviceState.Active).FirstOrDefault(x => x.ID.Equals(id, StringComparison.OrdinalIgnoreCase))!;
            return endpoint is not null;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Unable to resolve audio endpoint {EndpointId}.", id);
            return false;
        }
    }
    private bool TrySession(string id, out AudioSessionControl session)
    {
        session = null!;
        var pid = id.Equals(ActiveApplicationId, StringComparison.OrdinalIgnoreCase)
            ? GetFullscreenProcessId()
            : id.StartsWith("app:", StringComparison.OrdinalIgnoreCase) && int.TryParse(id[4..], out var parsedPid) ? parsedPid : 0;
        if (pid == 0) return false;
        return TrySession(pid, out session);
    }

    private bool TrySession(int pid, out AudioSessionControl session)
    {
        session = null!;
        try
        {
            using var endpoint = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = endpoint.AudioSessionManager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
                if (sessions[i].GetProcessID == pid) { session = sessions[i]; return true; }
            return false;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Unable to resolve audio session for process {ProcessId}.", pid);
            return false;
        }
    }

    private AudioTargetInfo GetActiveApplicationTarget()
    {
        try
        {
            var pid = GetFullscreenProcessId();
            if (pid == 0 || !TrySession(pid, out var session))
                return new AudioTargetInfo(ActiveApplicationId, "Current full-screen application", TargetType.ActiveApplication, 0, false, false);

            using (session)
            {
                try
                {
                    var name = Process.GetProcessById(pid).ProcessName;
                    return new AudioTargetInfo(ActiveApplicationId, name, TargetType.ActiveApplication, session.SimpleAudioVolume.Volume, session.SimpleAudioVolume.Mute, true, name, ReadApplicationIcon(pid));
                }
                catch { return new AudioTargetInfo(ActiveApplicationId, "Current full-screen application", TargetType.ActiveApplication, 0, false, false); }
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Unable to read the active application audio target.");
            return new AudioTargetInfo(ActiveApplicationId, "Current full-screen application", TargetType.ActiveApplication, 0, false, false);
        }
    }

    private static int GetFullscreenProcessId()
    {
        var window = GetForegroundWindow();
        if (window == nint.Zero || !IsFullscreen(window)) return 0;
        _ = GetWindowThreadProcessId(window, out var processId);
        return (int)processId;
    }

    private static bool IsFullscreen(nint window)
    {
        if (!GetWindowRect(window, out var windowRect)) return false;
        var monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
        if (monitor == nint.Zero) return false;
        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfo(monitor, ref monitorInfo) && windowRect.Left == monitorInfo.Monitor.Left && windowRect.Top == monitorInfo.Monitor.Top && windowRect.Right == monitorInfo.Monitor.Right && windowRect.Bottom == monitorInfo.Monitor.Bottom;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out WindowRect rect);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo { public int Size; public WindowRect Monitor; public WindowRect Work; public uint Flags; }

    private void Publish(string id, float volume, bool muted) => Changed?.Invoke(this, new VolumeChange(id, volume, muted));
    public void Dispose() { foreach (var pair in _sessionSubscriptions.Values) { pair.Session.UnRegisterEventClient(pair.Handler); pair.Session.Dispose(); } _sessionSubscriptions.Clear(); _enumerator.Dispose(); }
    private sealed class SessionEvents(int pid, WindowsAudioEngine owner) : IAudioSessionEventsHandler
    {
        public void OnVolumeChanged(float volume, bool isMuted) => owner.Publish($"app:{pid}", volume, isMuted);
        public void OnChannelVolumeChanged(uint channelCount, nint newVolumes, uint channelIndex) { }
        public void OnDisplayNameChanged(string displayName) { }
        public void OnGroupingParamChanged(ref Guid groupingId) { }
        public void OnIconPathChanged(string iconPath) { }
        public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason) { }
        public void OnStateChanged(AudioSessionState state) { }
    }
    private sealed class EndpointNotifications(WindowsAudioEngine owner) : IMMNotificationClient { public void OnDeviceStateChanged(string deviceId, DeviceState newState) => owner.Changed?.Invoke(owner, new("system", 0, false)); public void OnDeviceAdded(string pwstrDeviceId) { } public void OnDeviceRemoved(string deviceId) { } public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { } public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { } }
}
