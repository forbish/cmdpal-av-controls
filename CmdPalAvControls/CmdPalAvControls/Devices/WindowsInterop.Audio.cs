using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace CmdPalAvControls;

internal static partial class WindowsInterop
{
    private const uint InProcessServer = 1;
    private const int ChangedApartment = unchecked((int)0x80010106);

    private static readonly Guid AudioDeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

    internal static (bool? Muted, int? Percent) ReadAudio(string endpointId, bool includeVolume) =>
        WithEndpoint<(bool?, int?)>(endpointId, volume =>
        {
            bool? muted = volume.GetMute(out int mute) >= 0 ? mute != 0 : null;
            int? percent = includeVolume && volume.GetMasterVolumeLevelScalar(out float level) >= 0 &&
                float.IsFinite(level) && level is >= 0 and <= 1 ? (int)Math.Round(level * 100) : null;
            return (muted, percent);
        }) ?? default;

    internal static bool SetMute(string endpointId, bool mute) =>
        WithEndpoint(endpointId, volume => volume.SetMute(mute ? 1 : 0, 0) >= 0) == true;

    internal static bool StepVolume(string endpointId, int points) =>
        WithEndpoint(endpointId, volume => volume.GetMasterVolumeLevelScalar(out float level) >= 0 &&
            float.IsFinite(level) && level is >= 0 and <= 1 &&
            volume.SetMasterVolumeLevelScalar(Math.Clamp(level + (points / 100f), 0f, 1f), 0) >= 0) == true;

    private static T? WithEndpoint<T>(string endpointId, Func<IEndpointVolume, T> action) where T : struct
        => WithCom(() => WithInitializedEndpoint(endpointId, action));

    internal enum EndpointRole { Multimedia = 1, Communications = 2 }

    // shortcut: Windows has no public default-endpoint setter. Use the compatibility interface until one is available.
    internal static unsafe bool SetDefaultAudio(string endpointId, EndpointRole role) => WithCom<bool>(() =>
    {
        Guid policyClass = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
        Guid policyInterface = typeof(IAudioPolicy).GUID;
        if (CoCreateInstance(in policyClass, 0, InProcessServer, in policyInterface, out var pointer) < 0)
        {
            return false;
        }

        IAudioPolicy? policy = null;
        try
        {
            policy = UniqueComInterfaceMarshaller<IAudioPolicy>.ConvertToManaged((void*)pointer);
            return policy?.SetDefaultEndpoint(endpointId, (int)role) >= 0;
        }
        finally
        {
            Release(policy);
            Marshal.Release(pointer);
        }
    }) == true;

    private static T? WithCom<T>(Func<T?> action) where T : struct
    {
        int initialized = CoInitializeEx(0, 0); // COINIT_MULTITHREADED
        if (initialized < 0 && initialized != ChangedApartment)
        {
            return null;
        }

        try
        {
            return action();
        }
        finally
        {
            if (initialized >= 0)
            {
                CoUninitialize();
            }
        }
    }

    private static T? WithInitializedEndpoint<T>(string endpointId, Func<IEndpointVolume, T> action) where T : struct
    {
        var volume = OpenInitializedEndpoint(endpointId);
        try
        {
            return volume == null ? null : action(volume);
        }
        finally
        {
            Release(volume);
        }
    }

    private static unsafe IEndpointVolume? OpenInitializedEndpoint(string endpointId)
    {
        Guid enumeratorInterface = typeof(IDeviceEnumerator).GUID;
        if (CoCreateInstance(in AudioDeviceEnumeratorClass, 0, InProcessServer, in enumeratorInterface, out var pointer) < 0)
        {
            return null;
        }

        IDeviceEnumerator? enumerator = null;
        IDevice? device = null;
        try
        {
            enumerator = UniqueComInterfaceMarshaller<IDeviceEnumerator>.ConvertToManaged((void*)pointer);
            if (enumerator == null || enumerator.GetDevice(endpointId, out device) < 0 || device == null)
            {
                return null;
            }

            var volumeId = typeof(IEndpointVolume).GUID;
            if (device.Activate(in volumeId, InProcessServer, 0, out var volume) >= 0)
            {
                return volume;
            }

            Release(volume);
            return null;
        }
        finally
        {
            Release(device);
            Release(enumerator);
            Marshal.Release(pointer);
        }
    }

    private static void Release(object? wrapper)
    {
        if (wrapper is ComObject value)
        {
            value.FinalRelease();
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid classId, nint outer, uint context, in Guid interfaceId, out nint instance);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint apartment);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    internal partial interface IDeviceEnumerator
    {
        // Unused methods retain the native vtable positions.
        [PreserveSig] int EnumAudioEndpoints();
        [PreserveSig] int GetDefaultAudioEndpoint();
        [PreserveSig] int GetDevice(string id, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IDevice>))] out IDevice? result);
    }

    [GeneratedComInterface]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    internal partial interface IDevice
    {
        [PreserveSig] int Activate(in Guid id, uint context, nint parameters, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IEndpointVolume>))] out IEndpointVolume? result);
    }

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    internal partial interface IAudioPolicy
    {
        // Only SetDefaultEndpoint is called. These placeholders preserve its COM slot.
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint(string id, int role);
    }

    [GeneratedComInterface]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    internal partial interface IEndpointVolume
    {
        // Unused methods retain their native vtable positions.
        [PreserveSig] int RegisterControlChangeNotify(
            [MarshalUsing(typeof(ComInterfaceMarshaller<IAudioVolumeCallback>))] IAudioVolumeCallback callback);
        [PreserveSig] int UnregisterControlChangeNotify(
            [MarshalUsing(typeof(ComInterfaceMarshaller<IAudioVolumeCallback>))] IAudioVolumeCallback callback);
        [PreserveSig] int GetChannelCount();
        [PreserveSig] int SetMasterVolumeLevel();
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, nint eventContext);
        [PreserveSig] int GetMasterVolumeLevel();
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel();
        [PreserveSig] int SetChannelVolumeLevelScalar();
        [PreserveSig] int GetChannelVolumeLevel();
        [PreserveSig] int GetChannelVolumeLevelScalar();
        [PreserveSig] int SetMute(int mute, nint eventContext);
        [PreserveSig] int GetMute(out int mute);
    }
}
