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
        static readonly HashSet<Delegate> s_PInvokeRoots = new HashSet<Delegate>();

        // Delegates rooted only by Marshal.GetFunctionPointerForDelegate (e.g. Burst / managed
        // function pointers), which are safe to release when their collectible domain unloads.
        static readonly HashSet<Delegate> s_MarshalRoots = new HashSet<Delegate>();

        public static void Keep(Delegate callback)
        {
            if (callback == null) return;
            lock (s_PInvokeRoots) s_PInvokeRoots.Add(callback);
        }

        internal static void KeepMarshal(Delegate callback)
        {
            if (callback == null) return;
            lock (s_MarshalRoots) s_MarshalRoots.Add(callback);
        }

        internal static bool HasPInvokeDelegates(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return false;
            lock (s_PInvokeRoots)
            {
                foreach (var d in s_PInvokeRoots)
                    if (Unbound.Runtime.GameDomain.BelongsTo(d, oldContext))
                        return true;
            }
            return false;
        }

        internal static void RemoveMarshalDelegates(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            lock (s_MarshalRoots) s_MarshalRoots.RemoveWhere(d => Unbound.Runtime.GameDomain.BelongsTo(d, oldContext));
        }

        /// <summary>Removes test-only P/Invoke callback roots for <paramref name="oldContext"/>.</summary>
        internal static void RemovePInvokeDelegatesForTests(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            lock (s_PInvokeRoots) s_PInvokeRoots.RemoveWhere(d => Unbound.Runtime.GameDomain.BelongsTo(d, oldContext));
        }
    }
}
