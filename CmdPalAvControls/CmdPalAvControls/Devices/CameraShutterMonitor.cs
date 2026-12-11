using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace CmdPalAvControls;

internal static partial class WindowsInterop
{
    internal sealed class CameraShutterMonitor : IDisposable
    {
        private readonly DeviceChangeQueue _queue;
        private readonly Action<string>? _trace;
        private readonly PowerCallback _powerCallback;
        private readonly nint _powerRegistration;
        private ShutterSubscription? _subscription;
        private string? _path;
        private long _retryAt;
        private int _suspended;

        internal CameraShutterMonitor(DeviceChangeQueue queue, Action<string>? trace)
        {
            _queue = queue;
            _trace = trace;
            _powerCallback = OnPower;
            var parameters = new PowerParameters { Callback = Marshal.GetFunctionPointerForDelegate(_powerCallback) };
            _ = PowerRegisterSuspendResumeNotification(2, in parameters, out _powerRegistration);
        }

        internal bool IsListening => Volatile.Read(ref _subscription)?.IsListening == true;

        internal void Bind(string? path)
        {
            if (!string.Equals(_path, path, StringComparison.OrdinalIgnoreCase))
            {
                Reset();
                _path = path;
            }

            var current = Volatile.Read(ref _subscription);
            if (current?.IsListening == true || current?.RemovalPending == true ||
                path == null || Volatile.Read(ref _suspended) != 0 || Environment.TickCount64 < _retryAt)
            {
                return;
            }

            Interlocked.Exchange(ref _subscription, null)?.Dispose();
            _retryAt = Environment.TickCount64 + 5000;
            var replacement = ShutterSubscription.TryOpen(path,
                () => _queue.Signal(DeviceChange.ShutterEvent),
                () => _queue.Signal(DeviceChange.CameraInventory));
            Volatile.Write(ref _subscription, replacement);
            if (Volatile.Read(ref _suspended) != 0)
            {
                replacement?.CloseDevice();
            }

            if (replacement?.IsListening == true)
            {
                _trace?.Invoke("Camera shutter event subscription active");
                _queue.Signal(DeviceChange.ShutterFallback);
            }
        }

        internal void IgnoreReadSignals() => Volatile.Read(ref _subscription)?.IgnoreReadSignals();

        internal bool? ReadColor(string path)
        {
            var subscription = Volatile.Read(ref _subscription);
            return subscription != null && string.Equals(_path, path, StringComparison.OrdinalIgnoreCase) &&
                subscription.TryRead(out var flag) ? flag : ReadCamera(path, out _);
        }

        internal void Resume()
        {
            Volatile.Write(ref _suspended, 0);
            Reset();
        }

        private void Reset()
        {
            Interlocked.Exchange(ref _subscription, null)?.Dispose();
            _retryAt = 0;
        }

        private uint OnPower(nint context, uint kind, nint setting)
        {
            if (kind == 4) // PBT_APMSUSPEND
            {
                Volatile.Write(ref _suspended, 1);
                Volatile.Read(ref _subscription)?.CloseDevice();
            }
            else if (kind == 18 || (kind == 7 && Volatile.Read(ref _suspended) != 0))
            {
                Volatile.Write(ref _suspended, 0);
                _queue.Signal(DeviceChange.Resume | DeviceChange.CameraInventory);
            }

            return 0;
        }

        public void Dispose()
        {
            if (_powerRegistration != 0)
            {
                _ = PowerUnregisterSuspendResumeNotification(_powerRegistration);
            }

            Reset();
            GC.KeepAlive(_powerCallback);
        }
    }

    private sealed class ShutterSubscription : IDisposable
    {
        private readonly AutoResetEvent _signal = new(false);
        private readonly PnpCallback _pnpCallback;
        private readonly Action _changed;
        private readonly Action _removed;
        private SafeFileHandle? _device;
        private RegisteredWaitHandle? _wait;
        private nint _registration;
        private long _ignoreUntil;
        private int _removalPending;

        private ShutterSubscription(SafeFileHandle device, Action changed, Action removed)
        {
            _device = device;
            _changed = changed;
            _removed = removed;
            _pnpCallback = OnPnp;
        }

        internal bool IsListening => Volatile.Read(ref _device) is { IsClosed: false } && _wait != null;
        internal bool RemovalPending => Volatile.Read(ref _removalPending) != 0;

        internal static ShutterSubscription? TryOpen(string path, Action changed, Action removed)
        {
            var device = CreateFileW(path, GenericRead, ShareReadWrite, 0, OpenExisting, 0, 0);
            if (device.IsInvalid)
            {
                device.Dispose();
                return null;
            }

            var subscription = new ShutterSubscription(device, changed, removed);
            try
            {
                if (subscription.Register(device))
                {
                    return subscription;
                }
            }
            catch (ObjectDisposedException)
            {
                // Windows removed the interface while registration was in progress.
            }

            subscription.Dispose();
            return null;
        }

        private unsafe bool Register(SafeFileHandle device)
        {
            var filter = new NotifyFilter { Size = 416, Type = 1, Target = device.DangerousGetHandle() };
            if (CM_Register_Notification(in filter, 0, Marshal.GetFunctionPointerForDelegate(_pnpCallback), out _registration) != 0)
            {
                // Without query-remove notifications a persistent handle can block Windows Disable.
                return false;
            }

            var request = new CameraProperty { Set = CameraControlSet, Id = 8, Flags = 1 };
            var data = new KsEventData { Kind = 1, Handle = _signal.SafeWaitHandle.DangerousGetHandle() };
            if (!DeviceIoControl(device, 0x002F0007, &request, 24, &data, sizeof(KsEventData), out _, 0))
            {
                return false;
            }

            _wait = ThreadPool.RegisterWaitForSingleObject(_signal, (_, _) =>
            {
                if (IsListening && Environment.TickCount64 >= Volatile.Read(ref _ignoreUntil))
                {
                    _changed();
                }
            }, null, Timeout.Infinite, executeOnlyOnce: false);
            return true;
        }

        internal bool TryRead(out bool? flag)
        {
            if (Volatile.Read(ref _device) is { } device)
            {
                try
                {
                    flag = ReadCamera(device, out var error);
                    if (error == 0)
                    {
                        return true;
                    }

                    // A stale registered handle must not block a fresh fallback read.
                    CloseDevice();
                }
                catch (ObjectDisposedException)
                {
                    // The query-remove callback can close the handle before the read starts.
                }
            }

            flag = null;
            return false;
        }

        // Some drivers echo a shutter notification in response to a property read.
        internal void IgnoreReadSignals() => Volatile.Write(ref _ignoreUntil, Environment.TickCount64 + 100);

        internal void CloseDevice() => Interlocked.Exchange(ref _device, null)?.Dispose();

        private uint OnPnp(nint registration, nint context, uint action, nint eventData, uint eventDataSize)
        {
            if (action is 2 or 4) // Query remove or remove pending.
            {
                Volatile.Write(ref _removalPending, 1);
                CloseDevice();
            }
            else if (action is 3 or 5) // Query remove failed or removal complete.
            {
                CloseDevice();
                Volatile.Write(ref _removalPending, 0);
                _removed();
            }

            return 0;
        }

        public void Dispose()
        {
            CloseDevice();
            if (_registration != 0)
            {
                _ = CM_Unregister_Notification(_registration);
            }

            _wait?.Unregister(null);
            _signal.Dispose();
            GC.KeepAlive(_pnpCallback);
        }
    }

    // CM_NOTIFY_FILTER includes a 200-character WCHAR device-instance union member.
    [StructLayout(LayoutKind.Explicit, Size = 416)]
    private struct NotifyFilter
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(8)] public uint Type;
        [FieldOffset(16)] public nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KsEventData
    {
        public uint Kind;
        public nint Handle;
        public nuint Reserved1;
        public nuint Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerParameters
    {
        public nint Callback;
        public nint Context;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint PnpCallback(nint registration, nint context, uint action, nint eventData, uint eventDataSize);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint PowerCallback(nint context, uint kind, nint setting);

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Register_Notification(in NotifyFilter filter, nint context, nint callback, out nint registration);

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Unregister_Notification(nint registration);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerRegisterSuspendResumeNotification(uint flags, in PowerParameters parameters, out nint registration);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerUnregisterSuspendResumeNotification(nint registration);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryUnbiasedInterruptTime(out ulong ticks);

    [LibraryImport("kernel32.dll")]
    private static partial ulong GetTickCount64();

    // Windows supplies separate clocks that include and exclude time spent suspended.
    internal static long SleepTimeMilliseconds() => QueryUnbiasedInterruptTime(out ulong ticks)
        ? (long)GetTickCount64() - (long)(ticks / TimeSpan.TicksPerMillisecond) : 0;
}
