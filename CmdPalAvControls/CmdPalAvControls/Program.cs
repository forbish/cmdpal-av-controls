// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See THIRD-PARTY-NOTICES.md for more information.

using System;
using System.Diagnostics;
using System.Threading;
using Microsoft.CommandPalette.Extensions;
using Shmuelie.WinRTServer;
using Shmuelie.WinRTServer.CsWinRT;

namespace CmdPalAvControls;

public class Program
{
    [MTAThread]
    public static void Main(string[] args)
    {
        if (args is not ["-RegisterProcessAsComServer", ..])
        {
            return;
        }

        using var disposed = new ManualResetEvent(false);
        var extension = new CmdPalAvControls(disposed);
        var server = new ComServer();
        server.RegisterClass<CmdPalAvControls, IExtension>(() => extension);
        server.Start();
        try
        {
            disposed.WaitOne();
            try
            {
                // Let the refresh loop exit after returning from the COM Dispose callback.
                extension.StopMonitoring().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                Debug.WriteLine(ex);
            }
        }
        finally
        {
            server.Stop();
            server.UnsafeDispose();
        }
    }
}
