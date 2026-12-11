using System.Reflection;
using System.IO.Pipes;
using System.Text;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Shell.Debug;

namespace PS7ScriptDesk.Tests;

public sealed class PsesDapDebugSessionStateTests
{
    [Fact]
    public void TerminatingEventWithoutCorrelatedOutcomeIsProtocolFailure()
    {
        var endpoint = new TestDebugEndpoint();
        using var session = new PsesDapDebugSession(endpoint);
        SetSessionGeneration(session, endpoint.SessionGeneration);

        HandleEvent(session, "terminated");

        Assert.Equal(DebugTerminationReason.ProtocolFailure, session.TerminationInfo!.Reason);
    }

    [Fact]
    public void CorrelatedTerminatingOutcomeSettlesOnlyAfterTerminalEvent()
    {
        var endpoint = new TestDebugEndpoint();
        using var session = new PsesDapDebugSession(endpoint);
        SetSessionGeneration(session, endpoint.SessionGeneration);
        var executionId = Guid.NewGuid().ToString("N");
        var exceptionEvents = new List<DebuggerEvent>();
        session.TypedEventReceived += value => exceptionEvents.Add(value);

        HandleEvent(session, "ps7scriptdesk/debugExecutionCompleted", new
        {
            sessionId = session.SessionId.ToString("N"),
            executionId,
            outcome = "terminatingException",
            exception = new
            {
                exceptionType = "System.InvalidOperationException",
                message = "R7 correlated terminating exception",
                fullyQualifiedErrorId = "R7.Exception",
                category = "InvalidOperation",
                scriptPath = "C:\\R7\\fixture.ps1",
                lineNumber = 3,
                columnNumber = 1,
                invocationName = "throw"
            }
        });

        Assert.Null(session.TerminationInfo);
        Assert.Single(exceptionEvents);
        Assert.Equal(DebuggerEventCategory.Exception, exceptionEvents[0].Category);
        Assert.Equal(DebuggerEventSeverity.Error, exceptionEvents[0].Severity);

        HandleEvent(session, "terminated");

        Assert.Equal(DebugTerminationReason.TerminatingException, session.TerminationInfo!.Reason);
        Assert.Equal(executionId, session.TerminationInfo.Details);
        Assert.Equal("R7.Exception", session.TerminationInfo.Exception!.FullyQualifiedErrorId);
    }

    [Fact]
    public async Task FrameInspectionFromEarlierPauseReturnsStaleAvailability()
    {
        var endpoint = new TestDebugEndpoint();
        using var session = new PsesDapDebugSession(endpoint);
        SetSessionGeneration(session, endpoint.SessionGeneration);
        SetPauseGeneration(session, 2);
        var staleIdentity = new DebuggerFrameInspectionIdentity(
            session.SessionId,
            PauseGeneration: 1,
            RequestGeneration: 1,
            FrameId: "stale-frame-id",
            FrameIndex: 1)
        {
            ThreadId = 1,
            ProviderFrameId = "1"
        };

        var result = await session.GetFrameVariablesAsync(staleIdentity);

        Assert.Equal(DebuggerVariableAvailability.Stale, result.Availability);
        Assert.Equal(DebuggerVariableScopeKind.CurrentFrameScopes, result.ScopeKind);
        Assert.Empty(result.Variables);
    }

    [Fact]
    public void SuccessfulResumeAcknowledgementWithoutContinuedEventTransitionsSamePauseToRunning()
    {
        var endpoint = new TestDebugEndpoint();
        using var session = new PsesDapDebugSession(endpoint);
        SetPauseGeneration(session, 7);
        SetState(session, DebugSessionState.Paused);
        var stateEvents = new List<DebugSessionState>();
        session.StateChanged += stateEvents.Add;

        ApplyResumeAcknowledgement(session, expectedPauseGeneration: 7);

        Assert.Equal(DebugSessionState.Running, session.CurrentState);
        Assert.Equal(new[] { DebugSessionState.Running }, stateEvents);
        Assert.Contains(DebuggerLifecycleObservation.Running, endpoint.Observations);
    }

    [Fact]
    public void NewerPauseGenerationRemainsPausedWhenOlderResumeAcknowledgementArrives()
    {
        using var session = new PsesDapDebugSession(new TestDebugEndpoint());
        SetPauseGeneration(session, 8);
        SetState(session, DebugSessionState.Paused);
        var stateEvents = new List<DebugSessionState>();
        session.StateChanged += stateEvents.Add;

        ApplyResumeAcknowledgement(session, expectedPauseGeneration: 7);

        Assert.Equal(DebugSessionState.Paused, session.CurrentState);
        Assert.Empty(stateEvents);
    }

    [Fact]
    public void ContinuedEventBeforeResumeAcknowledgementDoesNotPublishDuplicateRunningTransition()
    {
        using var session = new PsesDapDebugSession(new TestDebugEndpoint());
        SetPauseGeneration(session, 7);
        SetState(session, DebugSessionState.Paused);
        var stateEvents = new List<DebugSessionState>();
        session.StateChanged += stateEvents.Add;

        HandleEvent(session, "continued");
        ApplyResumeAcknowledgement(session, expectedPauseGeneration: 7);

        Assert.Equal(DebugSessionState.Running, session.CurrentState);
        Assert.Equal(new[] { DebugSessionState.Running }, stateEvents);
    }

    [Fact]
    public void BreakpointEventWithSourceLocationIsNavigable()
    {
        using var session = new PsesDapDebugSession(new TestDebugEndpoint());
        DebuggerEvent? observed = null;
        session.TypedEventReceived += value => observed = value;
        var sourcePath = typeof(PsesDapDebugSession).Assembly.Location;

        typeof(PsesDapDebugSession)
            .GetMethod("PublishEvent", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, new object?[]
            {
                DebuggerEventCategory.Breakpoint,
                "Breakpoint test.",
                sourcePath,
                1,
                DebuggerPauseReason.Breakpoint
            });

        Assert.NotNull(observed);
        Assert.True(observed.IsNavigable);
        Assert.Equal(sourcePath, observed.FilePath);
        Assert.Equal(1, observed.LineNumber);
    }

    [Fact]
    public void StopAndTerminationStateCannotBeReplacedByLateResumeAcknowledgement()
    {
        var endpoint = new TestDebugEndpoint();
        using var stoppedSession = new PsesDapDebugSession(endpoint);
        SetPauseGeneration(stoppedSession, 7);
        SetState(stoppedSession, DebugSessionState.Stopped);
        ApplyResumeAcknowledgement(stoppedSession, expectedPauseGeneration: 7);
        Assert.Equal(DebugSessionState.Stopped, stoppedSession.CurrentState);

        using var terminatedSession = new PsesDapDebugSession(endpoint);
        SetPauseGeneration(terminatedSession, 7);
        typeof(PsesDapDebugSession).GetMethod("Finish", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(terminatedSession, new object?[]
            {
                DebugTerminationReason.UserStop,
                "Stopped for test.",
                true,
                null,
                null
            });

        ApplyResumeAcknowledgement(terminatedSession, expectedPauseGeneration: 7);

        Assert.Equal(DebugSessionState.Stopped, terminatedSession.CurrentState);
        Assert.Equal(DebugTerminationReason.UserStop, terminatedSession.TerminationInfo!.Reason);
    }

    [Fact]
    public async Task StopWaitsForPsesTerminatedEventAfterDisconnectResponse()
    {
        var pipeName = "PS7ScriptDesk-DAP-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var responseSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowTermination = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            var request = await ReadDapFrameAsync(server);
            using var requestJson = System.Text.Json.JsonDocument.Parse(request);
            var requestSequence = requestJson.RootElement.GetProperty("seq").GetInt32();
            await WriteDapFrameAsync(server, $"{{\"seq\":2,\"type\":\"response\",\"request_seq\":{requestSequence},\"command\":\"disconnect\",\"success\":true,\"body\":{{}}}}");
            responseSent.TrySetResult();
            await allowTermination.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WriteDapFrameAsync(server, "{\"seq\":3,\"type\":\"event\",\"event\":\"terminated\",\"body\":{}}");
        });

        var endpoint = new TestDebugEndpoint(pipeName);
        using var session = new PsesDapDebugSession(endpoint);
        SetSessionGeneration(session, endpoint.SessionGeneration);
        SetState(session, DebugSessionState.Paused);
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(connectTimeout.Token);
        SetField(session, "_pipe", client);
        var readerTask = (Task)typeof(PsesDapDebugSession)
            .GetMethod("ReadLoopAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, null)!;
        SetField(session, "_readerTask", readerTask);

        var stopTask = session.StopAsync();
        await responseSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(stopTask.IsCompleted, "A DAP disconnect response only acknowledges the request; PSES must confirm debug execution completion.");

        allowTermination.TrySetResult();
        Assert.True(await stopTask.WaitAsync(TimeSpan.FromSeconds(5)));
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DebugTerminationReason.UserStop, session.TerminationInfo!.Reason);
        Assert.Contains(DebuggerLifecycleObservation.Terminated, endpoint.Observations);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task StopRequiresAcceptedOwnershipSettlementAndRejectsDisconnectFailure(
        bool sendRejectedResponse, bool rejectFinalOwnershipTransition, bool expectedSettlement)
    {
        var pipeName = "PS7ScriptDesk-DAP-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            var request = await ReadDapFrameAsync(server);
            if (sendRejectedResponse)
            {
                using var requestJson = System.Text.Json.JsonDocument.Parse(request);
                var requestSequence = requestJson.RootElement.GetProperty("seq").GetInt32();
                await WriteDapFrameAsync(server,
                    $"{{\"seq\":2,\"type\":\"response\",\"request_seq\":{requestSequence},\"command\":\"disconnect\",\"success\":false,\"message\":\"rejected\",\"body\":{{}}}}");
            }
            server.Dispose();
        });

        var endpoint = new ReadinessTestEndpoint(pipeName, rejectFinalOwnershipTransition);
        using var session = new PsesDapDebugSession(endpoint);
        endpoint.Begin(session.SessionId);
        SetSessionGeneration(session, endpoint.SessionGeneration);
        SetField(session, "_runtimeSessionId", endpoint.RuntimeSessionId);
        SetField(session, "_runtimeGeneration", endpoint.RuntimeGeneration);
        SetField(session, "_terminalGeneration", endpoint.TerminalGeneration);
        SetField(session, "_processIdAtConnect", endpoint.ProcessId);
        SetField(session, "_processStartTimeAtConnect", endpoint.ProcessStartTimeUtc);
        SetField(session, "_debugPipeNameAtConnect", endpoint.DebugServicePipeName);
        SetField(session, "_debugServerGenerationAtConnect", 1L);
        SetState(session, DebugSessionState.Paused);
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(connectTimeout.Token);
        SetField(session, "_pipe", client);
        var readerTask = (Task)typeof(PsesDapDebugSession)
            .GetMethod("ReadLoopAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, null)!;
        SetField(session, "_readerTask", readerTask);

        var settled = await session.StopAsync().WaitAsync(TimeSpan.FromSeconds(8));
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(expectedSettlement, settled);
        Assert.Equal(expectedSettlement, endpoint.Ownership.State == DebuggerLifecycleObservation.Terminated);
        Assert.Equal(expectedSettlement, endpoint.LastTerminatedTransitionAccepted);
    }

    [Fact]
    public void ThrowingDebuggerSubscribersDoNotSuppressLaterLifecycleObservers()
    {
        var endpoint = new TestDebugEndpoint();
        using var session = new PsesDapDebugSession(endpoint);
        SetSessionGeneration(session, 3);
        SetState(session, DebugSessionState.Running);
        var stateObserverCalls = 0;
        var typedEventObserverCalls = 0;
        var terminatedObserverCalls = 0;
        var endedObserverCalls = 0;

        session.StateChanged += _ => throw new InvalidOperationException("synthetic state subscriber failure");
        session.StateChanged += _ => Interlocked.Increment(ref stateObserverCalls);
        session.TypedEventReceived += _ => throw new InvalidOperationException("synthetic typed-event subscriber failure");
        session.TypedEventReceived += _ => Interlocked.Increment(ref typedEventObserverCalls);
        session.Terminated += _ => throw new InvalidOperationException("synthetic termination subscriber failure");
        session.Terminated += _ => Interlocked.Increment(ref terminatedObserverCalls);
        session.SessionEnded += () => throw new InvalidOperationException("synthetic session-ended subscriber failure");
        session.SessionEnded += () => Interlocked.Increment(ref endedObserverCalls);

        HandleEvent(session, "terminated");
        typeof(PsesDapDebugSession)
            .GetMethod("PublishEvent", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, new object?[] { DebuggerEventCategory.Protocol, "Synthetic lifecycle observer test.", null, null, null });

        Assert.Equal(1, stateObserverCalls);
        Assert.Equal(1, typedEventObserverCalls);
        Assert.Equal(1, terminatedObserverCalls);
        Assert.Equal(1, endedObserverCalls);
        Assert.Equal(DebugSessionState.Stopped, session.CurrentState);
        Assert.Equal(DebuggerLifecycleObservation.Stopping, endpoint.Observations.Last());
        Assert.DoesNotContain(DebuggerLifecycleObservation.Terminated, endpoint.Observations);
    }

    private static async Task<string> ReadDapFrameAsync(Stream stream)
    {
        var header = new List<byte>();
        while (header.Count < 16 * 1024)
        {
            var one = new byte[1];
            var count = await stream.ReadAsync(one);
            if (count == 0) throw new EndOfStreamException();
            header.Add(one[0]);
            var length = header.Count;
            if (length >= 4 && header[^4] == '\r' && header[^3] == '\n' && header[^2] == '\r' && header[^1] == '\n')
                break;
        }

        var headerText = Encoding.ASCII.GetString(header.ToArray());
        var lengthLine = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            .Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        var payloadLength = int.Parse(lengthLine[(lengthLine.IndexOf(':') + 1)..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        var payload = new byte[payloadLength];
        var read = 0;
        while (read < payload.Length)
        {
            var count = await stream.ReadAsync(payload.AsMemory(read));
            if (count == 0) throw new EndOfStreamException();
            read += count;
        }
        return Encoding.UTF8.GetString(payload);
    }

    private static async Task WriteDapFrameAsync(Stream stream, string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");
        await stream.WriteAsync(header);
        await stream.WriteAsync(payload);
        await stream.FlushAsync();
    }

    private static void SetField(PsesDapDebugSession session, string name, object? value)
        => typeof(PsesDapDebugSession).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, value);

    private static void ApplyResumeAcknowledgement(PsesDapDebugSession session, long expectedPauseGeneration)
        => typeof(PsesDapDebugSession)
            .GetMethod("TrySetRunningIfPauseUnchanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, new object[] { expectedPauseGeneration });

    private static void HandleEvent(PsesDapDebugSession session, string eventName, object? body = null)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new { @event = eventName, body = body ?? new { } });
        using var document = System.Text.Json.JsonDocument.Parse(json);
        typeof(PsesDapDebugSession)
            .GetMethod("HandleEvent", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, new object[] { document.RootElement });
    }

    private static void SetState(PsesDapDebugSession session, DebugSessionState state)
        => typeof(PsesDapDebugSession).GetProperty(nameof(PsesDapDebugSession.CurrentState))!.SetValue(session, state);

    private static void SetPauseGeneration(PsesDapDebugSession session, long value)
        => typeof(PsesDapDebugSession).GetField("_pauseGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, value);

    private static void SetSessionGeneration(PsesDapDebugSession session, int value)
        => typeof(PsesDapDebugSession).GetField("_sessionGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, value);

    private sealed class TestDebugEndpoint : IAuthoritativePsesDebugEndpoint
    {
        public bool IsSessionRunning => true;
        public int SessionGeneration => 3;
        public int? ProcessId => 1234;
        public DateTimeOffset? ProcessStartTimeUtc => DateTimeOffset.UtcNow;
        private readonly string _pipeName;

        public TestDebugEndpoint(string pipeName = "unused-test-pipe") => _pipeName = pipeName;

        public string? DebugServicePipeName => _pipeName;
        public List<DebuggerLifecycleObservation> Observations { get; } = [];

        public DebuggerOwnershipSnapshot GetDebuggerOwnershipSnapshot()
            => new(Guid.NewGuid(), SessionGeneration, 0, ProcessId, null, DebuggerLifecycleObservation.None, true);

        public bool ReportDebuggerLifecycle(Guid debuggerSessionId, DebuggerLifecycleObservation state)
        {
            Observations.Add(state);
            return true;
        }
    }

    private sealed class ReadinessTestEndpoint : IAuthoritativePsesDebugEndpoint, IAuthoritativePsesExecutionReadiness
    {
        private readonly Guid _runtimeSessionId = Guid.NewGuid();
        private readonly DateTimeOffset _processStartTime = DateTimeOffset.UtcNow;
        private DebuggerOwnershipSnapshot _ownership;
        private readonly bool _rejectFinalOwnershipTransition;

        public ReadinessTestEndpoint(string pipeName, bool rejectFinalOwnershipTransition = false)
        {
            DebugServicePipeName = pipeName;
            _rejectFinalOwnershipTransition = rejectFinalOwnershipTransition;
            _ownership = new(_runtimeSessionId, 9, 2, 1234, null, DebuggerLifecycleObservation.None, true);
        }

        public bool IsSessionRunning => true;
        public int SessionGeneration => 3;
        public int? ProcessId => 1234;
        public DateTimeOffset? ProcessStartTimeUtc => _processStartTime;
        public string? DebugServicePipeName { get; }
        public Guid RuntimeSessionId => _runtimeSessionId;
        public long RuntimeGeneration => 9;
        public int TerminalGeneration => 2;
        public DebuggerOwnershipSnapshot Ownership => _ownership;
        public List<DebuggerLifecycleObservation> Observations { get; } = [];
        public bool LastTerminatedTransitionAccepted { get; private set; }

        public void Begin(Guid debuggerSessionId)
            => _ownership = _ownership with { DebuggerSessionId = debuggerSessionId, State = DebuggerLifecycleObservation.Starting };

        public DebuggerOwnershipSnapshot GetDebuggerOwnershipSnapshot() => _ownership;

        public bool ReportDebuggerLifecycle(Guid debuggerSessionId, DebuggerLifecycleObservation state)
        {
            if (state == DebuggerLifecycleObservation.Terminated && _rejectFinalOwnershipTransition)
            {
                LastTerminatedTransitionAccepted = false;
                Observations.Add(state);
                return false;
            }

            var accepted = DebuggerOwnershipTransitionPolicy.TryApplyObservation(
                _ownership, _ownership.RuntimeSessionId, _ownership.RuntimeGeneration!.Value,
                _ownership.TerminalGeneration, _ownership.ProcessId, debuggerSessionId, state, out var next);
            if (accepted) _ownership = next;
            if (state == DebuggerLifecycleObservation.Terminated)
                LastTerminatedTransitionAccepted = accepted;
            Observations.Add(state);
            return accepted;
        }

        public Task<AuthoritativePsesExecutionReadinessSnapshot> GetEditorExecutionReadinessAsync(CancellationToken cancellationToken)
            => Task.FromResult(new AuthoritativePsesExecutionReadinessSnapshot(
                IsReady: true,
                DebugServerGeneration: 2,
                DebuggerContextActive: false,
                DebugExecutionActive: false,
                DebuggerStopped: false,
                DebugServerActive: true,
                ForegroundExecutionActive: false));
    }
}
