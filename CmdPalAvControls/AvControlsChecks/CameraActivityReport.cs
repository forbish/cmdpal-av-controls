using System;
using CmdPalAvControls;

internal sealed class CameraActivityReport(params string?[] links) : WindowsInterop.IActivities
{
    public int GetCount(out uint count)
    {
        count = (uint)links.Length;
        return 0;
    }

    public int GetActivityReport(uint index, out WindowsInterop.ISensorActivity? report)
    {
        report = links[index] is { } link ? new Sensor(link) : null;
        return report == null ? -1 : 0;
    }

    private sealed class Sensor(string link) : WindowsInterop.ISensorActivity
    {
        public int GetFriendlyName() => throw new NotSupportedException();

        public unsafe int GetSymbolicLink(char* destination, uint capacity, out uint length)
        {
            length = (uint)link.Length;
            if (length > capacity)
            {
                return -1;
            }

            link.AsSpan().CopyTo(new Span<char>(destination, (int)capacity));
            return 0;
        }

        public int GetProcessCount(out uint count)
        {
            count = 1;
            return 0;
        }

        public int GetProcessActivity(uint index, out WindowsInterop.ISensorProcess? process)
        {
            process = new StreamingProcess();
            return 0;
        }
    }

    private sealed class StreamingProcess : WindowsInterop.ISensorProcess
    {
        public int GetProcessId() => throw new NotSupportedException();

        public int GetStreamingState(out int streaming)
        {
            streaming = 1;
            return 0;
        }
    }
}
