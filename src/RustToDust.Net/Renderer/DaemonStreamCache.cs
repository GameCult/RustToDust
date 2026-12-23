using System;
using System.Collections.Generic;
using RustToDust.Core;

namespace RustToDust.Net.Renderer
{
    /// <summary>
    /// Bounded LRU cache mapping <see cref="StreamId"/> to <see cref="SnapshotArenaSession"/>.
    /// Evicted streams are disposed immediately; subsequent deltas for an evicted stream return
    /// <c>false</c> so the daemon replies <see cref="RenderStatus.NeedKeyframe"/> and the client
    /// transparently resends a keyframe.
    /// </summary>
    public sealed class DaemonStreamCache : IDisposable
    {
        private sealed class CacheEntry
        {
            public StreamId StreamId { get; }
            public SnapshotArenaSession Session { get; }
            public LinkedListNode<StreamId> LruNode { get; }

            public CacheEntry(StreamId streamId, SnapshotArenaSession session, LinkedListNode<StreamId> lruNode)
            {
                StreamId = streamId;
                Session = session;
                LruNode = lruNode;
            }
        }

        private readonly int _maxStreams;
        private readonly Func<ArenaMapKind, SionMapData?>? _sharedSionMapProvider;
        private readonly Dictionary<StreamId, CacheEntry> _entries = new();
        private readonly LinkedList<StreamId> _lruOrder = new();
        private readonly object _gate = new();
        private bool _disposed;

        public DaemonStreamCache(
            int maxStreams = 16,
            Func<ArenaMapKind, SionMapData?>? sharedSionMapProvider = null)
        {
            if (maxStreams < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxStreams), maxStreams, "MaxStreams must be >= 1.");
            }
            _maxStreams = maxStreams;
            _sharedSionMapProvider = sharedSionMapProvider;
        }

        public int MaxStreams => _maxStreams;

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Count;
                }
            }
        }

        public bool ContainsStream(StreamId streamId)
        {
            lock (_gate)
            {
                return _entries.ContainsKey(streamId);
            }
        }

        public bool TryApplySnapshot(
            StreamId streamId,
            RenderMatchSnapshotDto snapshot,
            out SnapshotArenaSession? session,
            out bool appliedKeyframe)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (streamId.IsEmpty)
            {
                throw new ArgumentException("StreamId cannot be empty.", nameof(streamId));
            }

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (snapshot.Kind == RenderSnapshotKind.Keyframe)
                {
                    if (!_entries.TryGetValue(streamId, out CacheEntry? entry))
                    {
                        EvictIfAtCapacityLocked();
                        var created = new SnapshotArenaSession(_sharedSionMapProvider);
                        try
                        {
                            created.ApplySnapshot(snapshot);
                        }
                        catch
                        {
                            created.Dispose();
                            throw;
                        }

                        var node = _lruOrder.AddFirst(streamId);
                        entry = new CacheEntry(streamId, created, node);
                        _entries[streamId] = entry;
                    }
                    else
                    {
                        TouchLocked(entry);
                        entry.Session.ApplySnapshot(snapshot);
                    }

                    session = entry.Session;
                    appliedKeyframe = true;
                    return true;
                }

                // Delta path
                appliedKeyframe = false;
                if (!_entries.TryGetValue(streamId, out CacheEntry? existing))
                {
                    session = null;
                    return false;
                }

                TouchLocked(existing);
                bool ok = existing.Session.ApplySnapshot(snapshot);
                if (!ok)
                {
                    session = null;
                    return false;
                }

                session = existing.Session;
                return true;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                foreach (var entry in _entries.Values)
                {
                    entry.Session.Dispose();
                }
                _entries.Clear();
                _lruOrder.Clear();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                foreach (var entry in _entries.Values)
                {
                    entry.Session.Dispose();
                }
                _entries.Clear();
                _lruOrder.Clear();
            }
        }

        private void TouchLocked(CacheEntry entry)
        {
            if (_lruOrder.First != entry.LruNode)
            {
                _lruOrder.Remove(entry.LruNode);
                _lruOrder.AddFirst(entry.LruNode);
            }
        }

        private void EvictIfAtCapacityLocked()
        {
            while (_entries.Count >= _maxStreams && _lruOrder.Last is { } lruNode)
            {
                StreamId evictedId = lruNode.Value;
                _lruOrder.RemoveLast();
                if (_entries.Remove(evictedId, out CacheEntry? evicted))
                {
                    evicted.Session.Dispose();
                }
            }
        }
    }
}
