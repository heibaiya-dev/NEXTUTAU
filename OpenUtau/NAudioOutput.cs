using System;
using System.Collections.Generic;
using Avalonia.Threading;
using NAudio.Wave;
#if WINDOWS
using System.Runtime.InteropServices;
using NAudio;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
#endif
using OpenUtau.Audio;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.App {
#if !WINDOWS
    public class NAudioOutput : DummyAudioOutput { }
#else
    public class NAudioOutput : IAudioOutput {
        const int Channels = 2;
        const int PlaybackLatencyMs = 50;

        private readonly object lockObj = new object();
        private IWavePlayer? player;
        private int deviceNumber;
        private MMDeviceEnumerator? mmEnumerator;
        private DefaultDeviceNotificationClient? notificationClient;

        public NAudioOutput() {
            if (Guid.TryParse(Preferences.Default.PlaybackDevice, out var guid)) {
                deviceNumber = ResolveDevice(guid, Preferences.Default.PlaybackDeviceNumber);
            }
        }

        // 设备事件来自系统线程，旧设备的延迟通知不能打断下一次播放。
        private void QueueDeviceStop(IWavePlayer source) {
            Dispatcher.UIThread.Post(() => {
                lock (lockObj) {
                    if (player != source || PlaybackManager.Inst.AudioOutput != this) {
                        return;
                    }
                }
                PlaybackManager.Inst.StopPlayback();
            });
        }

        private void OnPlaybackStopped(object? sender, StoppedEventArgs e) {
            if (e.Exception != null && sender is IWavePlayer source) {
                Log.Warning(e.Exception, "Audio device stopped unexpectedly.");
                QueueDeviceStop(source);
            }
        }

        public PlaybackState PlaybackState {
            get {
                lock (lockObj) {
                    return player?.PlaybackState ?? PlaybackState.Stopped;
                }
            }
        }

        public int DeviceNumber => deviceNumber;

        public long GetPosition() {
            lock (lockObj) {
                if (player is not IWavePosition position) {
                    return 0;
                }
                try {
                    return position.GetPosition() / Channels;
                } catch (Exception e) when (e is COMException or MmException) {
                    // 拔掉设备后，位置轮询可能先于系统的设备变更通知到达。
                    Log.Warning(e, "Audio device lost while reading playback position.");
                    QueueDeviceStop(player);
                    return 0;
                }
            }
        }

        public void Init(ISampleProvider sampleProvider) {
            lock (lockObj) {
                ReleasePlayer();
                // 偏好只决定下一个会话的后端。暂停、停止和释放始终操作实际创建的设备。
                IWavePlayer output = Preferences.Default.UseSystemDefaultAudioDevice
                    ? new WasapiOut(AudioClientShareMode.Shared, PlaybackLatencyMs)
                    : new WaveOutEvent {
                        DeviceNumber = deviceNumber,
                        DesiredLatency = PlaybackLatencyMs,
                        NumberOfBuffers = 2,
                    };
                player = output;
                try {
                    output.Init(sampleProvider);
                    output.PlaybackStopped += OnPlaybackStopped;
                    if (output is WasapiOut) {
                        mmEnumerator ??= new MMDeviceEnumerator();
                        var callback = new DefaultDeviceNotificationClient(() => QueueDeviceStop(output));
                        mmEnumerator.RegisterEndpointNotificationCallback(callback);
                        notificationClient = callback;
                    }
                } catch {
                    ReleasePlayer();
                    throw;
                }
            }
        }

        public void Pause() {
            lock (lockObj) {
                player?.Pause();
            }
        }

        public void Play() {
            lock (lockObj) {
                player?.Play();
            }
        }

        public void Stop() {
            lock (lockObj) {
                ReleasePlayer();
            }
        }

        public void Dispose() {
            lock (lockObj) {
                ReleasePlayer();
                mmEnumerator?.Dispose();
                mmEnumerator = null;
            }
        }

        private void ReleasePlayer() {
            var output = player;
            if (output == null) {
                return;
            }
            player = null;
            output.PlaybackStopped -= OnPlaybackStopped;
            try {
                if (notificationClient != null && mmEnumerator != null) {
                    mmEnumerator.UnregisterEndpointNotificationCallback(notificationClient);
                }
            } finally {
                notificationClient = null;
                output.Dispose();
            }
        }

        public void SelectDevice(Guid guid, int deviceNumber) {
            if (Preferences.Default.UseSystemDefaultAudioDevice) {
                return;
            }
            this.deviceNumber = ResolveDevice(guid, deviceNumber);
            Preferences.Default.PlaybackDevice = guid.ToString();
            Preferences.Default.PlaybackDeviceNumber = this.deviceNumber;
            Preferences.Save();
        }

        private static int ResolveDevice(Guid guid, int index) {
            // 同型号设备可能共享标识；编号无效或变更时才重新查找。
            int count = WaveOut.DeviceCount;
            if ((uint)index < (uint)count && GetCapabilities(index)?.ProductGuid == guid) {
                return index;
            }
            for (int i = 0; i < count; ++i) {
                if (GetCapabilities(i)?.ProductGuid == guid) {
                    return i;
                }
            }
            return 0;
        }

        private static WaveOutCapabilities? GetCapabilities(int index) {
            try {
                return WaveOut.GetCapabilities(index);
            } catch (MmException e) {
                Log.Warning(e, "Audio device {Index} disappeared during enumeration.", index);
                return null;
            }
        }

        public List<AudioOutputDevice> GetOutputDevices() {
            // 设置页在打开时只读取一次列表，关闭“跟随系统”后无需重开设置。
            var outDevices = new List<AudioOutputDevice>();
            int count = WaveOut.DeviceCount;
            for (int i = 0; i < count; ++i) {
                if (GetCapabilities(i) is not { } capability) {
                    continue;
                }
                outDevices.Add(new AudioOutputDevice {
                    api = "WaveOut",
                    name = capability.ProductName,
                    deviceNumber = i,
                    guid = capability.ProductGuid,
                });
            }
            return outDevices;
        }

        // Implements IMMNotificationClient; only acts on default render device changes.
        private class DefaultDeviceNotificationClient : IMMNotificationClient {
            private readonly Action onDefaultRenderDeviceChanged;

            public DefaultDeviceNotificationClient(Action onDefaultRenderDeviceChanged) {
                this.onDefaultRenderDeviceChanged = onDefaultRenderDeviceChanged;
            }

            public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) {
                if (flow == DataFlow.Render && role == Role.Multimedia) {
                    onDefaultRenderDeviceChanged();
                }
            }

            public void OnDeviceAdded(string pwstrDeviceId) { }
            public void OnDeviceRemoved(string deviceId) { }
            public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
            public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
        }
    }
#endif
}
