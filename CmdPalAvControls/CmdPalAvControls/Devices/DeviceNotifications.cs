using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace CmdPalAvControls;

[Flags]
internal enum DeviceChange
{
    None = 0,
    Input = 1,
    Output = 2,
    Camera = 4,
    InputInventory = 8,
    OutputInventory = 16,
    CameraInventory = 32,
    CameraActivity = 64,
    ShutterFallback = 128,
    Appearance = 256,
    ShutterEvent = 512,
    Resume = 1024,
    All = Input | Output | Camera | InputInventory | OutputInventory | CameraInventory | CameraActivity | Appearance,
}

// Callbacks only flag work. One consumer owns the Windows readers and publishes snapshots.
internal sealed class DeviceChangeQueue : IDisposable
{
    private readonly SemaphoreSlim _ready = new(0, 1);
    private readonly Lock _gate = new();
    private DeviceChange _pending;
    private bool _disposed;

    internal void Signal(DeviceChange changes)
    {
        lock (_gate)
        {
            if (_disposed || changes == DeviceChange.None)
            {
                return;
            }

            bool wasEmpty = _pending == DeviceChange.None;
            _pending |= changes;
            if (wasEmpty)
            {
                _ready.Release();
            }
        }
    }

    internal async Task<DeviceChange> WaitAsync(int timeoutMs, CancellationToken token)
    {
        if (!await _ready.WaitAsync(timeoutMs, token).ConfigureAwait(false))
        {
            return DeviceChange.None;
        }

        lock (_gate)
        {
            var changes = _pending;
            _pending = DeviceChange.None;
            return changes;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _ready.Dispose();
        }
    }
}

internal sealed class DeviceNotifications : IDisposable
{
    private readonly DeviceChangeQueue _queue;
    private readonly bool _captureDefaultRegistered;
    private readonly bool _renderDefaultRegistered;
    private readonly Watcher? _capture;
    private readonly Watcher? _render;
    private readonly Watcher? _camera;
    private readonly Watcher? _cameraDevice;

    internal DeviceNotifications(DeviceChangeQueue queue)
    {
        _queue = queue;
        _captureDefaultRegistered = TryRegister(() => MediaDevice.DefaultAudioCaptureDeviceChanged += CaptureDefaultChanged);
        _renderDefaultRegistered = TryRegister(() => MediaDevice.DefaultAudioRenderDeviceChanged += RenderDefaultChanged);
        _capture = Watch(() => DeviceInformation.CreateWatcher(MediaDevice.GetAudioCaptureSelector()), DeviceChange.InputInventory);
        _render = Watch(() => DeviceInformation.CreateWatcher(MediaDevice.GetAudioRenderSelector()), DeviceChange.OutputInventory);
        _camera = Watch(() => DeviceInformation.CreateWatcher(DeviceClass.VideoCapture), DeviceChange.CameraInventory,
            "System.Devices.InterfaceEnabled");
        _cameraDevice = Watch(() => DeviceInformation.CreateWatcher(CameraDevices.CameraDeviceFilter,
            [CameraDevices.ProblemCodeProperty], DeviceInformationKind.Device), DeviceChange.CameraInventory,
            CameraDevices.ProblemCodeProperty);
    }

    internal DeviceChange UnwatchedChanges =>
        (IsWatching(_capture) && _captureDefaultRegistered ? DeviceChange.None : DeviceChange.InputInventory) |
        (IsWatching(_render) && _renderDefaultRegistered ? DeviceChange.None : DeviceChange.OutputInventory) |
        (IsWatching(_camera) && IsWatching(_cameraDevice) ? DeviceChange.None : DeviceChange.CameraInventory);

    private void CaptureDefaultChanged(object sender, DefaultAudioCaptureDeviceChangedEventArgs args) =>
        _queue.Signal(DeviceChange.Input);

    private void RenderDefaultChanged(object sender, DefaultAudioRenderDeviceChangedEventArgs args) =>
        _queue.Signal(DeviceChange.Output);

    private Watcher? Watch(Func<DeviceWatcher> create, DeviceChange change, string? relevantProperty = null)
    {
        Watcher? subscription = null;
        if (TryRegister(() =>
        {
            subscription = new Watcher(create(), () => _queue.Signal(change), relevantProperty);
            subscription.Start();
        }))
        {
            return subscription;
        }

        subscription?.Dispose();
        return null;
    }

    private static bool IsWatching(Watcher? watcher) => watcher?.IsRunning == true;

    private static bool TryRegister(Action registration)
    {
        try
        {
            registration();
            return true;
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or UnauthorizedAccessException)
        {
            Debug.WriteLine(ex);
            return false;
        }
    }

    public void Dispose()
    {
        if (_captureDefaultRegistered)
        {
            _ = TryRegister(() => MediaDevice.DefaultAudioCaptureDeviceChanged -= CaptureDefaultChanged);
        }

        if (_renderDefaultRegistered)
        {
            _ = TryRegister(() => MediaDevice.DefaultAudioRenderDeviceChanged -= RenderDefaultChanged);
        }

        _capture?.Dispose();
        _render?.Dispose();
        _camera?.Dispose();
        _cameraDevice?.Dispose();
    }

    private sealed class Watcher(DeviceWatcher deviceWatcher, Action changed, string? relevantProperty) : IDisposable
    {
        internal bool IsRunning => deviceWatcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted;

        internal void Start()
        {
            deviceWatcher.Added += Added;
            deviceWatcher.Updated += Updated;
            deviceWatcher.Removed += Removed;
            deviceWatcher.EnumerationCompleted += EnumerationCompleted;
            deviceWatcher.Start();
        }

        private void Added(DeviceWatcher sender, DeviceInformation info)
        {
            if (sender.Status == DeviceWatcherStatus.EnumerationCompleted)
            {
                changed();
            }
        }

        private void Updated(DeviceWatcher sender, DeviceInformationUpdate info)
        {
            if (relevantProperty == null || info.Properties.ContainsKey(relevantProperty))
            {
                changed();
            }
        }

        private void Removed(DeviceWatcher sender, DeviceInformationUpdate info) => changed();
        private void EnumerationCompleted(DeviceWatcher sender, object args) => changed();

        public void Dispose()
        {
            _ = TryRegister(() =>
            {
                deviceWatcher.Added -= Added;
                deviceWatcher.Updated -= Updated;
                deviceWatcher.Removed -= Removed;
                deviceWatcher.EnumerationCompleted -= EnumerationCompleted;
                if (IsRunning)
                {
                    deviceWatcher.Stop();
                }
            });
        }
    }
}
