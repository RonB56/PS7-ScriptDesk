// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Management.Automation;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.PowerShell.EditorServices.Services.PowerShell;
using OmniSharp.Extensions.JsonRpc;

namespace Microsoft.PowerShell.EditorServices.Handlers
{
    [Serial, Method("scriptDesk/getCurrentUserCurrentHostProfilePath", Direction.ClientToServer)]
    internal interface IGetCurrentUserCurrentHostProfilePathHandler : IJsonRpcRequestHandler<ProfilePathRequest, string> { }

    internal class ProfilePathRequest : IRequest<string> { }

    internal class GetCurrentUserCurrentHostProfilePathHandler : IGetCurrentUserCurrentHostProfilePathHandler
    {
        private readonly IInternalPowerShellExecutionService _executionService;

        public GetCurrentUserCurrentHostProfilePathHandler(IInternalPowerShellExecutionService executionService)
            => _executionService = executionService ?? throw new ArgumentNullException(nameof(executionService));

        public async Task<string> Handle(ProfilePathRequest request, CancellationToken cancellationToken)
        {
            IReadOnlyList<string> paths = await _executionService.ExecutePSCommandAsync<string>(
                new PSCommand().AddScript("[string]$PROFILE.CurrentUserCurrentHost"), cancellationToken).ConfigureAwait(false);
            if (paths.Count != 1 || string.IsNullOrWhiteSpace(paths[0]))
            {
                throw new InvalidOperationException("PowerShell did not resolve the native current-user/current-host profile path.");
            }
            return paths[0];
        }
    }
}
