using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace CmdPalAvControls;

internal static partial class WindowsInterop
{
    internal sealed class EndpointSubscription(Action changed) : IDisposable
    {
        private readonly AudioVolumeCallback _callback = new(changed);
        private IEndpointVolume? _volume;
        private string? _endpointId;

        internal bool NeedsRetry => _endpointId != null && _volume == null;

        internal bool Bind(string? endpointId, bool rebind = false)
        {
            if (!rebind && string.Equals(endpointId, _endpointId, StringComparison.OrdinalIgnoreCase) && !NeedsRetry)
            {
                return false;
            }

            Dispose();
            _endpointId = endpointId;
            if (endpointId == null)
            {
                return false;
            }

            try
            {
                return WithCom<bool>(() =>
                {
                    var volume = OpenInitializedEndpoint(endpointId);
                    try
                    {
                        if (volume == null || volume.RegisterControlChangeNotify(_callback) < 0)
                        {
                            return false;
                        }

                        _volume = volume;
                        return true;
                    }
                    finally
                    {
                        if (_volume == null)
                        {
                            Release(volume);
                        }
                    }
                }) == true;
            }
            catch (ExternalException ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return false;
            }
        }

        public void Dispose()
        {
            if (_volume is not { } volume)
            {
                return;
            }

            _volume = null;
            try
            {
                _ = WithCom<bool>(() =>
                {
                    try
                    {
                        return volume.UnregisterControlChangeNotify(_callback) >= 0;
                    }
                    finally
                    {
                        Release(volume);
                    }
                });
            }
            catch (ExternalException ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }
    }

    [GeneratedComClass]
    internal sealed partial class AudioVolumeCallback(Action changed) : IAudioVolumeCallback
    {
        public int OnNotify(nint notification)
        {
            changed();
            return 0;
        }
    }

    [GeneratedComInterface]
    [Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
    internal partial interface IAudioVolumeCallback
    {
        [PreserveSig] int OnNotify(nint notification);
    }
}
