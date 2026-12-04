// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;

namespace Microsoft.PowerShell.EditorServices.Hosting
{
    public static class BuildInfo
    {
        public static readonly string BuildVersion = "4.7.0";
        public static readonly string BuildOrigin = "PS7 ScriptDesk customized";
        public static readonly string BuildCommit = "e124c135c6bcb95e94ca1ea7bc4ca032249e4572";
        public static readonly System.DateTime? BuildTime = System.DateTime.Parse("2026-12-03T13:58:09", CultureInfo.InvariantCulture.DateTimeFormat);
    }
}
