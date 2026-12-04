// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;

namespace Microsoft.PowerShell.EditorServices.Services.PowerShell.Utility
{
    using Microsoft.PowerShell;

    /// <summary>Selects the PSES process policy without overriding a higher-priority policy scope.</summary>
    internal static class ExecutionPolicyScopeSelector
    {
        /// <summary>
        /// Get-ExecutionPolicy -List order: MachinePolicy, UserPolicy, Process,
        /// CurrentUser, LocalMachine. Group Policy takes precedence over all other
        /// scopes; Process takes precedence over CurrentUser and LocalMachine.
        /// Only inherit a lower-priority policy when no higher-priority scope is set.
        /// </summary>
        internal static bool TrySelectPolicyToSet(
            IReadOnlyList<ExecutionPolicy> policiesByScope,
            out ExecutionPolicy policyToSet)
        {
            if (policiesByScope.Count != 5)
            {
                throw new ArgumentException("Exactly five execution policy scopes are required.", nameof(policiesByScope));
            }

            if (policiesByScope[0] != ExecutionPolicy.Undefined ||
                policiesByScope[1] != ExecutionPolicy.Undefined ||
                policiesByScope[2] != ExecutionPolicy.Undefined)
            {
                policyToSet = ExecutionPolicy.Undefined;
                return false;
            }

            policyToSet = policiesByScope[3] != ExecutionPolicy.Undefined
                ? policiesByScope[3]
                : policiesByScope[4] != ExecutionPolicy.Undefined
                    ? policiesByScope[4]
                    : ExecutionPolicy.Bypass;
            return true;
        }
    }
}
