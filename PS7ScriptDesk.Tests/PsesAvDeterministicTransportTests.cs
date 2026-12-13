using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.PowerShell.Services;

namespace PS7ScriptDesk.Tests;

public sealed class PsesAvDeterministicTransportTests
{
    [Fact]
    public async Task InitializeUsesCancellableStartupDeadlineWithoutChangingShortRequestDeadline()
    {
        await using var fixture = await ConnectedFixture.CreateAsync(
            shortRequestTimeout: TimeSpan.FromMilliseconds(50),
            startupInitializationTimeout: TimeSpan.FromSeconds(2),
            initializeResponseDelay: TimeSpan.FromMilliseconds(200));

        Assert.True(fixture.Client.IsInitialized);
        Assert.Equal(TimeSpan.FromMilliseconds(50), fixture.Client.ShortRequestTimeout);
        Assert.Equal(0, fixture.Client.PendingRequestCount);
    }

    [Fact]
    public async Task IdlePipeCloseInvalidatesExactlyOneGeneration()
    {
        await using var fixture = await ConnectedFixture.CreateAsync();
        var fault = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var faultCount = 0;
        fixture.Client.SessionFaulted += exception =>
        {
            Interlocked.Increment(ref faultCount);
            fault.TrySetResult(exception);
        };

        fixture.CloseServer();
        var observed = await fault.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsType<EndOfStreamException>(observed);
        Assert.Equal(1, Volatile.Read(ref faultCount));
        Assert.False(fixture.Client.IsInitialized);
        Assert.Equal(17, fixture.Client.SessionGeneration);
    }

    [Fact]
    public async Task TransportCloseAfterAcceptedLspExitIsMarkedAsExpectedShutdownClosure()
    {
        await using var fixture = await ConnectedFixture.CreateAsync();
        var fault = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Client.SessionFaulted += exception => fault.TrySetResult(exception);

        var shutdown = fixture.Client.RequestGracefulShutdownAsync(CancellationToken.None);
        using var request = await fixture.ServerReadTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("shutdown", request.RootElement.GetProperty("method").GetString());

        await fixture.WriteResponseAsync(request.RootElement.GetProperty("id").GetInt32());
        using var exit = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("exit", exit.RootElement.GetProperty("method").GetString());
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(fixture.Client.GracefulExitNotificationInFlight);

        fixture.CloseServer();
        Assert.IsType<EndOfStreamException>(await fault.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(fixture.Client.GracefulExitNotificationInFlight);
    }

    [Fact]
    public async Task PendingRequestSettlesOnceWhenPipeClosesDuringEvaluation()
    {
        await using var fixture = await ConnectedFixture.CreateAsync();
        var faultCount = 0;
        fixture.Client.SessionFaulted += _ => Interlocked.Increment(ref faultCount);

        var evaluation = fixture.Client.EvaluateAsync(Guid.NewGuid(), "Start-Sleep -Seconds 30");
        await fixture.ServerReadTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fixture.Client.PendingRequestCount);

        fixture.CloseServer();
        var result = await evaluation.WaitAsync(TimeSpan.FromSeconds(5));

        // The transport closed before PSES returned an outcome, so the script
        // may have executed even though its response was lost.
        Assert.Equal(EditorExecutionStatus.Unknown, result.Status);
        Assert.False(result.ResponseReceived);
        Assert.Equal(0, fixture.Client.PendingRequestCount);
        Assert.Equal(1, Volatile.Read(ref faultCount));
    }

    [Fact]
    public async Task CancellationDeliversProtocolCancelBeforeRequestCorrelationIsRemoved()
    {
        await using var fixture = await ConnectedFixture.CreateAsync();
        using var cancellation = new CancellationTokenSource();
        var requestId = Guid.NewGuid();
        var evaluation = fixture.Client.EvaluateAsync(requestId, "Start-Sleep -Seconds 30", cancellation.Token);
        using var request = await fixture.ServerReadTask.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        using var cancel = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("$/cancelRequest", cancel.RootElement.GetProperty("method").GetString());
        Assert.Equal(request.RootElement.GetProperty("id").GetInt32(), cancel.RootElement.GetProperty("params").GetProperty("id").GetInt32());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluation);
        Assert.Equal(0, fixture.Client.PendingRequestCount);
    }

    [Fact]
    public async Task ForegroundEvaluationOutlivesShortRequestDeadlineUntilResponseAndIdle()
    {
        await using var fixture = await ConnectedFixture.CreateAsync();
        fixture.Client.ShortRequestTimeout = TimeSpan.FromMilliseconds(100);

        var evaluation = fixture.Client.EvaluateAsync(Guid.NewGuid(), "Start-Sleep -Seconds 40");
        using var request = await fixture.ServerReadTask.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(250);

        Assert.False(evaluation.IsCompleted);
        Assert.Equal(1, fixture.Client.PendingRequestCount);

        await fixture.SendNotificationAsync("powerShell/executionBusyStatus", true);
        await fixture.WriteResponseAsync(request.RootElement.GetProperty("id").GetInt32());
        await fixture.SendNotificationAsync("powerShell/executionBusyStatus", false);
        var result = await evaluation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(EditorExecutionStatus.Completed, result.Status);
        Assert.True(result.ResponseReceived);
        Assert.Equal(0, fixture.Client.PendingRequestCount);
    }

    [Fact]
    public async Task LiveCompletionStillUsesShortRequestDeadline()
    {
        await using var fixture = await ConnectedFixture.CreateAsync();
        fixture.Client.ShortRequestTimeout = TimeSpan.FromMilliseconds(100);
        var completion = fixture.Client.GetLiveCompletionsAsync("untitled:ps7scriptdesk/timeout.ps1", "$foo", 4);

        using var didOpen = await fixture.ServerReadTask.WaitAsync(TimeSpan.FromSeconds(5));
        using var request = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("textDocument/completion", request.RootElement.GetProperty("method").GetString());
        using var cancel = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("$/cancelRequest", cancel.RootElement.GetProperty("method").GetString());
        Assert.Null(await completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, fixture.Client.PendingRequestCount);
    }

    [Fact]
    public async Task LateCancelledResponseCannotSettleTheNextEvaluation()
    {
        await using var fixture = await ConnectedFixture.CreateAsync();
        using var cancellation = new CancellationTokenSource();
        var first = fixture.Client.EvaluateAsync(Guid.NewGuid(), "Start-Sleep -Seconds 60", cancellation.Token);
        using var firstRequest = await fixture.ServerReadTask.WaitAsync(TimeSpan.FromSeconds(5));
        var firstId = firstRequest.RootElement.GetProperty("id").GetInt32();

        cancellation.Cancel();
        using var cancel = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("$/cancelRequest", cancel.RootElement.GetProperty("method").GetString());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var second = fixture.Client.EvaluateAsync(Guid.NewGuid(), "Write-Host 'next'");
        using var secondRequest = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var secondId = secondRequest.RootElement.GetProperty("id").GetInt32();
        await fixture.WriteResponseAsync(firstId);
        await Task.Delay(100);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, fixture.Client.PendingRequestCount);

        await fixture.WriteResponseAsync(secondId);
        await fixture.SendNotificationAsync("powerShell/executionBusyStatus", false);
        Assert.Equal(EditorExecutionStatus.Completed, (await second.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.Equal(0, fixture.Client.PendingRequestCount);
    }

    [Fact]
    public async Task LiveCompletionSynchronizesDocumentAndParsesLspItems()
    {
        await using var fixture = await ConnectedFixture.CreateAsync();
        var completionTask = fixture.Client.GetLiveCompletionsAsync(
            "untitled:ps7scriptdesk/probe.ps1",
            "$ISEP",
            5);

        using var didOpen = await fixture.ServerReadTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("textDocument/didOpen", didOpen.RootElement.GetProperty("method").GetString());
        Assert.Equal("$ISEP", didOpen.RootElement.GetProperty("params").GetProperty("textDocument").GetProperty("text").GetString());

        using var completionRequest = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("textDocument/completion", completionRequest.RootElement.GetProperty("method").GetString());
        Assert.Equal(0, completionRequest.RootElement.GetProperty("params").GetProperty("position").GetProperty("line").GetInt32());
        Assert.Equal(5, completionRequest.RootElement.GetProperty("params").GetProperty("position").GetProperty("character").GetInt32());

        await fixture.WriteCompletionResponseAsync(completionRequest.RootElement.GetProperty("id").GetInt32());
        var result = await completionTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(result);
        Assert.Equal(0, result!.ReplacementIndex);
        Assert.Equal(5, result.ReplacementLength);
        Assert.Contains(result.Items, item => item.CompletionText == "$ISEProbe");
        Assert.Contains(result.Items, item => item.CompletionText == "-ErrorAction" && item.Tooltip == "Controls error handling.");
    }

    [Fact]
    public async Task LiveCompletionOnlyChangesEditedDocumentsAndClosesBeforeReopen()
    {
        await using var fixture = await ConnectedFixture.CreateAsync();
        const string uri = "untitled:ps7scriptdesk/revision-probe.ps1";

        var first = fixture.Client.GetLiveCompletionsAsync(uri, "$one", 4);
        using (var opened = await fixture.ServerReadTask.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal("textDocument/didOpen", opened.RootElement.GetProperty("method").GetString());
            Assert.Equal(1, opened.RootElement.GetProperty("params").GetProperty("textDocument").GetProperty("version").GetInt32());
        }
        using (var request = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5)))
            await fixture.WriteCompletionResponseAsync(request.RootElement.GetProperty("id").GetInt32());
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        var unchanged = fixture.Client.GetLiveCompletionsAsync(uri, "$one", 4);
        using (var request = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal("textDocument/completion", request.RootElement.GetProperty("method").GetString());
            await fixture.WriteCompletionResponseAsync(request.RootElement.GetProperty("id").GetInt32());
        }
        await unchanged.WaitAsync(TimeSpan.FromSeconds(5));

        var edited = fixture.Client.GetLiveCompletionsAsync(uri, "$ones", 5);
        using (var change = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal("textDocument/didChange", change.RootElement.GetProperty("method").GetString());
            Assert.Equal(2, change.RootElement.GetProperty("params").GetProperty("textDocument").GetProperty("version").GetInt32());
            Assert.Equal("$ones", change.RootElement.GetProperty("params").GetProperty("contentChanges")[0].GetProperty("text").GetString());
        }
        using (var request = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5)))
            await fixture.WriteCompletionResponseAsync(request.RootElement.GetProperty("id").GetInt32());
        await edited.WaitAsync(TimeSpan.FromSeconds(5));

        await fixture.Client.CloseDocumentAsync(uri);
        using (var closed = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.Equal("textDocument/didClose", closed.RootElement.GetProperty("method").GetString());

        var reopened = fixture.Client.GetLiveCompletionsAsync(uri, "$new", 4);
        using (var opened = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal("textDocument/didOpen", opened.RootElement.GetProperty("method").GetString());
            Assert.Equal(1, opened.RootElement.GetProperty("params").GetProperty("textDocument").GetProperty("version").GetInt32());
        }
        using (var request = await fixture.ReadNextServerMessageAsync().WaitAsync(TimeSpan.FromSeconds(5)))
            await fixture.WriteCompletionResponseAsync(request.RootElement.GetProperty("id").GetInt32());
        await reopened.WaitAsync(TimeSpan.FromSeconds(5));
    }

    internal sealed class ConnectedFixture : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _server;
        private readonly NamedPipeClientStream _clientStream;
        private bool _closed;

        private ConnectedFixture(NamedPipeServerStream server, NamedPipeClientStream clientStream, PsesLanguageServiceClient client, Task<JsonDocument> serverReadTask)
        {
            _server = server;
            _clientStream = clientStream;
            Client = client;
            ServerReadTask = serverReadTask;
        }

        public PsesLanguageServiceClient Client { get; }
        public Task<JsonDocument> ServerReadTask { get; }

        public Task<JsonDocument> ReadNextServerMessageAsync() => ReadFrameAsync(_server);

        public async Task WriteCompletionResponseAsync(int id)
        {
            var body = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"isIncomplete\":false,\"items\":[{{\"label\":\"$ISEProbe\",\"insertText\":\"$ISEProbe\",\"kind\":6,\"detail\":\"live variable\",\"textEdit\":{{\"range\":{{\"start\":{{\"line\":0,\"character\":0}},\"end\":{{\"line\":0,\"character\":5}}}},\"newText\":\"$ISEProbe\"}}}},{{\"label\":\"-ErrorAction\",\"kind\":6,\"documentation\":{{\"kind\":\"markdown\",\"value\":\"Controls error handling.\"}}}}]}}}}");
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            await _server.WriteAsync(header);
            await _server.WriteAsync(body);
            await _server.FlushAsync();
        }

        public Task WriteResponseAsync(int id) => WriteResponseAsync(_server, id);

        public async Task SendNotificationAsync(string method, object parameters)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", method, @params = parameters });
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            await _server.WriteAsync(header);
            await _server.WriteAsync(body);
            await _server.FlushAsync();
        }

        public static async Task<ConnectedFixture> CreateAsync(
            TimeSpan? shortRequestTimeout = null,
            TimeSpan? startupInitializationTimeout = null,
            TimeSpan? initializeResponseDelay = null)
        {
            var pipeName = $"ps7sd-av-{Guid.NewGuid():N}";
            var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var clientStream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            var connect = clientStream.ConnectAsync(5000);
            await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await connect.WaitAsync(TimeSpan.FromSeconds(5));

            var client = new PsesLanguageServiceClient();
            if (shortRequestTimeout is { } shortTimeout) client.ShortRequestTimeout = shortTimeout;
            if (startupInitializationTimeout is { } startupTimeout) client.StartupInitializationTimeout = startupTimeout;
            var initialize = ReadFrameAsync(server);
            var clientInitialization = client.InitializeConnectedAsync(clientStream, 1234, 17, (_, _) => Task.CompletedTask);
            using var initializeMessage = await initialize.WaitAsync(TimeSpan.FromSeconds(5));
            if (initializeResponseDelay is { } responseDelay) await Task.Delay(responseDelay);
            await WriteResponseAsync(server, initializeMessage.RootElement.GetProperty("id").GetInt32());
            await ReadFrameAsync(server); // initialized notification
            await ReadFrameAsync(server); // workspace/didChangeConfiguration notification
            await clientInitialization.WaitAsync(TimeSpan.FromSeconds(5));
            return new ConnectedFixture(server, clientStream, client, ReadFrameAsync(server));
        }

        public void CloseServer()
        {
            if (_closed) return;
            _closed = true;
            _server.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            CloseServer();
            await Client.DisposeAsync();
            _clientStream.Dispose();
        }

        private static async Task<JsonDocument> ReadFrameAsync(Stream stream)
        {
            var header = new List<byte>();
            while (true)
            {
                var one = new byte[1];
                var count = await stream.ReadAsync(one);
                if (count == 0) throw new EndOfStreamException();
                header.Add(one[0]);
                if (header.Count >= 4 && header[^4..].SequenceEqual(new byte[] { 13, 10, 13, 10 })) break;
            }

            var headerText = Encoding.ASCII.GetString(header.ToArray());
            var length = int.Parse(headerText.Split('\n').Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))[15..].Trim());
            var body = new byte[length];
            for (var offset = 0; offset < body.Length;)
                offset += await stream.ReadAsync(body.AsMemory(offset));
            return JsonDocument.Parse(body);
        }

        private static async Task WriteResponseAsync(Stream stream, int id)
        {
            var body = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{}}}}");
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            await stream.WriteAsync(header);
            await stream.WriteAsync(body);
            await stream.FlushAsync();
        }
    }
}
