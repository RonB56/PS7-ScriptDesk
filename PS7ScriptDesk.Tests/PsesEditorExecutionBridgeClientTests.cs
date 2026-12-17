using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using PS7ScriptDesk.PowerShell.Services;

namespace PS7ScriptDesk.Tests;

public sealed class PsesEditorExecutionBridgeClientTests
{
    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public async Task RemoteTargetTransitionKeepsTransportIdentityAndCorrelatesExecutionTarget()
    {
        const int processId = 48123;
        const long sessionGeneration = 7;
        const string secret = "task-local-bridge-test-secret";
        const string bridgeGeneration = "remote-target-generation";
        var hostInstanceId = Guid.NewGuid();
        var transportRunspaceId = Guid.NewGuid();
        var remoteRunspaceId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var pipeName = "ps7sd-target-test-" + Guid.NewGuid().ToString("N");

        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        var connect = PsesEditorExecutionBridgeClient.ConnectAsync(
            pipeName, secret, processId, bridgeGeneration, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await accept.WaitAsync(TimeSpan.FromSeconds(5));

        using var reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(server, new UTF8Encoding(false), 4096, leaveOpen: true)
        { AutoFlush = true, NewLine = "\n" };
        using (var authentication = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!))
            Assert.Equal(secret, authentication.RootElement.GetProperty("Token").GetString());

        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            Operation = "ready",
            Status = "Authenticated",
            ProtocolVersion = 2,
            ProcessId = processId,
            Generation = bridgeGeneration,
            HostInstanceId = hostInstanceId,
            RunspaceInstanceId = transportRunspaceId,
            ExecutionTargetRunspaceInstanceId = transportRunspaceId,
            ExecutionTargetGeneration = 0L,
            IsRemoteRunspace = false,
            ComputerName = "localhost"
        }, CamelCaseJson));

        await using var bridge = await connect;
        var readinessTask = bridge.GetExecutionReadinessAsync(sessionGeneration, CancellationToken.None);
        string readinessRequestId;
        using (var request = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!))
        {
            var root = request.RootElement;
            Assert.Equal("readiness", root.GetProperty("Operation").GetString());
            Assert.Equal(transportRunspaceId, root.GetProperty("RunspaceInstanceId").GetGuid());
            readinessRequestId = root.GetProperty("RequestId").GetString()!;
        }

        var originalTarget = new PS7ScriptDesk.Domain.Models.EditorExecutionTarget(transportRunspaceId, 0);
        var staleFilesystem = bridge.ExecuteFilesystemAsync(Guid.NewGuid(), sessionGeneration, "{}", CancellationToken.None, originalTarget);
        var staleFile = bridge.ExecuteFileAsync(Guid.NewGuid(), sessionGeneration, "C:\\test.ps1", CancellationToken.None, expectedTarget: originalTarget);

        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            Operation = "readiness",
            RequestId = readinessRequestId,
            Status = "Ready",
            DebugServerGeneration = 3L,
            DebuggerContextActive = false,
            DebugExecutionActive = false,
            DebuggerStopped = false,
            DebugServerActive = true,
            ForegroundExecutionActive = false,
            ProcessId = processId,
            Generation = bridgeGeneration,
            HostInstanceId = hostInstanceId,
            RunspaceInstanceId = transportRunspaceId,
            ExecutionTargetRunspaceInstanceId = remoteRunspaceId,
            ExecutionTargetGeneration = 1L,
            IsRemoteRunspace = true,
            ComputerName = "192.0.2.10",
            ConnectionMethod = "WinRm",
            ConnectionHost = "server.example",
            ConnectionPort = 5986,
            UseSsl = true,
            ConfigurationName = "Microsoft.PowerShell",
            WinRmAuthentication = "Kerberos",
            HasExplicitCredential = true,
            RemotePowerShellVersion = "5.1.26100.1",
            SessionGeneration = sessionGeneration,
            ProtocolVersion = 2
        }, CamelCaseJson));

        var readiness = await readinessTask.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => staleFilesystem);
        await Assert.ThrowsAsync<InvalidOperationException>(() => staleFile);
        Assert.True(readiness.IsReady);
        Assert.True(readiness.IsRemoteRunspace);
        Assert.Equal("192.0.2.10", readiness.ComputerName);
        Assert.Equal(1L, readiness.ExecutionTargetGeneration);
        Assert.Equal(remoteRunspaceId, bridge.CurrentExecutionTarget.RunspaceInstanceId);
        Assert.Equal("WinRm", bridge.CurrentExecutionTarget.ConnectionMethod);
        Assert.Equal("server.example", bridge.CurrentExecutionTarget.ConnectionHost);
        Assert.Equal(5986, bridge.CurrentExecutionTarget.ConnectionPort);
        Assert.True(bridge.CurrentExecutionTarget.UseSsl);
        Assert.Equal("Kerberos", bridge.CurrentExecutionTarget.WinRmAuthentication);
        Assert.True(bridge.CurrentExecutionTarget.HasExplicitCredential);
        Assert.Equal("5.1.26100.1", bridge.CurrentExecutionTarget.RemotePowerShellVersion);

        var executionTask = bridge.ExecuteAsync(requestId, sessionGeneration, "$env:COMPUTERNAME", scriptScope: false,
            CancellationToken.None);
        using (var request = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!))
        {
            var root = request.RootElement;
            Assert.Equal("execute", root.GetProperty("Operation").GetString());
            Assert.Equal(transportRunspaceId, root.GetProperty("RunspaceInstanceId").GetGuid());
            Assert.Equal(remoteRunspaceId, root.GetProperty("ExecutionTargetRunspaceInstanceId").GetGuid());
            Assert.Equal(1L, root.GetProperty("ExecutionTargetGeneration").GetInt64());
        }

        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            Operation = "complete",
            RequestId = requestId.ToString("N"),
            Status = "Completed",
            ProcessId = processId,
            Generation = bridgeGeneration,
            HostInstanceId = hostInstanceId,
            RunspaceInstanceId = transportRunspaceId,
            ExecutionTargetRunspaceInstanceId = remoteRunspaceId,
            ExecutionTargetGeneration = 1L,
            AdmittedTargetRunspaceInstanceId = remoteRunspaceId,
            AdmittedTargetGeneration = 1L,
            IsRemoteRunspace = true,
            ComputerName = "192.0.2.10",
            SessionGeneration = sessionGeneration,
            ProtocolVersion = 2
        }, CamelCaseJson));

        var result = await executionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BridgeExecutionStatus.Completed, result.Status);
        Assert.True(bridge.CurrentExecutionTarget.IsRemote);
    }
}
