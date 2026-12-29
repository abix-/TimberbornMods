// TimberbotReadV2.ProjectionSnapshot.cs. The double-buffered snapshot of one entity collection.
//
// Part of TimberbotReadV2. It is a file of its own because it needs nothing from Unity or the game,
// so the unit tests can compile it.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Timberbot
{
    public partial class TimberbotReadV2
    {
        // =====================================================================
        // GENERIC SNAPSHOT PIPELINE
        // =====================================================================
        // ProjectionSnapshot manages the full lifecycle of an entity collection:
        //   1. HTTP reader calls RequestFresh() -> sets flag, blocks on ManualResetEvent
        //   2. Main thread ProcessPendingCapture() -> reads live state into buffer arrays
        //   3. Finalize thread publishes immutable Snapshot -> wakes all waiting readers
        //
        // Double-buffered: two Buffer objects (A and B) alternate. While one is being
        // captured, the other holds the last published snapshot for readers.
        //
        // Budget-aware: capture can pause mid-array and resume next frame. The main
        // thread tracks _captureIndex so it picks up where it left off.
        //
        // TDef  = static definition (id, name, coords). set once at entity add
        // TState = mutable state (workers, wellbeing). refreshed every snapshot
        // TDetail = expensive detail (inventory strings). only on full-detail requests
        internal sealed class ProjectionSnapshot<TDef, TState, TDetail>
            where TDef : class
            where TState : class, new()
            where TDetail : class, new()
        {
            public delegate TDef GetDefinition(int index);
            public delegate void RefreshState(TState state, int index);
            public delegate void RefreshDetail(TDetail detail, int index);
            public delegate void FinalizeBuffer(Buffer buffer, int count, bool fullDetail);

            private readonly object _lock = new object();
            private bool _refreshRequested;
            private bool _fullRequested;
            private readonly List<Waiter> _waiters = new List<Waiter>();
            private readonly Buffer _bufA = new Buffer();
            private readonly Buffer _bufB = new Buffer();
            private readonly Buffer _immediate = new Buffer();
            private Buffer _writeBuf;
            private Snapshot _published = Snapshot.Empty;
            // The input list can shrink between frames. The output rows already read
            // keep their positions, so the two indexes can diverge.
            private int _sourceIndex;
            private int _sequence;
            private bool _captureInProgress;
            private bool _finalizeInProgress;
            private Buffer _captureBuf;
            private int _captureCount;
            private int _captureIndex;
            private float _capturePublishedAt;
            private bool _captureFullDetail;
            private readonly List<Waiter> _activeWaiters = new List<Waiter>();
            private double _lastCaptureMs;
            private double _lastFinalizeMs;

            public ProjectionSnapshot()
            {
                _writeBuf = _bufA;
            }

            public int Sequence => _sequence;
            public int Count => _published.Count;
            public float PublishedAt => _published.PublishedAt;
            public Snapshot Current => _published;
            public double LastCaptureMs => _lastCaptureMs;
            public double LastFinalizeMs => _lastFinalizeMs;
            public int PendingWaiterCount { get { lock (_lock) return _waiters.Count + _activeWaiters.Count; } }
            public bool InFlight { get { lock (_lock) return _captureInProgress || _finalizeInProgress; } }

            // The game thread appends new entities, so the initial count keeps them
            // out of this capture. Removing a sampled entity shifts the next input
            // index left. Removing an unread entity shortens the output instead.
            public void OnRemoved(int index)
            {
                if (!_captureInProgress) return;
                if (index < _sourceIndex) _sourceIndex--;
                else if (index < _sourceIndex + _captureCount - _captureIndex)
                    _captureCount--;
            }

            public void ProcessPendingCapture(
                float now,
                int count,
                GetDefinition getDef,
                RefreshState refreshState,
                RefreshDetail refreshDetail,
                FinalizeBuffer finalizeBuffer,
                Action<Action> enqueueFinalize,
                Func<bool> budgetExceeded)
            {
                Buffer captureBuf;
                int captureCount;
                int startIndex;
                bool fullDetail;
                lock (_lock)
                {
                    if (_finalizeInProgress) return;
                    if (!_captureInProgress)
                    {
                        if (!_refreshRequested) return;
                        _refreshRequested = false;
                        _captureInProgress = true;
                        _captureBuf = _writeBuf;
                        _captureCount = count;
                        _captureIndex = 0;
                        _capturePublishedAt = now;
                        _captureFullDetail = _fullRequested;
                        _fullRequested = false;
                        _activeWaiters.Clear();
                        _activeWaiters.AddRange(_waiters);
                        _waiters.Clear();
                        _sourceIndex = 0;
                    }
                    captureBuf = _captureBuf;
                    captureCount = _captureCount;
                    startIndex = _captureIndex;
                    fullDetail = _captureFullDetail;
                }

                int i = startIndex;
                try
                {
                    var sw = Stopwatch.StartNew();
                    captureBuf.EnsureCapacity(captureCount);
                    for (; i < captureCount; i++)
                    {
                        // Read identity and values together. The same index in the other
                        // buffer, or even in the next frame, may refer to another entity.
                        captureBuf.Definitions[i] = getDef(_sourceIndex);
                        refreshState(captureBuf.States[i], _sourceIndex);
                        if (fullDetail)
                            refreshDetail?.Invoke(captureBuf.Details[i], _sourceIndex);
                        _sourceIndex++;
                        if (budgetExceeded())
                        {
                            i++;
                            break;
                        }
                    }

                    lock (_lock)
                    {
                        _lastCaptureMs = sw.Elapsed.TotalMilliseconds;
                        if (i < captureCount)
                        {
                            _captureIndex = i;
                            return;
                        }
                        _captureInProgress = false;
                        _finalizeInProgress = true;
                        _writeBuf = ReferenceEquals(captureBuf, _bufA) ? _bufB : _bufA;
                    }
                }
                catch (Exception ex)
                {
                    List<Waiter> wakeBatch;
                    lock (_lock)
                    {
                        _captureInProgress = false;
                        _finalizeInProgress = false;
                        _refreshRequested = false;
                        _fullRequested = false;
                        wakeBatch = new List<Waiter>(_activeWaiters);
                        wakeBatch.AddRange(_waiters);
                        _activeWaiters.Clear();
                        _waiters.Clear();
                    }
                    for (int wi = 0; wi < wakeBatch.Count; wi++)
                        wakeBatch[wi].Signal.Set();
                    TimberbotLog.Error("readv2.capture", ex);
                    return;
                }

                enqueueFinalize(() =>
                {
                    var finalizeSw = Stopwatch.StartNew();
                    finalizeBuffer?.Invoke(captureBuf, captureCount, fullDetail);
                    List<Waiter> wakeBatch;
                    lock (_lock)
                    {
                        _published = new Snapshot
                        {
                            Definitions = captureBuf.Definitions,
                            States = captureBuf.States,
                            Details = fullDetail ? captureBuf.Details : null,
                            Count = captureCount,
                            PublishedAt = _capturePublishedAt
                        };
                        _sequence++;
                        _lastFinalizeMs = finalizeSw.Elapsed.TotalMilliseconds;
                        _finalizeInProgress = false;
                        wakeBatch = new List<Waiter>(_activeWaiters);
                        _activeWaiters.Clear();
                    }
                    for (int wi = 0; wi < wakeBatch.Count; wi++)
                        wakeBatch[wi].Signal.Set();
                });
            }

            public Snapshot RequestFresh(bool fullDetail, int timeoutMs)
            {
                var waiter = new Waiter();
                lock (_lock)
                {
                    _refreshRequested = true;
                    if (fullDetail) _fullRequested = true;
                    _waiters.Add(waiter);
                }

                if (!waiter.Signal.Wait(timeoutMs))
                {
                    lock (_lock) _waiters.Remove(waiter);
                    throw new TimeoutException();
                }
                return _published;
            }

            public Snapshot PublishNow(float now, int count, GetDefinition getDef, RefreshState refreshState, RefreshDetail refreshDetail = null, FinalizeBuffer finalizeBuffer = null)
            {
                // Placement can query the game between two frames of an HTTP capture.
                // Neither the partially filled nor the published buffer is free then.
                bool isolated = InFlight;
                var buf = isolated ? _immediate : _writeBuf;
                var captureSw = Stopwatch.StartNew();
                buf.EnsureCapacity(count);

                for (int i = 0; i < count; i++)
                {
                    buf.Definitions[i] = getDef(i);
                    refreshState(buf.States[i], i);
                    refreshDetail?.Invoke(buf.Details[i], i);
                }
                _lastCaptureMs = captureSw.Elapsed.TotalMilliseconds;
                var finalizeSw = Stopwatch.StartNew();
                finalizeBuffer?.Invoke(buf, count, refreshDetail != null);
                _lastFinalizeMs = finalizeSw.Elapsed.TotalMilliseconds;

                var snapshot = new Snapshot
                {
                    Definitions = buf.Definitions,
                    States = buf.States,
                    Details = refreshDetail != null ? buf.Details : null,
                    Count = count,
                    PublishedAt = now
                };
                if (isolated) return snapshot;
                _published = snapshot;
                _sequence++;
                _writeBuf = ReferenceEquals(buf, _bufA) ? _bufB : _bufA;
                return snapshot;
            }

            public sealed class Snapshot
            {
                public static readonly Snapshot Empty = new Snapshot
                {
                    Definitions = Array.Empty<TDef>(),
                    States = Array.Empty<TState>(),
                    Details = null,
                    Count = 0,
                    PublishedAt = 0f
                };

                public TDef[] Definitions;
                public TState[] States;
                public TDetail[] Details;
                public int Count;
                public float PublishedAt;
            }

            private sealed class Waiter
            {
                public readonly ManualResetEventSlim Signal = new ManualResetEventSlim(false);
            }

            internal sealed class Buffer
            {
                public TDef[] Definitions = Array.Empty<TDef>();
                public TState[] States = Array.Empty<TState>();
                public TDetail[] Details = Array.Empty<TDetail>();
                public int Length;

                public void EnsureCapacity(int count)
                {
                    if (count <= States.Length) { Length = count; return; }
                    int capacity = Math.Max(count, States.Length * 2);
                    var newDefs = new TDef[capacity];
                    var newStates = new TState[capacity];
                    var newDetails = new TDetail[capacity];
                    int copyCount = Math.Min(Length, count);
                    Array.Copy(Definitions, newDefs, copyCount);
                    Array.Copy(States, newStates, copyCount);
                    Array.Copy(Details, newDetails, copyCount);
                    for (int i = copyCount; i < capacity; i++)
                    {
                        newStates[i] = new TState();
                        newDetails[i] = new TDetail();
                    }
                    Definitions = newDefs;
                    States = newStates;
                    Details = newDetails;
                    Length = count;
                }
            }
        }
    }
}
