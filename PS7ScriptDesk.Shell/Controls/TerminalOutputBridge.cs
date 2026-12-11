using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Shell.Controls
{
    /// <summary>
    /// Provides bounded, ordered output flow control between the terminal transport and xterm.js.
    /// A batch remains counted against the limit until xterm.js acknowledges that it has rendered it.
    /// </summary>
    internal sealed class TerminalOutputFlowController
    {
        public const int DefaultMaximumPendingCharacters = 512 * 1024;
        public const int DefaultMaximumBatchCharacters = 32 * 1024;
        public static readonly TimeSpan AcknowledgmentTimeout = TimeSpan.FromSeconds(5);

        public static bool HasAcknowledgmentTimedOut(TimeSpan elapsed) => elapsed >= AcknowledgmentTimeout;

        private readonly object _syncRoot = new();
        private readonly LinkedList<string> _pendingChunks = new();
        private readonly int _maximumPendingCharacters;
        private readonly int _maximumBatchCharacters;
        private bool _rendererReady;
        private bool _rendererUnavailable;
        private bool _flushScheduled;
        private int? _activeGeneration;
        private long _nextSequence;
        private TerminalOutputBatch? _inFlightBatch;
        private int _pendingCharacters;
        private TaskCompletionSource<bool> _capacityChanged = CreateCapacitySignal();

        public TerminalOutputFlowController(
            int maximumPendingCharacters = DefaultMaximumPendingCharacters,
            int maximumBatchCharacters = DefaultMaximumBatchCharacters)
        {
            if (maximumPendingCharacters <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maximumPendingCharacters));
            }

            if (maximumBatchCharacters <= 0 || maximumBatchCharacters > maximumPendingCharacters)
            {
                throw new ArgumentOutOfRangeException(nameof(maximumBatchCharacters));
            }

            _maximumPendingCharacters = maximumPendingCharacters;
            _maximumBatchCharacters = maximumBatchCharacters;
        }

        public int? ActiveGeneration
        {
            get
            {
                lock (_syncRoot)
                {
                    return _activeGeneration;
                }
            }
        }

        public bool HasOutstandingOutput
        {
            get
            {
                lock (_syncRoot)
                {
                    return _pendingCharacters > 0 || _inFlightBatch is not null;
                }
            }
        }

        public int PendingCharacters
        {
            get { lock (_syncRoot) return _pendingCharacters; }
        }

        public bool HasCapacity(int generation, int characterCount)
        {
            lock (_syncRoot)
            {
                return _activeGeneration == generation &&
                    !_rendererUnavailable &&
                    characterCount <= _maximumPendingCharacters - _pendingCharacters;
            }
        }

        public TerminalOutputGenerationInvalidationResult ActivateGeneration(int generation)
        {
            lock (_syncRoot)
            {
                if (_activeGeneration == generation)
                {
                    return default;
                }

                var discardedCharacters = DiscardAllOutput();
                _activeGeneration = generation;
                SignalCapacityChanged();
                return new TerminalOutputGenerationInvalidationResult(generation, discardedCharacters);
            }
        }

        public TerminalOutputGenerationInvalidationResult InvalidateGeneration(int generation)
        {
            lock (_syncRoot)
            {
                if (_activeGeneration != generation)
                {
                    return default;
                }

                var discardedCharacters = DiscardAllOutput();
                _activeGeneration = null;
                SignalCapacityChanged();
                return new TerminalOutputGenerationInvalidationResult(generation, discardedCharacters);
            }
        }

        public TerminalOutputEnqueueResult Enqueue(int generation, string data)
        {
            if (string.IsNullOrEmpty(data))
            {
                return default;
            }

            lock (_syncRoot)
            {
                if (_rendererUnavailable)
                {
                    return new TerminalOutputEnqueueResult(
                        ScheduleFlush: false,
                        AcceptedCharacters: 0,
                        DroppedCharacters: data.Length,
                        PendingCharacters: _pendingCharacters);
                }

                if (_activeGeneration != generation)
                {
                    return new TerminalOutputEnqueueResult(
                        ScheduleFlush: false,
                        AcceptedCharacters: 0,
                        DroppedCharacters: 0,
                        PendingCharacters: _pendingCharacters,
                        RejectedStaleCharacters: data.Length);
                }

                if (data.Length > _maximumPendingCharacters - _pendingCharacters)
                {
                    return new TerminalOutputEnqueueResult(
                        ScheduleFlush: false,
                        AcceptedCharacters: 0,
                        DroppedCharacters: data.Length,
                        PendingCharacters: _pendingCharacters);
                }

                _pendingChunks.AddLast(data);
                _pendingCharacters += data.Length;
                return new TerminalOutputEnqueueResult(
                    ScheduleFlush: TryScheduleFlush(),
                    AcceptedCharacters: data.Length,
                    DroppedCharacters: 0,
                    PendingCharacters: _pendingCharacters);
            }
        }

        /// <summary>Waits until an existing xterm-accounted queue has room for a chunk.</summary>
        public async Task<bool> WaitForCapacityAsync(
            int generation,
            int characterCount,
            CancellationToken cancellationToken = default)
        {
            if (characterCount < 0 || characterCount > _maximumPendingCharacters)
            {
                throw new ArgumentOutOfRangeException(nameof(characterCount));
            }

            while (true)
            {
                Task signal;
                lock (_syncRoot)
                {
                    if (_activeGeneration != generation || _rendererUnavailable)
                    {
                        return false;
                    }

                    if (characterCount <= _maximumPendingCharacters - _pendingCharacters)
                    {
                        return true;
                    }

                    signal = _capacityChanged.Task;
                }

                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public bool SetRendererReady()
        {
            lock (_syncRoot)
            {
                if (_rendererUnavailable)
                {
                    return false;
                }

                _rendererReady = true;
                return TryScheduleFlush();
            }
        }

        /// <summary>
        /// Re-opens delivery after the visual renderer has been replaced. The terminal
        /// session owns the output stream; a WebView2 instance is only a renderer.
        /// </summary>
        public void RestoreRenderer()
        {
            lock (_syncRoot)
            {
                _rendererUnavailable = false;
                _rendererReady = false;
                _flushScheduled = false;
                // Pending and in-flight characters are both represented in
                // _pendingCharacters. The caller rebuilds this queue from persistent
                // session history immediately after restoration, so discard the old
                // renderer's queue as one unit and wake capacity waiters.
                DiscardAllOutput();
                SignalCapacityChanged();
            }
        }

        public bool HasInFlightBatch
        {
            get { lock (_syncRoot) return _inFlightBatch is not null; }
        }

        /// <summary>
        /// Permanently disables renderer delivery for this controller lifetime and discards
        /// any output that can no longer be rendered after terminal bootstrap failure.
        /// </summary>
        public TerminalOutputRendererUnavailableResult MarkRendererUnavailable()
        {
            lock (_syncRoot)
            {
                _rendererUnavailable = true;
                _rendererReady = false;
                var discardedCharacters = DiscardAllOutput();
                SignalCapacityChanged();
                return new TerminalOutputRendererUnavailableResult(discardedCharacters);
            }
        }

        public TerminalOutputBatch? TryBeginDelivery()
        {
            lock (_syncRoot)
            {
                _flushScheduled = false;
                if (!_rendererReady || _inFlightBatch is not null || _pendingChunks.Count == 0)
                {
                    return null;
                }

                var batch = new StringBuilder(Math.Min(_pendingCharacters, _maximumBatchCharacters));
                while (_pendingChunks.Count > 0 && batch.Length < _maximumBatchCharacters)
                {
                    var chunk = _pendingChunks.First!.Value;
                    var available = _maximumBatchCharacters - batch.Length;
                    if (chunk.Length <= available)
                    {
                        batch.Append(chunk);
                        _pendingChunks.RemoveFirst();
                    }
                    else
                    {
                        var take = available;
                        if (take > 0 && char.IsHighSurrogate(chunk[take - 1]) &&
                            take < chunk.Length && char.IsLowSurrogate(chunk[take]))
                        {
                            take--;
                        }

                        if (take == 0 && batch.Length == 0 && available == 1 &&
                            chunk.Length >= 2 && char.IsHighSurrogate(chunk[0]) && char.IsLowSurrogate(chunk[1]))
                        {
                            take = 2;
                        }

                        if (take == 0)
                        {
                            break;
                        }

                        batch.Append(chunk, 0, take);
                        _pendingChunks.First!.Value = chunk[take..];
                    }
                }

                if (batch.Length > 0 && char.IsHighSurrogate(batch[^1]) &&
                    _pendingChunks.First is { } nextChunk && nextChunk.Value.Length > 0 &&
                    char.IsLowSurrogate(nextChunk.Value[0]))
                {
                    batch.Append(nextChunk.Value[0]);
                    if (nextChunk.Value.Length == 1)
                    {
                        _pendingChunks.RemoveFirst();
                    }
                    else
                    {
                        nextChunk.Value = nextChunk.Value[1..];
                    }
                }

                if (batch.Length == 0)
                {
                    return null;
                }

                if (_activeGeneration is not { } generation)
                {
                    return null;
                }

                var outputBatch = new TerminalOutputBatch(generation, ++_nextSequence, batch.ToString());
                _inFlightBatch = outputBatch;
                return outputBatch;
            }
        }

        public bool Acknowledge(int generation, long sequence)
        {
            lock (_syncRoot)
            {
                if (_activeGeneration != generation || _inFlightBatch is not { } batch ||
                    batch.Generation != generation || batch.Sequence != sequence)
                {
                    return false;
                }

                _pendingCharacters -= batch.Data.Length;
                _inFlightBatch = null;
                SignalCapacityChanged();
                return TryScheduleFlush();
            }
        }

        public int DiscardInFlight(int generation, long sequence)
        {
            lock (_syncRoot)
            {
                if (_activeGeneration != generation || _inFlightBatch is not { } batch ||
                    batch.Generation != generation || batch.Sequence != sequence)
                {
                    return 0;
                }

                _pendingCharacters -= batch.Data.Length;
                _inFlightBatch = null;
                SignalCapacityChanged();
                return batch.Data.Length;
            }
        }

        private bool TryScheduleFlush()
        {
            if (!_rendererReady || _inFlightBatch is not null || _pendingChunks.Count == 0 || _flushScheduled)
            {
                return false;
            }

            _flushScheduled = true;
            return true;
        }

        private int DiscardAllOutput()
        {
            var discardedCharacters = _pendingCharacters;
            _pendingChunks.Clear();
            _pendingCharacters = 0;
            _inFlightBatch = null;
            _flushScheduled = false;
            return discardedCharacters;
        }

        private void SignalCapacityChanged()
        {
            var previous = _capacityChanged;
            _capacityChanged = CreateCapacitySignal();
            previous.TrySetResult(true);
        }

        private static TaskCompletionSource<bool> CreateCapacitySignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal enum TerminalRendererRecoveryPhase
    {
        NoRenderer,
        Ready,
        ReplacementPending,
        ReplayingHistory
    }

    /// <summary>
    /// Reentrant renderer-recovery state. Renderer generations are disposable; recovery
    /// cycles are monotonic and replay completion is distinct from replay scheduling.
    /// </summary>
    internal sealed class TerminalRendererRecoveryStateMachine
    {
        private readonly object _syncRoot = new();
        private TerminalRendererRecoveryPhase _phase = TerminalRendererRecoveryPhase.NoRenderer;
        private int _rendererGeneration;
        private long _cycle;

        public TerminalRendererRecoveryPhase Phase { get { lock (_syncRoot) return _phase; } }
        public int RendererGeneration { get { lock (_syncRoot) return _rendererGeneration; } }
        public long Cycle { get { lock (_syncRoot) return _cycle; } }
        public bool ReplacementPending => Phase is TerminalRendererRecoveryPhase.ReplacementPending or TerminalRendererRecoveryPhase.ReplayingHistory;
        public bool ReplayPending => Phase == TerminalRendererRecoveryPhase.ReplayingHistory;

        public void RendererCreated(int rendererGeneration)
        {
            lock (_syncRoot)
            {
                if (rendererGeneration <= _rendererGeneration)
                    throw new InvalidOperationException("Renderer generations must increase monotonically.");
                _rendererGeneration = rendererGeneration;
            }
        }

        public void RendererRetired(int rendererGeneration)
        {
            lock (_syncRoot)
            {
                if (rendererGeneration != _rendererGeneration) return;
                _cycle++;
                _phase = TerminalRendererRecoveryPhase.ReplacementPending;
            }
        }

        public bool RendererReady(int rendererGeneration)
        {
            lock (_syncRoot)
            {
                if (rendererGeneration != _rendererGeneration) return false;
                if (_phase == TerminalRendererRecoveryPhase.ReplacementPending)
                {
                    _phase = TerminalRendererRecoveryPhase.ReplayingHistory;
                    return true;
                }
                if (_phase == TerminalRendererRecoveryPhase.NoRenderer)
                    _phase = TerminalRendererRecoveryPhase.Ready;
                return false;
            }
        }

        public bool ReplayCompleted(int rendererGeneration)
        {
            lock (_syncRoot)
            {
                if (rendererGeneration != _rendererGeneration || _phase != TerminalRendererRecoveryPhase.ReplayingHistory)
                    return false;
                _phase = TerminalRendererRecoveryPhase.Ready;
                return true;
            }
        }
    }

    /// <summary>
    /// Bounded, session-owned VT output history used to hydrate a replacement renderer.
    /// It deliberately stores the filtered VT stream rather than rendered pixels or a
    /// renderer-specific buffer, so resize/layout and WebView2 lifetime cannot own it.
    /// </summary>
    internal sealed class TerminalPersistentOutputHistory
    {
        public const int DefaultMaximumCharacters = 480 * 1024;

        private readonly object _syncRoot = new();
        private readonly LinkedList<string> _chunks = new();
        private readonly int _maximumCharacters;
        private int _characterCount;
        private int? _generation;

        public TerminalPersistentOutputHistory(int maximumCharacters = DefaultMaximumCharacters)
        {
            if (maximumCharacters <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maximumCharacters));
            }

            _maximumCharacters = maximumCharacters;
        }

        public int CharacterCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _characterCount;
                }
            }
        }

        public void ActivateGeneration(int generation)
        {
            lock (_syncRoot)
            {
                _generation = generation;
                _chunks.Clear();
                _characterCount = 0;
            }
        }

        public void InvalidateGeneration(int generation)
        {
            lock (_syncRoot)
            {
                if (_generation != generation)
                {
                    return;
                }

                _generation = null;
                _chunks.Clear();
                _characterCount = 0;
            }
        }

        public bool Append(int generation, string data)
        {
            if (string.IsNullOrEmpty(data))
            {
                return false;
            }

            lock (_syncRoot)
            {
                if (_generation != generation)
                {
                    return false;
                }

                if (data.Length > _maximumCharacters)
                {
                    data = data[^_maximumCharacters..];
                    if (data.Length > 0 && char.IsLowSurrogate(data[0]))
                    {
                        data = data[1..];
                    }
                }

                if (_chunks.Last is { } previous && previous.Value.Length > 0 && data.Length > 0 &&
                    char.IsHighSurrogate(previous.Value[^1]) && char.IsLowSurrogate(data[0]))
                {
                    previous.Value += data[0];
                    _characterCount++;
                    data = data[1..];
                }

                if (data.Length == 0)
                {
                    return true;
                }

                _chunks.AddLast(data);
                _characterCount += data.Length;
                while (_characterCount > _maximumCharacters && _chunks.First is not null)
                {
                    var first = _chunks.First.Value;
                    var excess = _characterCount - _maximumCharacters;
                    if (first.Length <= excess)
                    {
                        _chunks.RemoveFirst();
                        _characterCount -= first.Length;
                    }
                    else
                    {
                        var remove = excess;
                        if (remove < first.Length && char.IsLowSurrogate(first[remove]) && remove > 0 &&
                            char.IsHighSurrogate(first[remove - 1]))
                        {
                            remove++;
                        }

                        _chunks.First.Value = first[remove..];
                        _characterCount -= remove;
                    }
                }

                return true;
            }
        }

        public IReadOnlyList<string> Snapshot(int generation)
        {
            lock (_syncRoot)
            {
                return _generation == generation
                    ? _chunks.ToArray()
                    : Array.Empty<string>();
            }
        }
    }

    internal readonly record struct TerminalOutputEnqueueResult(
        bool ScheduleFlush,
        int AcceptedCharacters,
        int DroppedCharacters,
        int PendingCharacters,
        int RejectedStaleCharacters = 0);

    internal readonly record struct TerminalOutputGenerationInvalidationResult(int Generation, int DiscardedCharacters);

    internal readonly record struct TerminalOutputRendererUnavailableResult(int DiscardedCharacters);

    internal readonly record struct TerminalOutputBatch(int Generation, long Sequence, string Data);

    /// <summary>
    /// Holds renderer-visible terminal bytes while ConPTY has been resized and xterm.js
    /// has not yet acknowledged the matching grid commit. The coordinator never waits on
    /// WebView2 and releases accepted chunks in their original order exactly once.
    /// </summary>
    internal sealed class TerminalResizeOutputBarrier
    {
        public const int DefaultMaximumBufferedCharacters = 256 * 1024;
        public const int DefaultMaximumBufferedChunks = 256;
        public static readonly TimeSpan DefaultMaximumDuration = TimeSpan.FromSeconds(2);

        private readonly object _syncRoot = new();
        private readonly int _maximumBufferedCharacters;
        private readonly int _maximumBufferedChunks;
        private readonly TimeSpan _maximumDuration;
        private ResizeTransaction? _active;
        private TaskCompletionSource<bool> _releaseChanged = CreateReleaseSignal();
        private long _nextDiagnosticInsertionId;
        private long _nextDiagnosticReleaseId;

        public TerminalResizeOutputBarrier(
            int maximumBufferedCharacters = DefaultMaximumBufferedCharacters,
            int maximumBufferedChunks = DefaultMaximumBufferedChunks,
            TimeSpan? maximumDuration = null)
        {
            if (maximumBufferedCharacters <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maximumBufferedCharacters));
            }

            if (maximumBufferedChunks <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maximumBufferedChunks));
            }

            var duration = maximumDuration ?? DefaultMaximumDuration;
            if (duration <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(maximumDuration));
            }

            _maximumBufferedCharacters = maximumBufferedCharacters;
            _maximumBufferedChunks = maximumBufferedChunks;
            _maximumDuration = duration;
        }

        public bool IsActive
        {
            get
            {
                lock (_syncRoot)
                {
                    return _active is not null;
                }
            }
        }

        public async Task<bool> WaitForReleaseAsync(
            int rendererGeneration,
            int terminalSessionGeneration,
            CancellationToken cancellationToken = default)
        {
            while (true)
            {
                Task releaseChanged;
                lock (_syncRoot)
                {
                    if (_active is null)
                    {
                        return true;
                    }

                    if (_active.RendererGeneration != rendererGeneration ||
                        _active.TerminalSessionGeneration != terminalSessionGeneration)
                    {
                        return false;
                    }

                    releaseChanged = _releaseChanged.Task;
                }

                await releaseChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public TerminalResizeBarrierBeginResult Begin(
            int rendererGeneration,
            int terminalSessionGeneration,
            long resizeGeneration,
            int columns,
            int rows,
            DateTimeOffset? startedAt = null)
        {
            lock (_syncRoot)
            {
                if (_active is not null)
                {
                    return new TerminalResizeBarrierBeginResult(false, "resize-active");
                }

                _active = new ResizeTransaction(
                    rendererGeneration,
                    terminalSessionGeneration,
                    resizeGeneration,
                    columns,
                    rows,
                    startedAt ?? DateTimeOffset.UtcNow);
                return new TerminalResizeBarrierBeginResult(true, "started");
            }
        }

        public TerminalResizeBarrierCaptureResult Capture(
            int rendererGeneration,
            int terminalSessionGeneration,
            string source,
            string data,
            DateTimeOffset? observedAt = null)
        {
            if (string.IsNullOrEmpty(data))
            {
                return new TerminalResizeBarrierCaptureResult(TerminalResizeBarrierCaptureStatus.Empty, 0, 0);
            }

            lock (_syncRoot)
            {
                if (_active is null)
                {
                    return new TerminalResizeBarrierCaptureResult(TerminalResizeBarrierCaptureStatus.NotActive, 0, 0);
                }

                if (_active.RendererGeneration != rendererGeneration ||
                    _active.TerminalSessionGeneration != terminalSessionGeneration)
                {
                    return new TerminalResizeBarrierCaptureResult(TerminalResizeBarrierCaptureStatus.Stale, 0, _active.BufferedCharacters);
                }

                if ((observedAt ?? DateTimeOffset.UtcNow) - _active.StartedAt > _maximumDuration ||
                    _active.BufferedChunks >= _maximumBufferedChunks ||
                    data.Length > _maximumBufferedCharacters - _active.BufferedCharacters)
                {
                    return new TerminalResizeBarrierCaptureResult(
                        TerminalResizeBarrierCaptureStatus.BoundedLimitExceeded,
                        0,
                        _active.BufferedCharacters);
                }

                var buffered = new TerminalResizeBufferedOutput(terminalSessionGeneration, source, data)
                {
                    DiagnosticInsertionId = ResizeForensicsTrace.Enabled ? Interlocked.Increment(ref _nextDiagnosticInsertionId) : 0
                };
                _active.Chunks.Add(buffered);
                _active.BufferedCharacters += data.Length;
                ResizeForensicsTrace.RecordBarrier(
                    "ResizeBarrierInsert",
                    terminalSessionGeneration,
                    buffered.DiagnosticInsertionId,
                    0,
                    data,
                    _active.ResizeGeneration);
                return new TerminalResizeBarrierCaptureResult(
                    TerminalResizeBarrierCaptureStatus.Buffered,
                    data.Length,
                    _active.BufferedCharacters);
            }
        }

        public TerminalResizeBarrierAcknowledgementResult Acknowledge(
            int rendererGeneration,
            int terminalSessionGeneration,
            long resizeGeneration,
            int actualColumns,
            int actualRows)
        {
            lock (_syncRoot)
            {
                if (_active is null)
                {
                    return TerminalResizeBarrierAcknowledgementResult.Rejected("no-active-resize");
                }

                if (_active.RendererGeneration != rendererGeneration ||
                    _active.TerminalSessionGeneration != terminalSessionGeneration ||
                    _active.ResizeGeneration != resizeGeneration ||
                    _active.Columns != actualColumns ||
                    _active.Rows != actualRows)
                {
                    return TerminalResizeBarrierAcknowledgementResult.Rejected("stale-or-mismatched-ack");
                }

                var releaseId = ResizeForensicsTrace.Enabled ? Interlocked.Increment(ref _nextDiagnosticReleaseId) : 0;
                var released = _active.Chunks.ToArray();
                foreach (var buffered in released)
                {
                    ResizeForensicsTrace.RecordBarrier(
                        "ResizeBarrierRelease",
                        terminalSessionGeneration,
                        buffered.DiagnosticInsertionId,
                        releaseId,
                        buffered.Data,
                        _active.ResizeGeneration);
                }
                var result = new TerminalResizeBarrierAcknowledgementResult(
                    Accepted: true,
                    Reason: "acknowledged",
                    ReleasedOutput: released,
                    BufferedCharacters: _active.BufferedCharacters);
                _active = null;
                SignalReleaseChanged();
                return result;
            }
        }

        public TerminalResizeBarrierExpirationResult Expire(DateTimeOffset? now = null)
        {
            lock (_syncRoot)
            {
                if (_active is null || (now ?? DateTimeOffset.UtcNow) - _active.StartedAt <= _maximumDuration)
                {
                    return new TerminalResizeBarrierExpirationResult(false, 0, 0);
                }

                return new TerminalResizeBarrierExpirationResult(
                    true,
                    _active.BufferedCharacters,
                    _active.BufferedChunks);
            }
        }

        public TerminalResizeBarrierCancellationResult Cancel()
        {
            lock (_syncRoot)
            {
                if (_active is null)
                {
                    return new TerminalResizeBarrierCancellationResult(0, 0, Array.Empty<TerminalResizeBufferedOutput>());
                }

                var result = new TerminalResizeBarrierCancellationResult(
                    _active.BufferedCharacters,
                    _active.BufferedChunks,
                    _active.Chunks.ToArray());
                _active = null;
                SignalReleaseChanged();
                return result;
            }
        }

        private static TaskCompletionSource<bool> CreateReleaseSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private void SignalReleaseChanged()
        {
            var previous = _releaseChanged;
            _releaseChanged = CreateReleaseSignal();
            previous.TrySetResult(true);
        }

        private sealed class ResizeTransaction
        {
            public ResizeTransaction(
                int rendererGeneration,
                int terminalSessionGeneration,
                long resizeGeneration,
                int columns,
                int rows,
                DateTimeOffset startedAt)
            {
                RendererGeneration = rendererGeneration;
                TerminalSessionGeneration = terminalSessionGeneration;
                ResizeGeneration = resizeGeneration;
                Columns = columns;
                Rows = rows;
                StartedAt = startedAt;
            }

            public int RendererGeneration { get; }
            public int TerminalSessionGeneration { get; }
            public long ResizeGeneration { get; }
            public int Columns { get; }
            public int Rows { get; }
            public DateTimeOffset StartedAt { get; }
            public List<TerminalResizeBufferedOutput> Chunks { get; } = new();
            public int BufferedCharacters { get; set; }
            public int BufferedChunks => Chunks.Count;
        }
    }

    internal readonly record struct TerminalResizeBarrierBeginResult(bool Accepted, string Reason);

    internal enum TerminalResizeBarrierCaptureStatus
    {
        Empty,
        NotActive,
        Stale,
        Buffered,
        BoundedLimitExceeded
    }

    internal readonly record struct TerminalResizeBarrierCaptureResult(
        TerminalResizeBarrierCaptureStatus Status,
        int BufferedCharacters,
        int TotalBufferedCharacters);

    internal readonly record struct TerminalResizeBufferedOutput(
        int TerminalSessionGeneration,
        string Source,
        string Data)
    {
        public long DiagnosticInsertionId { get; init; }
    }

    internal readonly record struct TerminalResizeBarrierAcknowledgementResult(
        bool Accepted,
        string Reason,
        IReadOnlyList<TerminalResizeBufferedOutput> ReleasedOutput,
        int BufferedCharacters)
    {
        public static TerminalResizeBarrierAcknowledgementResult Rejected(string reason) =>
            new(false, reason, Array.Empty<TerminalResizeBufferedOutput>(), 0);
    }

    internal readonly record struct TerminalResizeBarrierExpirationResult(
        bool Expired,
        int BufferedCharacters,
        int BufferedChunks);

    internal readonly record struct TerminalResizeBarrierCancellationResult(
        int BufferedCharacters,
        int BufferedChunks,
        IReadOnlyList<TerminalResizeBufferedOutput> ReleasedOutput);

    internal sealed class TerminalRendererBridge
    {
        private readonly TerminalOutputFlowController _flowController;
        private readonly object _syncRoot = new();
        private int _rendererGeneration;
        private TerminalRendererLifecycle _lifecycle = TerminalRendererLifecycle.Unavailable;

        public TerminalRendererBridge(TerminalOutputFlowController? flowController = null)
        {
            _flowController = flowController ?? new TerminalOutputFlowController();
        }

        public int RendererGeneration
        {
            get
            {
                lock (_syncRoot)
                {
                    return _rendererGeneration;
                }
            }
        }

        public TerminalRendererLifecycle Lifecycle
        {
            get
            {
                lock (_syncRoot)
                {
                    return _lifecycle;
                }
            }
        }

        public TerminalOutputGenerationInvalidationResult StartRenderer(int rendererGeneration)
        {
            lock (_syncRoot)
            {
                if (rendererGeneration < _rendererGeneration)
                {
                    return default;
                }

                _rendererGeneration = rendererGeneration;
                _lifecycle = TerminalRendererLifecycle.Starting;
                return _flowController.ActivateGeneration(rendererGeneration);
            }
        }

        public bool MarkRendererReady(int rendererGeneration)
        {
            lock (_syncRoot)
            {
                if (rendererGeneration != _rendererGeneration ||
                    _lifecycle is TerminalRendererLifecycle.Failed or TerminalRendererLifecycle.Retired)
                {
                    return false;
                }

                _lifecycle = TerminalRendererLifecycle.Ready;
                return _flowController.SetRendererReady();
            }
        }

        public TerminalOutputRendererUnavailableResult MarkRendererUnavailable(int rendererGeneration)
        {
            lock (_syncRoot)
            {
                if (rendererGeneration != _rendererGeneration)
                {
                    return default;
                }

                _lifecycle = TerminalRendererLifecycle.Failed;
                return _flowController.MarkRendererUnavailable();
            }
        }

        public TerminalOutputEnqueueResult Submit(TerminalOutputEnvelope envelope)
        {
            if (envelope.Source == TerminalOutputSource.StructuredEditor &&
                TerminalOutputMultiplexer.ContainsPrivateProtocol(envelope.Payload))
            {
                throw new InvalidOperationException("Structured editor output contains private ScriptDesk terminal protocol.");
            }

            lock (_syncRoot)
            {
                if (envelope.RendererGeneration != _rendererGeneration)
                {
                    return new TerminalOutputEnqueueResult(
                        ScheduleFlush: false,
                        AcceptedCharacters: 0,
                        DroppedCharacters: 0,
                        PendingCharacters: 0,
                        RejectedStaleCharacters: envelope.Payload?.Length ?? 0);
                }

                return _flowController.Enqueue(envelope.RendererGeneration, envelope.Payload);
            }
        }

        public TerminalOutputBatch? TryBeginDelivery() => _flowController.TryBeginDelivery();

        public bool Acknowledge(int rendererGeneration, long sequence)
        {
            lock (_syncRoot)
            {
                if (rendererGeneration != _rendererGeneration)
                {
                    return false;
                }

                return _flowController.Acknowledge(rendererGeneration, sequence);
            }
        }
    }

    internal static class TerminalWebMessageSerializer
    {
        public static string SerializeOutput(
            int generation,
            long sequence,
            string data,
            int rendererGeneration = 0,
            long submissionId = 0,
            bool resizeAdjacent = false,
            long resizeGeneration = 0,
            double resizeElapsedMilliseconds = 0,
            string? hostControlSummary = null,
            bool markerCandidate = false)
        {
            var safeData = data ?? string.Empty;
            var controlSummary = hostControlSummary ??
                TerminalOutputControlClassifier.Summarize(safeData).ToDiagnosticString();
            return JsonSerializer.Serialize(new
            {
                type = "output_b64",
                generation,
                sequence,
                rendererGeneration,
                submissionId,
                resizeAdjacent,
                resizeGeneration,
                resizeElapsedMilliseconds,
                outputCharacterLength = safeData.Length,
                hostControlSummary = controlSummary,
                markerCandidate,
                resizeForensicsEnabled = ResizeForensicsTrace.Enabled,
                contentOmitted = true,
                data = Convert.ToBase64String(Encoding.UTF8.GetBytes(safeData))
            });
        }

        public static string SerializeResizeCommit(
            int rendererGeneration,
            int terminalSessionGeneration,
            long resizeGeneration,
            int columns,
            int rows)
        {
            return JsonSerializer.Serialize(new
            {
                type = "resize_commit",
                rendererGeneration,
                terminalSessionGeneration,
                resizeGeneration,
                cols = columns,
                rows
            });
        }

        public static string SerializePromptBoundary(int terminalSessionGeneration)
        {
            return JsonSerializer.Serialize(new
            {
                type = "prompt_boundary",
                generation = terminalSessionGeneration,
                contentOmitted = true
            });
        }

        public static string Serialize(string type, string data)
        {
            return type switch
            {
                "output" => SerializeOutput(0, 0, data),
                "clear" or "focus" => JsonSerializer.Serialize(new { type }),
                _ => JsonSerializer.Serialize(new { type, data })
            };
        }
    }
}
