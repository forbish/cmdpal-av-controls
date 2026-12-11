using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;

namespace CmdPalAvControls;

internal static partial class WindowsInterop
{
    internal sealed partial class CameraActivityMonitor : IDisposable
    {
        private readonly ActivityCallback _callback;
        private IActivityMonitor? _monitor;

        private CameraActivityMonitor(Action? changed) => _callback = new(changed);

        internal static CameraActivityMonitor? Start(Action? changed = null)
        {
            var instance = new CameraActivityMonitor(changed);
            try
            {
                return WithCom<bool>(instance.StartMonitor) == true ? instance : null;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or COMException)
            {
                return null;
            }
        }

        private bool? StartMonitor()
        {
            if (MFStartup(0x00020070, 1) < 0) // MF_VERSION, MFSTARTUP_LITE
            {
                return false;
            }

            IActivityMonitor? monitor = null;
            try
            {
                if (MFCreateSensorActivityMonitor(_callback, out monitor) >= 0 && monitor != null &&
                    monitor.Start() >= 0)
                {
                    _monitor = monitor;
                    return true;
                }

                return false;
            }
            finally
            {
                if (_monitor == null)
                {
                    ReleaseMonitor(monitor);
                }
            }
        }

        public void Dispose()
        {
            var monitor = Interlocked.Exchange(ref _monitor, null);
            if (monitor == null)
            {
                return;
            }

            try
            {
                _ = WithCom<bool>(() =>
                {
                    try
                    {
                        _ = monitor.Stop();
                    }
                    finally
                    {
                        ReleaseMonitor(monitor);
                    }

                    return true;
                });
            }
            catch (ExternalException ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        internal bool? IsStreaming(string? interfaceId) => _callback.IsStreaming(interfaceId);

        private static void ReleaseMonitor(IActivityMonitor? monitor)
        {
            try
            {
                Release(monitor);
            }
            finally
            {
                _ = MFShutdown();
            }
        }

        [LibraryImport("mfplat.dll")]
        private static partial int MFStartup(uint version, uint flags);

        [LibraryImport("mfplat.dll")]
        private static partial int MFShutdown();

        [LibraryImport("mfsensorgroup.dll")]
        private static partial int MFCreateSensorActivityMonitor(
            [MarshalUsing(typeof(ComInterfaceMarshaller<IActivityCallback>))] IActivityCallback callback,
            [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IActivityMonitor>))] out IActivityMonitor? monitor);
    }

    [GeneratedComClass]
    internal sealed partial class ActivityCallback(Action? changed = null) : IActivityCallback
    {
        private sealed record Snapshot(Dictionary<string, bool?> Activities, bool Complete);

        private Snapshot? _snapshot;

        internal bool? IsStreaming(string? interfaceId)
        {
            var snapshot = Volatile.Read(ref _snapshot);
            if (snapshot == null || interfaceId == null)
            {
                return null;
            }

            return snapshot.Activities.TryGetValue(NormalizeLink(interfaceId), out var active) ? active
                : snapshot.Complete ? false : null;
        }

        public unsafe int OnActivitiesReport(nint reportPointer)
        {
            var report = UniqueComInterfaceMarshaller<IActivities>.ConvertToManaged((void*)reportPointer);
            try
            {
                ReadReport(report);
                return 0;
            }
            finally
            {
                Release(report);
            }
        }

        internal unsafe void ReadReport(IActivities? report)
        {
            if (report == null || report.GetCount(out uint count) < 0)
            {
                SetSnapshot(null);
                return;
            }

            var activities = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
            bool complete = true;
            char* link = stackalloc char[1024];
            for (uint index = 0; index < count; index++)
            {
                int result = report.GetActivityReport(index, out var sensor);
                try
                {
                    if (result < 0 || sensor == null ||
                        sensor.GetSymbolicLink(link, 1024, out uint length) < 0 || length is 0 or > 1024)
                    {
                        complete = false;
                        continue;
                    }

                    var id = NormalizeLink(new string(link, 0, (int)length).TrimEnd('\0'));
                    if (id.Length == 0)
                    {
                        complete = false;
                        continue;
                    }

                    activities[id] = ReadStreaming(sensor);
                }
                finally
                {
                    Release(sensor);
                }
            }

            SetSnapshot(new Snapshot(activities, complete));
        }

        private void SetSnapshot(Snapshot? update)
        {
            var previous = Interlocked.Exchange(ref _snapshot, update);
            if (changed == null || ReferenceEquals(previous, update))
            {
                return;
            }

            if (previous == null || update == null || previous.Complete != update.Complete ||
                previous.Activities.Count != update.Activities.Count)
            {
                changed();
                return;
            }

            foreach (var (id, active) in update.Activities)
            {
                if (!previous.Activities.TryGetValue(id, out var old) || old != active)
                {
                    changed();
                    break;
                }
            }
        }

        private static bool? ReadStreaming(ISensorActivity sensor)
        {
            if (sensor.GetProcessCount(out uint count) < 0)
            {
                return null;
            }

            bool? streaming = false;
            for (uint index = 0; index < count; index++)
            {
                int result = sensor.GetProcessActivity(index, out var process);
                try
                {
                    if (result < 0 || process == null || process.GetStreamingState(out int active) < 0)
                    {
                        streaming = null;
                    }
                    else if (active != 0)
                    {
                        return true;
                    }
                }
                finally
                {
                    Release(process);
                }
            }

            return streaming;
        }

        private static string NormalizeLink(string link) =>
            link.EndsWith(@"\global", StringComparison.OrdinalIgnoreCase) ? link[..^7] : link;
    }

    [GeneratedComInterface]
    [Guid("D0CEF145-B3F4-4340-A2E5-7A5080CA05CB")]
    internal partial interface IActivityMonitor
    {
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
    }

    [GeneratedComInterface]
    [Guid("DE5072EE-DBE3-46DC-8A87-B6F631194751")]
    internal partial interface IActivityCallback
    {
        [PreserveSig] int OnActivitiesReport(nint report);
    }

    [GeneratedComInterface]
    [Guid("683F7A5E-4A19-43CD-B1A9-DBF4AB3F7777")]
    internal partial interface IActivities
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetActivityReport(uint index,
            [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ISensorActivity>))] out ISensorActivity? report);
    }

    [GeneratedComInterface]
    [Guid("3E8C4BE1-A8C2-4528-90DE-2851BDE5FEAD")]
    internal unsafe partial interface ISensorActivity
    {
        [PreserveSig] int GetFriendlyName(); // Unused slot.
        [PreserveSig] int GetSymbolicLink(char* link, uint capacity, out uint length);
        [PreserveSig] int GetProcessCount(out uint count);
        [PreserveSig] int GetProcessActivity(uint index,
            [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ISensorProcess>))] out ISensorProcess? process);
    }

    [GeneratedComInterface]
    [Guid("39DC7F4A-B141-4719-813C-A7F46162A2B8")]
    internal partial interface ISensorProcess
    {
        [PreserveSig] int GetProcessId(); // Unused slot.
        [PreserveSig] int GetStreamingState(out int streaming);
    }
}
