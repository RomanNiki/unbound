using System;
using System.Collections.Generic;

namespace Unbound
{
    /// <summary>Delegates game code handed to native code: kept alive, as Mono keeps their thunks
    /// (see Unbound.Host.NativeCallbacks, which calls this from rewritten P/Invokes).</summary>
    public static class NativeCallbackRoots
    {
        // Delegates passed directly to native [DllImport] P/Invokes (via Unbound.Host.NativeCallbacks).
        // Native plugins stay loaded across domain reloads and may retain raw unmanaged function
        // pointers to these delegates, so they remain rooted to prevent native use-after-free.
        // `s_PInvokeRoots` deduplicates equal delegates so `KeepCanonical` reuses one rooted
        // delegate (and one CoreCLR/NativeAOT reverse-P/Invoke thunk); `s_PInvokeByRefRoots`
        // preserves distinct equal instances passed to the void `Keep` overload.
        static readonly HashSet<Delegate> s_PInvokeRoots = new HashSet<Delegate>();
        static readonly HashSet<Delegate> s_PInvokeByRefRoots = new HashSet<Delegate>(ReferenceEqualityComparer.Instance);

        // Delegates rooted only by Marshal.GetFunctionPointerForDelegate (e.g. Burst / managed
        // function pointers), which are safe to release when their collectible domain unloads.
        static readonly HashSet<Delegate> s_MarshalRoots = new HashSet<Delegate>();
        static readonly HashSet<Delegate> s_MarshalByRefRoots = new HashSet<Delegate>(ReferenceEqualityComparer.Instance);

        public static void Keep(Delegate callback)
        {
            if (callback == null) return;
            lock (s_PInvokeRoots)
            {
                if (s_PInvokeRoots.TryGetValue(callback, out var existing))
                {
                    if (!ReferenceEquals(existing, callback))
                        s_PInvokeByRefRoots.Add(callback);
                }
                else
                {
                    s_PInvokeRoots.Add(callback);
                }
            }
        }

        /// <summary>
        /// Roots <paramref name="callback"/> and returns the canonical rooted instance matching
        /// it by <see cref="Delegate.Equals"/> (and exact delegate type). Returning the canonical
        /// instance guarantees CoreCLR/NativeAOT's reference-keyed reverse-P/Invoke thunk cache
        /// always binds to a rooted delegate instead of allocating a temporary thunk for a
        /// duplicate delegate instance that would otherwise be collected.
        /// </summary>
        public static Delegate KeepCanonical(Delegate callback)
        {
            if (callback == null) return null;
            lock (s_PInvokeRoots)
            {
                if (s_PInvokeRoots.TryGetValue(callback, out var existing))
                {
                    if (existing.GetType() == callback.GetType())
                        return existing;
                    s_PInvokeByRefRoots.Add(callback);
                    return callback;
                }
                s_PInvokeRoots.Add(callback);
                return callback;
            }
        }

        internal static void KeepMarshal(Delegate callback)
        {
            if (callback == null) return;
            lock (s_MarshalRoots)
            {
                if (s_MarshalRoots.TryGetValue(callback, out var existing))
                {
                    if (!ReferenceEquals(existing, callback))
                        s_MarshalByRefRoots.Add(callback);
                }
                else
                {
                    s_MarshalRoots.Add(callback);
                }
            }
        }

        internal static Delegate KeepMarshalCanonical(Delegate callback)
        {
            if (callback == null) return null;
            lock (s_MarshalRoots)
            {
                if (s_MarshalRoots.TryGetValue(callback, out var existing))
                {
                    if (existing.GetType() == callback.GetType())
                        return existing;
                    s_MarshalByRefRoots.Add(callback);
                    return callback;
                }
                s_MarshalRoots.Add(callback);
                return callback;
            }
        }

        internal static bool HasPInvokeDelegates(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return false;
            lock (s_PInvokeRoots)
            {
                foreach (var d in s_PInvokeRoots)
                    if (Unbound.Runtime.GameDomain.BelongsTo(d, oldContext))
                        return true;
                foreach (var d in s_PInvokeByRefRoots)
                    if (Unbound.Runtime.GameDomain.BelongsTo(d, oldContext))
                        return true;
            }
            return false;
        }

        internal static void RemoveMarshalDelegates(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            lock (s_MarshalRoots)
            {
                s_MarshalRoots.RemoveWhere(d => Unbound.Runtime.GameDomain.BelongsTo(d, oldContext));
                s_MarshalByRefRoots.RemoveWhere(d => Unbound.Runtime.GameDomain.BelongsTo(d, oldContext));
            }
        }

        /// <summary>Removes test-only P/Invoke callback roots for <paramref name="oldContext"/>.</summary>
        internal static void RemovePInvokeDelegatesForTests(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            lock (s_PInvokeRoots)
            {
                s_PInvokeRoots.RemoveWhere(d => Unbound.Runtime.GameDomain.BelongsTo(d, oldContext));
                s_PInvokeByRefRoots.RemoveWhere(d => Unbound.Runtime.GameDomain.BelongsTo(d, oldContext));
            }
        }
    }
}
