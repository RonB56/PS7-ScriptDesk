// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Management.Automation;
using Microsoft.PowerShell.EditorServices.Services.PowerShell.Utility;
using Xunit;

namespace Microsoft.PowerShell.EditorServices.Test.Utility
{
    public class PowerShellExtensionsTests
    {
        [Theory]
        [InlineData(ExecutionPolicy.AllSigned, ExecutionPolicy.Undefined)]
        [InlineData(ExecutionPolicy.Undefined, ExecutionPolicy.RemoteSigned)]
        public void TrySelectExecutionPolicyToSet_SkipsWhenGroupPolicyIsDefined(
            ExecutionPolicy machinePolicy,
            ExecutionPolicy userPolicy)
        {
            ExecutionPolicy[] policies =
            [
                machinePolicy,
                userPolicy,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Unrestricted,
                ExecutionPolicy.RemoteSigned
            ];

            bool shouldSet = ExecutionPolicyScopeSelector.TrySelectPolicyToSet(policies, out ExecutionPolicy selected);

            Assert.False(shouldSet);
            Assert.Equal(ExecutionPolicy.Undefined, selected);
        }

        [Fact]
        public void TrySelectExecutionPolicyToSet_PreservesExplicitProcessPolicy()
        {
            ExecutionPolicy[] policies =
            [
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Bypass,
                ExecutionPolicy.RemoteSigned,
                ExecutionPolicy.AllSigned
            ];

            bool shouldSet = ExecutionPolicyScopeSelector.TrySelectPolicyToSet(policies, out ExecutionPolicy selected);

            Assert.False(shouldSet);
            Assert.Equal(ExecutionPolicy.Undefined, selected);
        }

        [Fact]
        public void TrySelectExecutionPolicyToSet_InheritsCurrentUserBeforeLocalMachine()
        {
            ExecutionPolicy[] policies =
            [
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.AllSigned,
                ExecutionPolicy.RemoteSigned
            ];

            bool shouldSet = ExecutionPolicyScopeSelector.TrySelectPolicyToSet(policies, out ExecutionPolicy selected);

            Assert.True(shouldSet);
            Assert.Equal(ExecutionPolicy.AllSigned, selected);
        }

        [Fact]
        public void TrySelectExecutionPolicyToSet_InheritsLocalMachineWhenCurrentUserIsUndefined()
        {
            ExecutionPolicy[] policies =
            [
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.RemoteSigned
            ];

            bool shouldSet = ExecutionPolicyScopeSelector.TrySelectPolicyToSet(policies, out ExecutionPolicy selected);

            Assert.True(shouldSet);
            Assert.Equal(ExecutionPolicy.RemoteSigned, selected);
        }

        [Fact]
        public void TrySelectExecutionPolicyToSet_UsesBypassWhenNoPolicyIsConfigured()
        {
            ExecutionPolicy[] policies =
            [
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined
            ];

            bool shouldSet = ExecutionPolicyScopeSelector.TrySelectPolicyToSet(policies, out ExecutionPolicy selected);

            Assert.True(shouldSet);
            Assert.Equal(ExecutionPolicy.Bypass, selected);
        }

        [Fact]
        public void TrySelectScriptDeskNativePolicy_RestoresInheritedProcessPolicy()
        {
            ExecutionPolicy[] policies =
            [
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Bypass,
                ExecutionPolicy.AllSigned,
                ExecutionPolicy.RemoteSigned
            ];

            bool shouldSet = ExecutionPolicyScopeSelector.TrySelectScriptDeskNativePolicy(
                policies, ExecutionPolicy.Restricted, out ExecutionPolicy selected);

            Assert.True(shouldSet);
            Assert.Equal(ExecutionPolicy.Restricted, selected);
        }

        [Fact]
        public void TrySelectScriptDeskNativePolicy_UsesConfiguredUserScopeBeforeMachineScope()
        {
            ExecutionPolicy[] policies =
            [
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Bypass,
                ExecutionPolicy.AllSigned,
                ExecutionPolicy.RemoteSigned
            ];

            bool shouldSet = ExecutionPolicyScopeSelector.TrySelectScriptDeskNativePolicy(
                policies, null, out ExecutionPolicy selected);

            Assert.True(shouldSet);
            Assert.Equal(ExecutionPolicy.AllSigned, selected);
        }

        [Fact]
        public void TrySelectScriptDeskNativePolicy_UsesWindowsDefaultWhenNoPolicyIsConfigured()
        {
            ExecutionPolicy[] policies =
            [
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Bypass,
                ExecutionPolicy.Undefined,
                ExecutionPolicy.Undefined
            ];

            bool shouldSet = ExecutionPolicyScopeSelector.TrySelectScriptDeskNativePolicy(
                policies, null, out ExecutionPolicy selected);

            Assert.True(shouldSet);
            Assert.Equal(ExecutionPolicy.RemoteSigned, selected);
        }
    }
}
