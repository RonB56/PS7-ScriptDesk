// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Threading;
using Microsoft.PowerShell.EditorServices.Services.PowerShell.Utility;
using Xunit;

namespace PowerShellEditorServices.Test.Session
{
    public class CancellationContextTests
    {
        [Fact]
        public void CancelCurrentTaskStackAttemptsEveryScopeWhenCallbackThrows()
        {
            CancellationContext context = new();
            CancellationScope outer = context.EnterScope(isIdleScope: false);
            bool outerCallbackRan = false;
            using CancellationTokenRegistration outerRegistration = outer.CancellationToken.Register(() => outerCallbackRan = true);

            CancellationScope inner = context.EnterScope(isIdleScope: false);
            bool innerCallbackRan = false;
            using CancellationTokenRegistration innerRegistration = inner.CancellationToken.Register(() =>
            {
                innerCallbackRan = true;
                throw new InvalidOperationException("synthetic cancellation callback failure");
            });

            AggregateException exception = Assert.Throws<AggregateException>(context.CancelCurrentTaskStack);
            Assert.Contains(exception.InnerExceptions, item => item is AggregateException);
            Assert.True(innerCallbackRan);
            Assert.True(outerCallbackRan);

            inner.Dispose();
            outer.Dispose();
        }
    }
}
