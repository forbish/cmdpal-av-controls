// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See THIRD-PARTY-NOTICES.md for more information.

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CommandPalette.Extensions;

namespace CmdPalAvControls;

[Guid("729e13e4-7fbb-4e5d-8dcd-1047cfb0a534")]
public sealed partial class CmdPalAvControls : IExtension, IDisposable
{
    private readonly ManualResetEvent _extensionDisposedEvent;

    private readonly CmdPalAvControlsCommandsProvider _provider = new();

    public CmdPalAvControls(ManualResetEvent extensionDisposedEvent)
    {
        _extensionDisposedEvent = extensionDisposedEvent;
    }

    public object? GetProvider(ProviderType providerType) => providerType == ProviderType.Commands ? _provider : null;

    public void Dispose()
    {
        _ = StopMonitoring();
        _extensionDisposedEvent.Set();
    }

    internal Task StopMonitoring() => _provider.Stop();
}
