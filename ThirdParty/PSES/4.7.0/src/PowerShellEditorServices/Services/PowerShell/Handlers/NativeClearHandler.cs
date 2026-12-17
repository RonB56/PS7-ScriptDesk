// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.PowerShell.EditorServices.Services.PowerShell.Host;
using OmniSharp.Extensions.JsonRpc;

namespace Microsoft.PowerShell.EditorServices.Handlers
{
    [Serial, Method("scriptDesk/clearNativeScreen", Direction.ClientToServer)]
    internal interface INativeClearHandler : IJsonRpcRequestHandler<NativeClearRequest, string> { }

    internal class NativeClearRequest : IRequest<string>
    {
        public string Marker { get; set; }
    }

    internal class NativeClearHandler : INativeClearHandler
    {
        private readonly PsesInternalHost _host;

        public NativeClearHandler(PsesInternalHost host) => _host = host;

        public Task<string> Handle(NativeClearRequest request, CancellationToken cancellationToken)
        {
            if (!Guid.TryParseExact(request?.Marker, "N", out Guid marker))
            {
                return Task.FromResult("InvalidMarker");
            }

            return _host.RequestNativeClearAsync(marker.ToString("N"), cancellationToken);
        }
    }
}
