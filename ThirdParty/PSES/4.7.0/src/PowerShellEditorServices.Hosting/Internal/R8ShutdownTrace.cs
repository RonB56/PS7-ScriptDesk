// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Microsoft.PowerShell.EditorServices.Logging
{
    /// <summary>Opt-in, content-free lifecycle markers for the R8 shutdown investigation.</summary>
    internal static class HostingR8ShutdownTrace
    {
        private const string EnvironmentVariable = "PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_ID";
        private const string TraceDirectoryEnvironmentVariable = "PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_DIRECTORY";

        public static void Write(string boundary)
        {
            string traceId = Environment.GetEnvironmentVariable(EnvironmentVariable);
            if (!Guid.TryParse(traceId, out Guid parsedTraceId) || string.IsNullOrWhiteSpace(boundary))
            {
                return;
            }

            using Process process = Process.GetCurrentProcess();
            string line = $"PS7SCRIPTDESK_R8_TRACE|{parsedTraceId:N}|{process.Id}|{boundary}";
            try
            {
                Console.Error.WriteLine(line);
                Console.Error.Flush();
            }
            catch
            {
                // Console tracing is best effort.
            }

            try
            {
                WriteAuthorizedTraceFile(line, parsedTraceId, process.Id);
            }
            catch
            {
                // File tracing is best effort and must not affect server shutdown.
            }
        }

        private static void WriteAuthorizedTraceFile(string line, Guid traceId, int processId)
        {
            string configuredDirectory = Environment.GetEnvironmentVariable(TraceDirectoryEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(configuredDirectory))
            {
                return;
            }

            string localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string authorizedRoot = Path.GetFullPath(Path.Combine(localApplicationData, "PS7ScriptDesk", "PSES"));
            string traceDirectory = Path.GetFullPath(configuredDirectory);
            string authorizedPrefix = authorizedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!traceDirectory.StartsWith(authorizedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Directory.CreateDirectory(traceDirectory);
            if ((new DirectoryInfo(traceDirectory).Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return;
            }

            string tracePath = Path.Combine(traceDirectory, $"R8ShutdownTrace_{traceId:N}_{processId}.log");
            byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(line + Environment.NewLine);
            using FileStream stream = new(tracePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }
    }
}
