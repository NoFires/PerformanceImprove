using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace WrathDeferredNpcViews
{
    internal sealed class WeakWorkSet<T> where T : class
    {
        internal sealed class State
        {
            internal readonly WeakReference<T> Target;
            internal bool Done;
            internal bool UrgentRetryUsed;
            internal int Failures;
            internal double RetryAt;
            internal State(T target) { Target = new WeakReference<T>(target); }
            internal bool Ready(double now, bool urgent) => !Done && (now >= RetryAt || (urgent && !UrgentRetryUsed));
        }
        private readonly ConditionalWeakTable<T, State> states = new ConditionalWeakTable<T, State>();
        private readonly List<State> pending = new List<State>();
        private readonly int capacity;
        internal WeakWorkSet(int capacity) { this.capacity = capacity; }
        internal bool Add(T item)
        {
            if (states.TryGetValue(item, out _)) return false;
            if (!HasCapacity) return false;
            var state = new State(item);
            states.Add(item, state);
            pending.Add(state);
            return true;
        }
        internal bool Contains(T item) => MayHavePending && item != null && states.TryGetValue(item, out var s) && !s.Done;
        internal bool Ready(T item, double now, bool urgent) =>
            states.TryGetValue(item, out var s) && s.Ready(now, urgent);
        internal void Failed(T item, double now, bool urgent)
        {
            if (!states.TryGetValue(item, out var s)) return;
            s.UrgentRetryUsed = urgent;
            s.Failures = Math.Min(3, s.Failures + 1);
            s.RetryAt = now + (1 << s.Failures);
        }
        internal bool HasCapacity
        {
            get { return pending.Count < capacity || PendingCount < capacity; }
        }
        internal bool Seen(T item) => item != null && states.TryGetValue(item, out _);
        internal void Complete(T item) { if (states.TryGetValue(item, out var s)) s.Done = true; }
        internal bool MayHavePending => pending.Count > 0;
        internal int PendingCount => Compact(null);
        internal List<T> Snapshot(List<T> buffer = null, List<State> liveStates = null)
        {
            if (buffer == null) buffer = new List<T>(pending.Count);
            else buffer.Clear();
            liveStates?.Clear();
            Compact(buffer, liveStates);
            return buffer;
        }
        private int Compact(List<T> buffer, List<State> liveStates = null)
        {
            int live = 0;
            for (int i = 0; i < pending.Count; i++)
            {
                State state = pending[i];
                if (state.Done || !state.Target.TryGetTarget(out var target)) continue;
                if (live != i) pending[live] = state;
                live++;
                buffer?.Add(target);
                liveStates?.Add(state);
            }
            if (live < pending.Count) pending.RemoveRange(live, pending.Count - live);
            return live;
        }
    }
}
