using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace STWin.Windows;

internal sealed class RdpAudio : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, Endpoint> endpoints = new();
    private readonly DeviceNotifications notifications;
    private MMDeviceEnumerator? enumerator;
    private int muted;
    private bool disposed;

    public event Action<Exception>? Failed;

    public RdpAudio() => notifications = new(this);

    // Core Audio session notifications require registration from an MTA thread.
    private void Run(Action action) => Task.Run(() =>
    {
        lock (gate) action();
    }).GetAwaiter().GetResult();

    public void SetMuted(bool enabled) => Run(() =>
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var previous = Volatile.Read(ref muted);
        Volatile.Write(ref muted, enabled ? 1 : 0);
        try
        {
            if (enumerator is null)
            {
                var devices = new MMDeviceEnumerator();
                try { Marshal.ThrowExceptionForHR(devices.RegisterEndpointNotificationCallback(notifications)); }
                catch { devices.Dispose(); throw; }
                enumerator = devices;
            }
            RefreshEndpoints();
            foreach (var endpoint in endpoints.Values) endpoint.Apply();
        }
        catch (Exception failure)
        {
            Volatile.Write(ref muted, previous);
            var errors = new List<Exception> { failure };
            foreach (var endpoint in endpoints.Values)
                try { endpoint.Apply(); }
                catch (Exception restoreError) { errors.Add(restoreError); }
            if (errors.Count > 1) throw new AggregateException("设置桌面声音失败，恢复之前的静音状态也失败。", errors);
            throw;
        }
    });

    private void RefreshEndpoints()
    {
        var active = new HashSet<string>();
        foreach (var device in enumerator!.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            var id = device.ID;
            active.Add(id);
            if (endpoints.ContainsKey(id)) { device.Dispose(); continue; }
            var endpoint = new Endpoint(this, device);
            try { endpoint.Initialize(); endpoints.Add(id, endpoint); }
            catch { endpoint.Dispose(); throw; }
        }
        foreach (var id in endpoints.Keys.Where(id => !active.Contains(id)).ToArray())
        {
            var endpoint = endpoints[id];
            endpoints.Remove(id);
            endpoint.Dispose();
        }
    }

    private void DevicesChanged(string? changedDevice = null) => ThreadPool.QueueUserWorkItem(_ =>
    {
        try
        {
            lock (gate)
            {
                if (disposed) return;
                // A removed device can return with the same ID before this callback runs.
                if (changedDevice is not null && endpoints.Remove(changedDevice, out var endpoint)) endpoint.Dispose();
                RefreshEndpoints();
            }
        }
        catch (Exception ex) { ReportFailure(ex); }
    });

    private void Apply(SimpleAudioVolume volume)
    {
        // New-session callbacks can race a mute toggle on the UI thread.
        int value;
        do
        {
            value = Volatile.Read(ref muted);
            volume.Mute = value != 0;
        }
        while (value != Volatile.Read(ref muted));
    }

    private void ReportFailure(Exception error) => Failed?.Invoke(new InvalidOperationException("设置桌面声音失败。", error));

    public void Dispose() => Run(() =>
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (enumerator is not null)
                Marshal.ThrowExceptionForHR(enumerator.UnregisterEndpointNotificationCallback(notifications));
        }
        finally
        {
            try
            {
                foreach (var endpoint in endpoints.Values) endpoint.Dispose();
            }
            finally { endpoints.Clear(); enumerator?.Dispose(); enumerator = null; }
        }
    });

    private sealed class Endpoint(RdpAudio owner, MMDevice device) : IDisposable
    {
        private readonly ConcurrentDictionary<string, AudioSessionControl> sessions = new();
        private AudioSessionManager? manager;
        private int disposed;

        public void Initialize()
        {
            manager = device.AudioSessionManager;
            manager.OnSessionCreated += SessionCreated;
            // Seed the process's default session before RDP opens its first stream.
            owner.Apply(manager.SimpleAudioVolume);
            var existing = manager.Sessions;
            var count = existing.Count; // GetCount enables new-session notifications.
            for (var index = 0; index < count; index++) Track(existing[index]);
        }

        private void Track(AudioSessionControl session)
        {
            if (Volatile.Read(ref disposed) != 0 || session.State == AudioSessionState.AudioSessionStateExpired ||
                session.GetProcessID != (uint)Environment.ProcessId)
            {
                session.Dispose();
                return;
            }
            if (!sessions.TryAdd(session.GetSessionInstanceIdentifier, session))
            {
                session.Dispose();
                return;
            }
            owner.Apply(session.SimpleAudioVolume);
        }

        private void SessionCreated(object sender, IAudioSessionControl session)
        {
            try { Track(new AudioSessionControl(session)); }
            catch (Exception ex) { owner.ReportFailure(ex); }
        }

        public void Apply()
        {
            owner.Apply(manager!.SimpleAudioVolume);
            foreach (var (id, session) in sessions)
            {
                if (session.State == AudioSessionState.AudioSessionStateExpired)
                {
                    if (sessions.TryRemove(id, out var expired)) expired.Dispose();
                }
                else owner.Apply(session.SimpleAudioVolume);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            if (manager is not null) manager.OnSessionCreated -= SessionCreated;
            try { device.Dispose(); }
            finally
            {
                foreach (var session in sessions.Values) session.Dispose();
                sessions.Clear();
            }
        }
    }

    private sealed class DeviceNotifications(RdpAudio owner) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => owner.DevicesChanged(deviceId);
        public void OnDeviceAdded(string deviceId) => owner.DevicesChanged(deviceId);
        public void OnDeviceRemoved(string deviceId) => owner.DevicesChanged(deviceId);
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render) owner.DevicesChanged();
        }
        public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }
    }
}
