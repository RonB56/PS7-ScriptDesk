// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.PowerShell.EditorServices.Services.PowerShell.Utility;
using PS = System.Management.Automation.PowerShell;
using Xunit;

namespace Microsoft.PowerShell.EditorServices.Test.Utility
{
    public class PowerShellExtensionsTests
    {
        [Theory]
        [InlineData("RemoteSigned", ExecutionPolicy.RemoteSigned)]
        [InlineData("Undefined", ExecutionPolicy.Undefined)]
        public void SetCorrectExecutionPolicy_RestoresInheritedProcessPolicy(
            string inheritedPolicy,
            ExecutionPolicy expectedPolicy)
        {
            string? previousBootstrapPolicy = Environment.GetEnvironmentVariable("PS7SD_PSES_NATIVE_PROCESS_POLICY");
            string? previousPowerShellPolicy = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference");

            try
            {
                // Model the launcher-imposed policy and the value captured from
                // the native host before trusted PSES bootstrap.
                Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", "Bypass");
                Environment.SetEnvironmentVariable("PS7SD_PSES_NATIVE_PROCESS_POLICY", inheritedPolicy);

                ExecutionPolicy? restoredPolicy = PowerShellExtensions.RestoreInheritedProcessExecutionPolicy(NullLogger.Instance);
                Assert.Equal(expectedPolicy, restoredPolicy);

                using Runspace runspace = RunspaceFactory.CreateRunspace();
                runspace.Open();
                using PS powerShell = PS.Create();
                powerShell.Runspace = runspace;

                System.Collections.ObjectModel.Collection<PSObject> policies = powerShell
                    .AddCommand("Microsoft.PowerShell.Security\\Get-ExecutionPolicy")
                    .AddParameter("List")
                    .Invoke();

                PSObject processPolicy = Assert.Single(policies, policy =>
                    string.Equals(policy.Members["Scope"].Value?.ToString(), "Process", StringComparison.Ordinal));
                Assert.Equal(expectedPolicy, (ExecutionPolicy)processPolicy.Members["ExecutionPolicy"].Value);
                powerShell.VerifyInheritedProcessExecutionPolicy(expectedPolicy);
                Assert.Null(Environment.GetEnvironmentVariable("PS7SD_PSES_NATIVE_PROCESS_POLICY"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("PS7SD_PSES_NATIVE_PROCESS_POLICY", previousBootstrapPolicy);
                Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", previousPowerShellPolicy);
            }
        }

        [Fact]
        public void SetCorrectExecutionPolicy_RejectsAnUnverifiableInheritedValue()
        {
            string? previousBootstrapPolicy = Environment.GetEnvironmentVariable("PS7SD_PSES_NATIVE_PROCESS_POLICY");
            string? previousPowerShellPolicy = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference");

            try
            {
                Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", "Bypass");
                Environment.SetEnvironmentVariable("PS7SD_PSES_NATIVE_PROCESS_POLICY", "NotAPowerShellPolicy");

                InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                    PowerShellExtensions.RestoreInheritedProcessExecutionPolicy(NullLogger.Instance));

                Assert.Contains("could not safely restore", error.Message, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Environment.SetEnvironmentVariable("PS7SD_PSES_NATIVE_PROCESS_POLICY", previousBootstrapPolicy);
                Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", previousPowerShellPolicy);
            }
        }
    }
}
