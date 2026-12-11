// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.PowerShell.EditorServices.Services.PowerShell;
using OmniSharp.Extensions.JsonRpc;

namespace Microsoft.PowerShell.EditorServices.Handlers
{
    // This request must remain concurrent with console execution so it can cancel
    // the active REPL pipeline while that pipeline owns the language-service thread.
    [Method("powerShell/cancelConsoleCommand")]
    internal interface ICancelConsoleCommandHandler : IJsonRpcRequestHandler<CancelConsoleCommandParams, bool> { }

    internal sealed class CancelConsoleCommandParams : IRequest<bool> { }

    internal sealed class CancelConsoleCommandHandler : ICancelConsoleCommandHandler
    {
        private readonly IInternalPowerShellExecutionService _executionService;

        public CancelConsoleCommandHandler(IInternalPowerShellExecutionService executionService) =>
            _executionService = executionService;

        public Task<bool> Handle(CancelConsoleCommandParams request, CancellationToken cancellationToken) =>
            Task.FromResult(_executionService.TryCancelActiveConsoleCommand());
    }
}
