using System;
using System.Collections.Generic;
using System.Threading;

namespace Chalmers.ILL.OrderItems
{
    // Where FileOrderItemManager keeps changes made with doReindex=false until the call that
    // saves them. They belong to one logical flow - one HTTP request, one mail in the mail loop -
    // not to a thread: pooled threads are reused by the next request, and a thread-keyed batch
    // that was abandoned (the caller threw between two calls) used to stay behind for whoever ran
    // on that thread next, holding the order's lock for good.
    //
    // A scope is opened per request (Program.cs) and per mail in ChalmersOrderItemsMailSource.
    // Outside a scope (tests, startup seeding) the first change opens one for the current flow.
    // A batch also belongs to the thread that made it: a thread or task started from a flow
    // inherits the flow's AsyncLocal, and sharing one batch between threads would replay each
    // other's changes. Every chain in the app is synchronous, so this never splits a chain.
    // Changes left in a scope when it ends are simply dropped: nothing was saved and, since the
    // lock is only taken while saving, nothing is held.
    public static class OrderChanges
    {
        private static readonly AsyncLocal<Batch> _current = new AsyncLocal<Batch>();

        public static IDisposable NewScope()
        {
            var previous = _current.Value;
            _current.Value = new Batch();
            return new Restore(previous);
        }

        internal static Batch Current
        {
            get
            {
                var batch = _current.Value;
                if (batch == null || batch.OwnerThreadId != Environment.CurrentManagedThreadId)
                {
                    batch = new Batch();
                    _current.Value = batch;
                }
                return batch;
            }
        }

        // Keyed by owner as well as NodeId, so two managers (tests use one per scratch DataPath)
        // never see each other's changes.
        internal sealed class Batch
        {
            public readonly int OwnerThreadId = Environment.CurrentManagedThreadId;
            private readonly Dictionary<(object Owner, int NodeId), object> _pending = new Dictionary<(object, int), object>();

            public T Get<T>(object owner, int nodeId) where T : class
            {
                lock (_pending)
                {
                    return _pending.TryGetValue((owner, nodeId), out var value) ? (T)value : null;
                }
            }

            public void Set(object owner, int nodeId, object value)
            {
                lock (_pending)
                {
                    _pending[(owner, nodeId)] = value;
                }
            }

            public void Remove(object owner, int nodeId)
            {
                lock (_pending)
                {
                    _pending.Remove((owner, nodeId));
                }
            }
        }

        private sealed class Restore : IDisposable
        {
            private readonly Batch _previous;
            public Restore(Batch previous) { _previous = previous; }
            public void Dispose() => _current.Value = _previous;
        }
    }
}
