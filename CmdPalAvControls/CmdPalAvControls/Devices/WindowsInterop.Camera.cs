using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CmdPalAvControls;

internal static partial class WindowsInterop
{
    private const uint IoctlKsProperty = 0x002F0003;
    private const uint GenericRead = 0x80000000;
    private const uint OpenExisting = 3;
    private const uint ShareReadWrite = 3;

    private static readonly Guid CameraControlSet = new("C6E13370-30AC-11D0-A18C-00A0C9118956");

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct CameraProperty
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
        public int Value;
    }

    internal static bool? IsDeviceDisabled(string instanceId) =>
        CM_Locate_DevNodeW(out uint node, instanceId, 0) == 0 &&
        CM_Get_DevNode_Status(out _, out uint problem, node, 0) == 0 ? problem == 22 : null; // CM_PROB_DISABLED

    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Locate_DevNodeW(out uint node, string instanceId, uint flags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Get_Parent(out uint parent, uint node, uint flags);

    internal static bool HaveSameDeviceParent(string? first, string? second) =>
        first != null && second != null &&
        CM_Locate_DevNodeW(out uint firstNode, first, 0) == 0 &&
        CM_Locate_DevNodeW(out uint secondNode, second, 0) == 0 &&
        CM_Get_Parent(out uint firstParent, firstNode, 0) == 0 &&
        CM_Get_Parent(out uint secondParent, secondNode, 0) == 0 &&
        firstParent == secondParent;

    internal static bool? ReadCamera(string devicePath, out int error)
    {
        using var device = CreateFileW(devicePath, GenericRead, ShareReadWrite, 0, OpenExisting, 0, 0);
        if (device.IsInvalid)
        {
            error = Marshal.GetLastPInvokeError();
            return null;
        }

        return ReadCamera(device, out error);
    }

    private static unsafe bool? ReadCamera(SafeFileHandle device, out int error)
    {
        var property = new CameraProperty
        {
            Set = CameraControlSet,
            Id = 8, // KSPROPERTY_CAMERACONTROL_PRIVACY
            Flags = 1, // KSPROPERTY_TYPE_GET
        };
        CameraProperty result = default;
        var success = DeviceIoControl(device, IoctlKsProperty, &property, 24, &result, sizeof(CameraProperty), out var returned, 0);
        error = success ? 0 : Marshal.GetLastPInvokeError();
        return success && returned >= 28 ? result.Value switch { 0 => false, 1 => true, _ => null } : null;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(SafeFileHandle file, uint code, void* input, uint inputSize, void* output, int outputSize, out uint returned, nint overlapped);
}
