using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace Unbound
{
    /// <summary>The Editor process as game and editor code see it: its command line is Unity's
    /// (<c>Unity -projectPath ...</c>, plus what <c>unbound test</c> passes). Calls to
    /// <c>Environment.GetCommandLineArgs</c> and <c>Environment.CommandLine</c> are redirected here
    /// when assemblies load (Unbound.Host.FrameworkShims).</summary>
    public static class EditorProcess
    {
        internal static string[] s_CommandLine;

        public static string[] GetCommandLineArgs()
        {
            if (s_CommandLine == null || s_CommandLine.Length == 0)
            {
                var data = Unbound.Runtime.EditorHooks.Current.UnityInstallDataPath ?? "";
                var unity = OperatingSystem.IsMacOS()
                    ? System.IO.Path.Combine(data, "MacOS", "Unity")
                    : System.IO.Path.Combine(data, "..", "Unity");
                s_CommandLine = new[] { System.IO.Path.GetFullPath(unity), "-projectpath", UnityEngine.ProjectInfo.ProjectPath };
            }
            return (string[])s_CommandLine.Clone();
        }

        public static string get_CommandLine() => string.Join(" ", GetCommandLineArgs());
    }

    /// <summary>
    /// <c>System.Diagnostics.Stopwatch</c> in the Linux 6000.0.71f1 Editor: ticks are 100 ns,
    /// <c>Frequency</c> is 10 000 000 and stopped <c>ElapsedTicks</c> equals <c>Elapsed.Ticks</c>
    /// (tests/projects/stopwatchunits). The measured .NET host counts nanoseconds. Game code that divides raw ticks by
    /// <c>TimeSpan.TicksPerSecond</c> works in the Editor and would run 100 times too fast here.
    /// Game assemblies' uses of these members are redirected here when they load
    /// (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class MonoStopwatch
    {
        public static readonly long Frequency = TimeSpan.TicksPerSecond;

        public static long GetTimestamp() => ToMonoTicks(System.Diagnostics.Stopwatch.GetTimestamp());

        public static long get_ElapsedTicks(System.Diagnostics.Stopwatch watch) => watch.Elapsed.Ticks;

        /// <summary>A .NET timestamp in 100 ns ticks, without overflow or lost precision.</summary>
        internal static long ToMonoTicks(long timestamp)
        {
            long frequency = System.Diagnostics.Stopwatch.Frequency;
            if (frequency == TimeSpan.TicksPerSecond) return timestamp;
            long seconds = Math.DivRem(timestamp, frequency, out long rest);
            return seconds * TimeSpan.TicksPerSecond + rest * TimeSpan.TicksPerSecond / frequency;
        }
    }

    /// <summary>
    /// <c>Marshal.GetFunctionPointerForDelegate</c> as the Editor's Mono answers it: a delegate of a
    /// generic type (<c>Action&lt;string, int, string&gt;</c>) gets a native-callable pointer too,
    /// while .NET refuses generic delegate types (tests/projects/pluginbundle `callback.generic`). Such a delegate is
    /// called through a delegate of a non-generic type with its signature (one type per generic
    /// type). The delegate called is kept alive, once per equal delegate, so that a temporary one a
    /// plugin is given stays callable (Unbound.NativeCallbackRoots). Game assemblies' calls are redirected here
    /// when they load (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class MonoMarshal
    {
        static readonly System.Collections.Generic.Dictionary<Delegate, Delegate> s_Callable = new();
        static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Type> s_Types = new();
        static ModuleBuilder s_Module;
        static int s_Defined;

        internal static void RemoveDomainDelegates(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            lock (s_Callable)
            {
                System.Collections.Generic.List<Delegate> stale = null;
                foreach (var key in s_Callable.Keys)
                    if (Unbound.Runtime.GameDomain.BelongsTo(key, oldContext) || Unbound.Runtime.GameDomain.BelongsTo(key.GetType(), oldContext))
                        (stale ??= new System.Collections.Generic.List<Delegate>()).Add(key);
                if (stale != null)
                    foreach (var key in stale) s_Callable.Remove(key);
            }
            foreach (var key in s_Types.Keys)
                if (Unbound.Runtime.GameDomain.BelongsTo(key, oldContext))
                    s_Types.TryRemove(key, out _);
        }

        public static IntPtr GetFunctionPointerForDelegate(Delegate d)
        {
            if (d == null) return System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(d);
            if (!d.GetType().IsGenericType)
            {
                d = NativeCallbackRoots.KeepMarshalCanonical(d);
                return System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(d);
            }
            Delegate callable;
            lock (s_Callable)
                if (!s_Callable.TryGetValue(d, out callable)) s_Callable[d] = callable = Callable(d);
            return System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(callable);
        }

        public static IntPtr GetFunctionPointerForDelegate<TDelegate>(TDelegate d) where TDelegate : notnull =>
            GetFunctionPointerForDelegate((Delegate)(object)d);

        /// <summary>A P/Invoke's delegate argument of a generic type as the native function gets it:
        /// its callback pointer, 0 for null (Unbound.Host.NativeCallbacks passes such arguments
        /// here).</summary>
        public static IntPtr ToNative(Delegate d)
        {
            if (d == null) return IntPtr.Zero;
            if (!d.GetType().IsGenericType)
            {
                d = NativeCallbackRoots.KeepCanonical(d);
                return System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(d);
            }
            Delegate callable;
            lock (s_Callable)
                if (!s_Callable.TryGetValue(d, out callable)) s_Callable[d] = callable = Callable(d);
            NativeCallbackRoots.Keep(d);
            NativeCallbackRoots.Keep(callable);
            return System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(callable);
        }

        /// <summary>A delegate of a non-generic type with the signature of <paramref name="d"/>'s,
        /// invoking it.</summary>
        static Delegate Callable(Delegate d)
        {
            var invoke = d.GetType().GetMethod("Invoke");
            var type = s_Types.GetOrAdd(d.GetType(), Define);
            return Delegate.CreateDelegate(type, d, invoke);
        }

        static Type Define(Type generic)
        {
            var invoke = generic.GetMethod("Invoke");
            // [MarshalAs] on a parameter is not carried over: fail rather than marshal otherwise.
            foreach (var parameter in invoke.GetParameters().Append(invoke.ReturnParameter))
                if ((parameter.Attributes & ParameterAttributes.HasFieldMarshal) != 0)
                    throw new NotSupportedException($"Unbound: Marshal.GetFunctionPointerForDelegate of {generic} is not supported: its parameters' [MarshalAs] is not carried to the callback.");
            lock (s_Types)
            {
                s_Module ??= AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Unbound.MonoMarshal.Callbacks"), AssemblyBuilderAccess.Run)
                    .DefineDynamicModule("Callbacks");
                var builder = s_Module.DefineType("Callback" + s_Defined++ + "_" + generic.Name.Replace('`', '_'),
                    TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.AutoClass, typeof(MulticastDelegate));
                // The generic type's [UnmanagedFunctionPointer] (calling convention, CharSet,
                // SetLastError, ...), when it has one.
                foreach (var data in generic.GetCustomAttributesData())
                {
                    if (data.AttributeType != typeof(System.Runtime.InteropServices.UnmanagedFunctionPointerAttribute)) continue;
                    var fields = data.NamedArguments.Where(a => a.IsField).ToArray();
                    builder.SetCustomAttribute(new CustomAttributeBuilder(data.Constructor,
                        data.ConstructorArguments.Select(a => a.Value).ToArray(),
                        fields.Select(a => (FieldInfo)a.MemberInfo).ToArray(), fields.Select(a => a.TypedValue.Value).ToArray()));
                }
                builder.DefineConstructor(MethodAttributes.RTSpecialName | MethodAttributes.HideBySig | MethodAttributes.Public,
                        CallingConventions.Standard, new[] { typeof(object), typeof(IntPtr) })
                    .SetImplementationFlags(MethodImplAttributes.Runtime | MethodImplAttributes.Managed);
                var source = invoke.GetParameters();
                var method = builder.DefineMethod("Invoke", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Virtual,
                    invoke.ReturnType, Array.ConvertAll(source, p => p.ParameterType));
                // Each parameter's direction ([In], [Out], `out`) as the generic Invoke has it.
                for (int i = 0; i < source.Length; i++)
                    method.DefineParameter(i + 1, source[i].Attributes & (ParameterAttributes.In | ParameterAttributes.Out), source[i].Name);
                method.SetImplementationFlags(MethodImplAttributes.Runtime | MethodImplAttributes.Managed);
                return builder.CreateType();
            }
        }
    }

    /// <summary>
    /// Deterministic 32-bit string hashing matching Unity's Mono and IL2CPP runtimes. Unity
    /// packages (such as Addressables 2.x <c>ContentCatalogData</c>'s binary catalog header magic)
    /// persist <c>string.GetHashCode()</c> across builds, whereas .NET Core / .NET 10 randomizes
    /// string hashes per process.
    /// </summary>
    public static class MonoString
    {
        public static int GetHashCode(string value)
        {
            if (value == null) throw new NullReferenceException();
            unchecked
            {
                int hash1 = 5381;
                int hash2 = hash1;
                int len = value.Length;
                for (int i = 0; i < len; i += 2)
                {
                    hash1 = ((hash1 << 5) + hash1) ^ value[i];
                    if (i + 1 < len)
                        hash2 = ((hash2 << 5) + hash2) ^ value[i + 1];
                }
                return hash1 + (hash2 * 1566083941);
            }
        }

        public static int GetHashCodeObject(object value)
        {
            if (value == null) throw new NullReferenceException();
            return value is string s ? GetHashCode(s) : value.GetHashCode();
        }

        public static int GetHashCodeGeneric<T>(ref T value)
        {
            if (typeof(T) == typeof(string))
            {
                var s = (string)(object)value;
                if (s == null) throw new NullReferenceException();
                return GetHashCode(s);
            }
            if (value is string boxed) return GetHashCode(boxed);
            if (value == null) throw new NullReferenceException();
            return value.GetHashCode();
        }
    }

    /// <summary>
    /// Tracks <see cref="System.Runtime.InteropServices.GCHandle"/> allocations made by game
    /// assemblies while a collectible Edit-startup <see cref="Unbound.Runtime.GameDomain"/> is
    /// active so <see cref="UnityEditor.EditStartupDomainReload"/> can release handles that game
    /// or package code relies on Mono's <c>AppDomain.Unload</c> to tear down (for example,
    /// <c>Unity.Burst.BurstCompiler</c>'s static constructor allocates five unfreed callback
    /// handles). Game assemblies' <c>GCHandle.Alloc</c> and <c>GCHandle.Free</c> calls are
    /// redirected here when they load (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class MonoGCHandle
    {
        static readonly object s_Lock = new object();
        static readonly System.Collections.Generic.Dictionary<IntPtr, int> s_Collectible = new();
        static int s_TrackedCount;

        internal static int TrackedCount => System.Threading.Volatile.Read(ref s_TrackedCount);

        public static System.Runtime.InteropServices.GCHandle Alloc(object value)
        {
            var handle = System.Runtime.InteropServices.GCHandle.Alloc(value);
            Track(System.Runtime.InteropServices.GCHandle.ToIntPtr(handle));
            return handle;
        }

        public static System.Runtime.InteropServices.GCHandle Alloc(object value, System.Runtime.InteropServices.GCHandleType type)
        {
            var handle = System.Runtime.InteropServices.GCHandle.Alloc(value, type);
            Track(System.Runtime.InteropServices.GCHandle.ToIntPtr(handle));
            return handle;
        }

        public static void Free(ref System.Runtime.InteropServices.GCHandle handle)
        {
            if (handle.IsAllocated && System.Threading.Volatile.Read(ref s_TrackedCount) > 0)
            {
                var ptr = System.Runtime.InteropServices.GCHandle.ToIntPtr(handle);
                lock (s_Lock)
                {
                    if (s_Collectible.Remove(ptr))
                    {
                        System.Threading.Volatile.Write(ref s_TrackedCount, s_Collectible.Count);
                        handle.Free();
                        return;
                    }
                }
            }
            handle.Free();
        }

        internal static void Track(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return;
            int gen = Unbound.Runtime.GameDomain.CurrentCollectibleGeneration;
            if (gen == 0) return;
            lock (s_Lock)
            {
                s_Collectible[ptr] = gen;
                System.Threading.Volatile.Write(ref s_TrackedCount, s_Collectible.Count);
            }
        }

        internal static void FreePtr(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return;
            if (System.Threading.Volatile.Read(ref s_TrackedCount) > 0)
            {
                lock (s_Lock)
                {
                    if (s_Collectible.Remove(ptr))
                    {
                        System.Threading.Volatile.Write(ref s_TrackedCount, s_Collectible.Count);
                        System.Runtime.InteropServices.GCHandle.FromIntPtr(ptr).Free();
                        return;
                    }
                }
            }
            System.Runtime.InteropServices.GCHandle.FromIntPtr(ptr).Free();
        }

        /// <summary>Clears targets of handles allocated by <paramref name="generation"/> before
        /// GC and finalizers run, dropping strong references to the unloading context while
        /// keeping handle slots valid so domain finalizers calling <c>GCHandle.Free</c> cannot
        /// double-free a recycled slot. Runs under <see cref="s_Lock"/> so concurrent
        /// finalizer/worker <see cref="Free"/> calls cannot race with clearing targets.</summary>
        internal static void ClearDomainTargets(int generation)
        {
            if (generation == 0 || System.Threading.Volatile.Read(ref s_TrackedCount) == 0) return;
            lock (s_Lock)
            {
                foreach (var kv in s_Collectible)
                {
                    if (kv.Value != generation) continue;
                    var handle = System.Runtime.InteropServices.GCHandle.FromIntPtr(kv.Key);
                    if (handle.IsAllocated) handle.Target = null;
                }
            }
        }

        /// <summary>Completes teardown for <paramref name="generation"/> after GC/finalizers finish.
        /// Any remaining tracked handles are freed only when <paramref name="freeHandles"/> is true
        /// (the collectible context is verified collected, so no domain finalizer can still free them).</summary>
        internal static void FinishDomainUnload(int generation, bool freeHandles)
        {
            if (generation == 0 || System.Threading.Volatile.Read(ref s_TrackedCount) == 0) return;
            lock (s_Lock)
            {
                System.Collections.Generic.List<IntPtr> remaining = null;
                foreach (var kv in s_Collectible)
                    if (kv.Value == generation)
                        (remaining ??= new System.Collections.Generic.List<IntPtr>()).Add(kv.Key);
                if (remaining == null) return;
                foreach (var ptr in remaining)
                {
                    s_Collectible.Remove(ptr);
                    if (freeHandles)
                    {
                        var handle = System.Runtime.InteropServices.GCHandle.FromIntPtr(ptr);
                        if (handle.IsAllocated) handle.Free();
                    }
                }
                System.Threading.Volatile.Write(ref s_TrackedCount, s_Collectible.Count);
            }
        }
    }

    /// <summary>
    /// <c>AppDomain.AssemblyResolve</c> with Mono's per-thread re-entrancy guard: subscribing
    /// through game or plugin assemblies wraps each handler so a recursive <c>Assembly.Load</c>
    /// or <c>Type.GetType</c> for an assembly name already being resolved on the current thread
    /// returns <c>null</c> instead of overflowing the stack on CoreCLR. Non-recursive resolution
    /// (including nested loads of distinct assembly names) and multicast add/remove semantics are
    /// preserved, and domain reload strips handlers belonging to unloading contexts. Game
    /// assemblies' <c>AppDomain.add_AssemblyResolve</c> and <c>remove_AssemblyResolve</c> calls
    /// are redirected here when they load (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class MonoAppDomain
    {
        sealed class GuardedHandler
        {
            internal readonly AppDomain Domain;
            internal readonly ResolveEventHandler Original;
            internal readonly ResolveEventHandler Wrapper;

            internal GuardedHandler(AppDomain domain, ResolveEventHandler original)
            {
                Domain = domain;
                Original = original;
                Wrapper = Invoke;
            }

            Assembly Invoke(object sender, ResolveEventArgs args)
            {
                var name = args?.Name;
                if (name == null)
                    return Original(sender, args);

                var inProgress = s_InProgress ??= new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
                if (!inProgress.Add(name))
                    return null;
                try
                {
                    return Original(sender, args);
                }
                finally
                {
                    inProgress.Remove(name);
                }
            }
        }

        [ThreadStatic]
        static System.Collections.Generic.HashSet<string> s_InProgress;

        static readonly object s_Lock = new object();
        static readonly System.Collections.Generic.List<GuardedHandler> s_Registered = new();

        internal static int RegisteredCount
        {
            get { lock (s_Lock) return s_Registered.Count; }
        }

        static readonly Assembly s_UnityEngineFacade = new UnityEngineFacadeAssembly();

        /// <summary>Returns <see cref="AppDomain.GetAssemblies()"/> with Unbound's temporary or
        /// unloaded collectible contexts (ILPP, stale domain reloads, and their tracked dynamic
        /// assemblies) excluded, and with a lightweight <c>UnityEngine</c> facade proxy appended on
        /// standalone players when NativeAOT trimming omits the pure type-forwarding
        /// <c>UnityEngine.dll</c> assembly.</summary>
        public static Assembly[] GetAssemblies(AppDomain domain)
        {
            if (domain is null) throw new NullReferenceException();
            var loaded = domain.GetAssemblies();
            bool needFacade = UnityEngine.ProjectInfo.IsStandalonePlayer;
            System.Collections.Generic.List<Assembly> filtered = null;
            for (int i = 0; i < loaded.Length; i++)
            {
                var asm = loaded[i];
                if (Unbound.Runtime.GameDomain.IsStaleCollectible(asm))
                {
                    if (filtered == null)
                    {
                        filtered = new System.Collections.Generic.List<Assembly>(loaded.Length);
                        for (int j = 0; j < i; j++)
                            filtered.Add(loaded[j]);
                    }
                    continue;
                }
                if (needFacade && string.Equals(asm.GetName().Name, "UnityEngine", StringComparison.Ordinal))
                    needFacade = false;
                filtered?.Add(asm);
            }
            if (filtered == null)
            {
                if (!needFacade) return loaded;
                var result = new Assembly[loaded.Length + 1];
                Array.Copy(loaded, result, loaded.Length);
                result[loaded.Length] = s_UnityEngineFacade;
                return result;
            }
            if (needFacade)
                filtered.Add(s_UnityEngineFacade);
            return filtered.ToArray();
        }

        sealed class UnityEngineFacadeAssembly : Assembly
        {
            static readonly AssemblyName s_Name = new AssemblyName("UnityEngine")
            {
                Version = new Version(0, 0, 0, 0),
            };
            static readonly Assembly s_CoreModule = typeof(UnityEngine.Application).Assembly;

            public override string FullName => "UnityEngine, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null";
            public override string Location => string.Empty;
            public override bool IsDynamic => false;
            public override bool ReflectionOnly => false;
            public override MethodInfo EntryPoint => null;
            public override string ImageRuntimeVersion => s_CoreModule.ImageRuntimeVersion;
            public override Module ManifestModule => s_CoreModule.ManifestModule;
            public override System.Collections.Generic.IEnumerable<TypeInfo> DefinedTypes => Array.Empty<TypeInfo>();
            public override AssemblyName GetName() => (AssemblyName)s_Name.Clone();
            public override AssemblyName GetName(bool copiedName) => (AssemblyName)s_Name.Clone();
            public override AssemblyName[] GetReferencedAssemblies() => Array.Empty<AssemblyName>();
            public override Type[] GetTypes() => Array.Empty<Type>();
            public override Type[] GetExportedTypes() => Array.Empty<Type>();
            public override Type[] GetForwardedTypes() => Array.Empty<Type>();
            public override Type GetType(string name) => s_CoreModule.GetType(name, throwOnError: false, ignoreCase: false);
            public override Type GetType(string name, bool throwOnError) => s_CoreModule.GetType(name, throwOnError, ignoreCase: false);
            public override Type GetType(string name, bool throwOnError, bool ignoreCase) => s_CoreModule.GetType(name, throwOnError, ignoreCase);
            public override object[] GetCustomAttributes(bool inherit) => Array.Empty<Attribute>();
            public override object[] GetCustomAttributes(Type attributeType, bool inherit)
            {
                if (attributeType is null) throw new ArgumentNullException(nameof(attributeType));
                return Array.Empty<Attribute>();
            }
            public override bool IsDefined(Type attributeType, bool inherit)
            {
                if (attributeType is null) throw new ArgumentNullException(nameof(attributeType));
                return false;
            }
            public override System.Collections.Generic.IList<CustomAttributeData> GetCustomAttributesData() =>
                Array.Empty<CustomAttributeData>();
            public override string[] GetManifestResourceNames() => Array.Empty<string>();
            public override ManifestResourceInfo GetManifestResourceInfo(string resourceName) => null;
            public override System.IO.Stream GetManifestResourceStream(string name) => null;
            public override System.IO.Stream GetManifestResourceStream(Type type, string name) => null;
            public override Module[] GetModules(bool getResourceModules) => new[] { s_CoreModule.ManifestModule };
            public override Module[] GetLoadedModules(bool getResourceModules) => new[] { s_CoreModule.ManifestModule };
            public override Module GetModule(string name) =>
                string.Equals(name, s_CoreModule.ManifestModule.Name, StringComparison.OrdinalIgnoreCase)
                    ? s_CoreModule.ManifestModule
                    : null;
            public override System.IO.FileStream[] GetFiles(bool getResourceModules) => Array.Empty<System.IO.FileStream>();
            public override System.IO.FileStream GetFile(string name) => null;
        }

        public static void add_AssemblyResolve(AppDomain domain, ResolveEventHandler value)
        {
            if (domain is null) throw new NullReferenceException();
            if (value is null) return;
            var list = value.GetInvocationList();
            lock (s_Lock)
            {
                for (int i = 0; i < list.Length; i++)
                {
                    var entry = new GuardedHandler(domain, (ResolveEventHandler)list[i]);
                    s_Registered.Add(entry);
                    domain.AssemblyResolve += entry.Wrapper;
                }
            }
        }

        public static void remove_AssemblyResolve(AppDomain domain, ResolveEventHandler value)
        {
            if (domain is null) throw new NullReferenceException();
            if (value is null) return;
            var list = value.GetInvocationList();
            lock (s_Lock)
            {
                int matchStart = FindLastSubsequence(domain, list);
                if (matchStart >= 0)
                {
                    for (int i = matchStart + list.Length - 1; i >= matchStart; i--)
                    {
                        var entry = s_Registered[i];
                        s_Registered.RemoveAt(i);
                        domain.AssemblyResolve -= entry.Wrapper;
                    }
                    return;
                }
            }
            domain.AssemblyResolve -= value;
        }

        static int FindLastSubsequence(AppDomain domain, Delegate[] pattern)
        {
            int len = pattern.Length;
            if (len == 0 || len > s_Registered.Count) return -1;
            for (int i = s_Registered.Count - len; i >= 0; i--)
            {
                bool match = true;
                for (int j = 0; j < len; j++)
                {
                    var entry = s_Registered[i + j];
                    if (!ReferenceEquals(entry.Domain, domain) || !entry.Original.Equals(pattern[j]))
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return i;
            }
            return -1;
        }

        internal static void RemoveDomainHandlers(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            lock (s_Lock)
            {
                for (int i = s_Registered.Count - 1; i >= 0; i--)
                {
                    var entry = s_Registered[i];
                    if (Unbound.Runtime.GameDomain.BelongsTo(entry.Original, oldContext))
                    {
                        entry.Domain.AssemblyResolve -= entry.Wrapper;
                        s_Registered.RemoveAt(i);
                    }
                }
            }
        }
    }

    /// <summary>
    /// <c>Type.GetType</c> matching Unity's Mono runtime: accepts assembly names written with a
    /// trailing <c>.dll</c> file suffix (for example <c>"UnityEditor.Modules.ModuleManager, UnityEditor.dll"</c>),
    /// which CoreCLR rejects with <see cref="System.IO.FileLoadException"/> because the resolved
    /// assembly's simple name omits <c>.dll</c>. Game assemblies' <c>Type.GetType</c> calls are
    /// redirected here when they load (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class MonoType
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static Type GetType(string typeName)
        {
            Assembly caller;
            try { caller = Assembly.GetCallingAssembly(); }
            catch (PlatformNotSupportedException) { caller = null; }
            return Resolve(caller, typeName, throwOnError: false, ignoreCase: false);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static Type GetType(string typeName, bool throwOnError)
        {
            Assembly caller;
            try { caller = Assembly.GetCallingAssembly(); }
            catch (PlatformNotSupportedException) { caller = null; }
            return Resolve(caller, typeName, throwOnError, ignoreCase: false);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static Type GetType(string typeName, bool throwOnError, bool ignoreCase)
        {
            Assembly caller;
            try { caller = Assembly.GetCallingAssembly(); }
            catch (PlatformNotSupportedException) { caller = null; }
            return Resolve(caller, typeName, throwOnError, ignoreCase);
        }

        internal static Type Resolve(Assembly caller, string typeName, bool throwOnError, bool ignoreCase)
        {
            if (string.IsNullOrEmpty(typeName))
                return Type.GetType(typeName, throwOnError, ignoreCase);

            var callerAlc = caller != null ? System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(caller) : null;
            return Type.GetType(
                typeName,
                assemblyResolver: name => Unbound.Runtime.GameDomain.ResolveAssemblyForType(name, callerAlc),
                typeResolver: (asm, name, ic) =>
                    asm != null
                        ? Unbound.Runtime.GameDomain.ResolveTypeInAssembly(asm, name, ic)
                        : caller?.GetType(name, throwOnError: false, ignoreCase: ic)
                            ?? typeof(object).Assembly.GetType(name, throwOnError: false, ignoreCase: ic),
                throwOnError: throwOnError,
                ignoreCase: ignoreCase);
        }
    }

    /// <summary>
    /// <c>BinaryFormatter.Deserialize</c> compatible with collectible game domains:
    /// <see cref="System.Runtime.Serialization.Formatters.Binary.BinaryFormatter"/> executes in
    /// the default <see cref="System.Runtime.Loader.AssemblyLoadContext"/>, and CoreCLR forbids a
    /// non-collectible context from resolving collectible assemblies via <c>Assembly.Load</c> or
    /// <c>AssemblyLoadContext.Default.Resolving</c>. Deserializing through a temporary
    /// <see cref="System.Runtime.Serialization.Formatters.Binary.BinaryFormatter"/> with a
    /// fallback <see cref="System.Runtime.Serialization.SerializationBinder"/> preserves any
    /// caller-supplied binder and resolves game/plugin assemblies (including generic type
    /// arguments and arrays) in the active game domain and caller load context without mutating
    /// the caller's formatter instance. Game assemblies' calls are redirected here when they load
    /// (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class MonoBinaryFormatter
    {
#pragma warning disable SYSLIB0011 // BinaryFormatter is obsolete in .NET 8+, required for Unity Mono parity.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static object Deserialize(
            System.Runtime.Serialization.Formatters.Binary.BinaryFormatter formatter,
            System.IO.Stream serializationStream)
        {
            if (formatter is null) throw new NullReferenceException();
            if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
                return NrbfBinaryFormatter.Deserialize(serializationStream, formatter.Binder);
            Assembly caller;
            try { caller = Assembly.GetCallingAssembly(); }
            catch (PlatformNotSupportedException) { caller = null; }
            return DeserializeCore(formatter, serializationStream, caller);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static object Deserialize(
            System.Runtime.Serialization.IFormatter formatter,
            System.IO.Stream serializationStream)
        {
            if (formatter is null) throw new NullReferenceException();
            if (formatter is System.Runtime.Serialization.Formatters.Binary.BinaryFormatter bf)
            {
                if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
                    return NrbfBinaryFormatter.Deserialize(serializationStream, bf.Binder);
                Assembly caller;
                try { caller = Assembly.GetCallingAssembly(); }
                catch (PlatformNotSupportedException) { caller = null; }
                return DeserializeCore(bf, serializationStream, caller);
            }
            return formatter.Deserialize(serializationStream);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static void Serialize(
            System.Runtime.Serialization.Formatters.Binary.BinaryFormatter formatter,
            System.IO.Stream serializationStream,
            object graph)
        {
            if (formatter is null) throw new NullReferenceException();
            if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            {
                NrbfBinaryFormatter.Serialize(serializationStream, graph, formatter.Binder);
                return;
            }
            formatter.Serialize(serializationStream, graph);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static void Serialize(
            System.Runtime.Serialization.IFormatter formatter,
            System.IO.Stream serializationStream,
            object graph)
        {
            if (formatter is null) throw new NullReferenceException();
            if (formatter is System.Runtime.Serialization.Formatters.Binary.BinaryFormatter bf
                && !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            {
                NrbfBinaryFormatter.Serialize(serializationStream, graph, bf.Binder);
                return;
            }
            formatter.Serialize(serializationStream, graph);
        }

        internal static object DeserializeCore(
            System.Runtime.Serialization.Formatters.Binary.BinaryFormatter formatter,
            System.IO.Stream serializationStream,
            Assembly caller)
        {
            var callerAlc = caller != null ? System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(caller) : null;
            bool needGameBinder = Unbound.Runtime.GameDomain.CurrentContext != null
                || (callerAlc != null && callerAlc.IsCollectible);
            if (!needGameBinder)
                return formatter.Deserialize(serializationStream);

            var wrapper = new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter(
                formatter.SurrogateSelector,
                formatter.Context)
            {
                AssemblyFormat = formatter.AssemblyFormat,
                TypeFormat = formatter.TypeFormat,
                FilterLevel = formatter.FilterLevel,
                Binder = new GameDomainSerializationBinder(
                    formatter.Binder,
                    callerAlc,
                    formatter.AssemblyFormat == System.Runtime.Serialization.Formatters.FormatterAssemblyStyle.Simple),
            };
            return wrapper.Deserialize(serializationStream);
        }
#pragma warning restore SYSLIB0011

        sealed class GameDomainSerializationBinder : System.Runtime.Serialization.SerializationBinder
        {
            readonly System.Runtime.Serialization.SerializationBinder m_Inner;
            readonly System.Runtime.Loader.AssemblyLoadContext m_CallerAlc;
            readonly bool m_IsSimpleAssembly;

            internal GameDomainSerializationBinder(
                System.Runtime.Serialization.SerializationBinder inner,
                System.Runtime.Loader.AssemblyLoadContext callerAlc,
                bool isSimpleAssembly)
            {
                m_Inner = inner;
                m_CallerAlc = callerAlc;
                m_IsSimpleAssembly = isSimpleAssembly;
            }

            public override Type BindToType(string assemblyName, string typeName)
            {
                if (m_Inner != null)
                {
                    var bound = m_Inner.BindToType(assemblyName, typeName);
                    if (bound != null) return bound;
                }
                return ResolveType(assemblyName, typeName, m_CallerAlc, m_IsSimpleAssembly);
            }
        }

        internal static Type ResolveType(
            string assemblyName,
            string typeName,
            System.Runtime.Loader.AssemblyLoadContext callerAlc,
            bool isSimpleAssembly)
        {
            if (string.IsNullOrEmpty(typeName))
                return null;

            string qualified = string.IsNullOrEmpty(assemblyName)
                ? typeName
                : typeName + ", " + assemblyName;

            try
            {
                return Type.GetType(
                    qualified,
                    assemblyResolver: name => ResolveAssembly(name, callerAlc, isSimpleAssembly),
                    typeResolver: (asm, name, ic) =>
                        asm != null
                            ? Unbound.Runtime.GameDomain.ResolveTypeInAssembly(asm, name, ic)
                            : typeof(object).Assembly.GetType(name, throwOnError: false, ignoreCase: ic),
                    throwOnError: false,
                    ignoreCase: false);
            }
            catch (Exception)
            {
                return null;
            }
        }

        static Assembly ResolveAssembly(
            AssemblyName name,
            System.Runtime.Loader.AssemblyLoadContext callerAlc,
            bool isSimpleAssembly)
        {
            if (name == null || string.IsNullOrEmpty(name.Name))
                return null;

            var target = Unbound.Runtime.GameDomain.StripDllSuffix(name);
            var simple = target.Name;

            if (callerAlc != null && callerAlc != System.Runtime.Loader.AssemblyLoadContext.Default)
            {
                foreach (var asm in callerAlc.Assemblies)
                {
                    if (string.Equals(asm.GetName().Name, simple, StringComparison.OrdinalIgnoreCase))
                        return isSimpleAssembly || MatchesFullAssemblyIdentity(asm.GetName(), target) ? asm : null;
                }
                try
                {
                    var fromCaller = callerAlc.LoadFromAssemblyName(isSimpleAssembly ? new AssemblyName(simple) : target);
                    if (fromCaller != null)
                        return isSimpleAssembly || MatchesFullAssemblyIdentity(fromCaller.GetName(), target) ? fromCaller : null;
                }
                catch (Exception) { }
            }

            var gameLoaded = Unbound.Runtime.GameDomain.ResolveGameAssembly(simple);
            if (gameLoaded != null)
                return isSimpleAssembly || MatchesFullAssemblyIdentity(gameLoaded.GetName(), target) ? gameLoaded : null;

            var resolved = Unbound.Runtime.GameDomain.ResolveAssemblyForType(target, callerAlc: null);
            if (resolved != null)
                return resolved;

            if (isSimpleAssembly)
            {
                try { return Assembly.Load(new AssemblyName(simple)); }
                catch (Exception) { }
            }
            return null;
        }

        static bool MatchesFullAssemblyIdentity(AssemblyName actual, AssemblyName requested)
        {
            if (actual == null || requested == null) return false;
            if (!string.Equals(actual.Name, requested.Name, StringComparison.OrdinalIgnoreCase))
                return false;
            if (requested.Version != null && actual.Version != requested.Version)
                return false;
            if (requested.CultureName != null
                && !string.Equals(actual.CultureName ?? "", requested.CultureName, StringComparison.OrdinalIgnoreCase))
                return false;
            var reqToken = requested.GetPublicKeyToken();
            if (reqToken != null)
            {
                var actToken = actual.GetPublicKeyToken();
                if (reqToken.Length == 0)
                {
                    if (actToken != null && actToken.Length != 0) return false;
                }
                else
                {
                    if (actToken == null || actToken.Length != reqToken.Length) return false;
                    for (int i = 0; i < reqToken.Length; i++)
                        if (actToken[i] != reqToken[i]) return false;
                }
            }
            return true;
        }
    }

    /// <summary>
    /// <c>Assembly.Location</c> and <c>Assembly.CodeBase</c> as the Editor answers them for the
    /// game's assemblies: a precompiled plugin's own file in the project, which Editor code walks
    /// from to find its package's other files, and a script assembly's
    /// <c>Library/ScriptAssemblies/&lt;name&gt;.dll</c> under the project (matches the Unity
    /// 6000.0.71f1 Editor, tests/projects/compilesetup location.*), never a file in Unbound's own
    /// directory, where it loads them from (<see cref="Unbound.Runtime.GameDomain.ShownFile"/>);
    /// other assemblies answer as loaded. Game assemblies' uses of these members are redirected
    /// here when they load (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class AssemblyFiles
    {
        public static string get_Location(Assembly assembly)
        {
            if (assembly is null) throw new NullReferenceException();
            var shown = Unbound.Runtime.GameDomain.ShownFile(assembly);
            if (shown != null) return shown;
            var location = assembly.Location;
            return string.IsNullOrEmpty(location) ? Unbound.Runtime.GameDomain.LoadedFile(assembly) ?? "" : location;
        }

#pragma warning disable SYSLIB0012 // Mono's CodeBase, which Unity's code reads.
        public static string get_CodeBase(Assembly assembly)
        {
            if (assembly is null) throw new NullReferenceException();
            var file = Unbound.Runtime.GameDomain.ShownFile(assembly);
            if (file == null && !assembly.IsDynamic && string.IsNullOrEmpty(assembly.Location))
                file = Unbound.Runtime.GameDomain.LoadedFile(assembly);
            if (file != null) return "file://" + file;
            try
            {
                return assembly.CodeBase;
            }
            catch (NotSupportedException)
            {
                string fallback = System.IO.Path.Combine(AppContext.BaseDirectory ?? "/", (assembly.GetName().Name ?? "app") + ".dll");
                return "file://" + fallback;
            }
        }

        public static string get_EscapedCodeBase(Assembly assembly)
        {
            if (assembly is null) throw new NullReferenceException();
            var file = Unbound.Runtime.GameDomain.ShownFile(assembly);
            if (file == null && !assembly.IsDynamic && string.IsNullOrEmpty(assembly.Location))
                file = Unbound.Runtime.GameDomain.LoadedFile(assembly);
            if (file != null) return new Uri(System.IO.Path.GetFullPath(file)).AbsoluteUri;
            try
            {
                return assembly.EscapedCodeBase;
            }
            catch (NotSupportedException)
            {
                string fallback = System.IO.Path.Combine(AppContext.BaseDirectory ?? "/", (assembly.GetName().Name ?? "app") + ".dll");
                return new Uri(System.IO.Path.GetFullPath(fallback)).AbsoluteUri;
            }
        }
#pragma warning restore SYSLIB0012

        public static string get_FullyQualifiedName(Module module)
        {
            if (module is null) throw new NullReferenceException();
            return Unbound.Runtime.GameDomain.ModulePath(module);
        }

        public static string get_Name(Module module)
        {
            if (module is null) throw new NullReferenceException();
            var name = module.Name;
            if (name == "<Unknown>")
            {
                var path = Unbound.Runtime.GameDomain.ModulePath(module);
                if (!string.IsNullOrEmpty(path) && path != "<Unknown>")
                    return System.IO.Path.GetFileName(path);
            }
            return name;
        }

        /// <summary>Reuses the active game domain's loaded assembly when <paramref name="path"/>
        /// refers to an assembly already loaded by <see cref="Unbound.Runtime.GameDomain"/>;
        /// otherwise delegates to <see cref="Assembly.LoadFile(string)"/>. In Unity's single-domain
        /// Mono runtime, <c>Assembly.LoadFile</c> on a project assembly resolves references such as
        /// <c>UnityEngine.UI</c> from the active domain, whereas CoreCLR's isolated
        /// <c>IndividualAssemblyLoadContext</c> cannot see collectible game-domain assemblies and
        /// cannot be unloaded across domain reloads.</summary>
        public static Assembly LoadFile(string path)
        {
            if (path is null) throw new ArgumentNullException(nameof(path));
            if (!System.IO.Path.IsPathRooted(path))
                throw new ArgumentException("Absolute path information is required.", nameof(path));
            var existing = Unbound.Runtime.GameDomain.TryFindLoadedAssemblyByPath(path);
            return existing ?? Assembly.LoadFile(path);
        }

        /// <summary>Reuses the active game domain's loaded assembly when
        /// <paramref name="assemblyFile"/> refers to an assembly already loaded by
        /// <see cref="Unbound.Runtime.GameDomain"/>; otherwise delegates to
        /// <see cref="Assembly.LoadFrom(string)"/>.</summary>
        public static Assembly LoadFrom(string assemblyFile)
        {
            if (assemblyFile is null) throw new ArgumentNullException(nameof(assemblyFile));
            if (assemblyFile.Length == 0)
                throw new ArgumentException("The path is empty.", nameof(assemblyFile));
            var existing = Unbound.Runtime.GameDomain.TryFindLoadedAssemblyByPath(assemblyFile);
            return existing ?? Assembly.LoadFrom(assemblyFile);
        }
    }

    /// <summary>
    /// .NET Framework / Mono members that .NET lacks, as static methods taking the instance first.
    /// Assemblies calling them are redirected here when they load (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class FrameworkCompat
    {
        public static ModuleBuilder DefineDynamicModule(AssemblyBuilder assembly, string name, bool emitSymbolInfo) =>
            assembly.DefineDynamicModule(name);

        public static ModuleBuilder DefineDynamicModule(AssemblyBuilder assembly, string name, string fileName) =>
            assembly.DefineDynamicModule(name);

        public static ModuleBuilder DefineDynamicModule(AssemblyBuilder assembly, string name, string fileName, bool emitSymbolInfo) =>
            assembly.DefineDynamicModule(name);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static AssemblyBuilder DefineDynamicAssembly(AppDomain domain, AssemblyName name, AssemblyBuilderAccess access)
        {
            if (domain is null) throw new NullReferenceException();
            Assembly caller;
            try { caller = Assembly.GetCallingAssembly(); }
            catch (PlatformNotSupportedException) { caller = null; }
            return MonoAssemblyBuilder.Create(name, access, assemblyAttributes: null, caller);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static AssemblyBuilder DefineDynamicAssembly(AppDomain domain, AssemblyName name, AssemblyBuilderAccess access, string dir)
        {
            if (domain is null) throw new NullReferenceException();
            Assembly caller;
            try { caller = Assembly.GetCallingAssembly(); }
            catch (PlatformNotSupportedException) { caller = null; }
            return MonoAssemblyBuilder.Create(name, access, assemblyAttributes: null, caller);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static AssemblyBuilder DefineDynamicAssembly(AppDomain domain, AssemblyName name, AssemblyBuilderAccess access, System.Collections.Generic.IEnumerable<CustomAttributeBuilder> assemblyAttributes)
        {
            if (domain is null) throw new NullReferenceException();
            Assembly caller;
            try { caller = Assembly.GetCallingAssembly(); }
            catch (PlatformNotSupportedException) { caller = null; }
            return MonoAssemblyBuilder.Create(name, access, assemblyAttributes, caller);
        }

        /// <summary>Returns <see cref="MemberInfo.MetadataToken"/> when metadata tokens are present,
        /// falling back to a deterministic name hash under NativeAOT where ECMA-335 tokens are
        /// stripped (so URP's <c>VolumeComponent</c> and <c>PostProcessEffectSettings</c> field
        /// sorting works on iOS without throwing <c>NoMetadataTokenAvailable</c>).</summary>
        public static int get_MetadataToken(MemberInfo member)
        {
            if (member == null) throw new NullReferenceException();
            if (member.HasMetadataToken()) return member.MetadataToken;
            return member.Name != null ? StringComparer.Ordinal.GetHashCode(member.Name) : member.GetHashCode();
        }
    }

    /// <summary>
    /// <c>AssemblyBuilder.DefineDynamicAssembly</c> compatible with collectible game domains:
    /// CoreCLR forbids a non-collectible dynamic assembly (<see cref="AssemblyBuilderAccess.Run"/>)
    /// from referencing types in a collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/>
    /// (<see cref="NotSupportedException"/>). When invoked from a collectible load context or while
    /// the active <see cref="Unbound.Runtime.GameDomain"/> is collectible, dynamic assemblies are
    /// promoted to <see cref="AssemblyBuilderAccess.RunAndCollect"/> so emitted formatters,
    /// serializers, and proxies can reference game types and unload with the domain. Game
    /// assemblies' calls are redirected here when they load (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class MonoAssemblyBuilder
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static AssemblyBuilder DefineDynamicAssembly(AssemblyName name, AssemblyBuilderAccess access)
        {
            Assembly caller;
            try { caller = Assembly.GetCallingAssembly(); }
            catch (PlatformNotSupportedException) { caller = null; }
            return Create(name, access, assemblyAttributes: null, caller);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static AssemblyBuilder DefineDynamicAssembly(
            AssemblyName name,
            AssemblyBuilderAccess access,
            System.Collections.Generic.IEnumerable<CustomAttributeBuilder> assemblyAttributes)
        {
            Assembly caller;
            try { caller = Assembly.GetCallingAssembly(); }
            catch (PlatformNotSupportedException) { caller = null; }
            return Create(name, access, assemblyAttributes, caller);
        }

        internal static AssemblyBuilder Create(
            AssemblyName name,
            AssemblyBuilderAccess access,
            System.Collections.Generic.IEnumerable<CustomAttributeBuilder> assemblyAttributes,
            Assembly caller)
        {
            var callerAlc = caller != null ? System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(caller) : null;
            var currentGame = Unbound.Runtime.GameDomain.CurrentContext;
            bool collectible = access == AssemblyBuilderAccess.RunAndCollect
                || (callerAlc != null && callerAlc.IsCollectible)
                || (currentGame != null && currentGame.IsCollectible);
            var effectiveAccess = collectible ? AssemblyBuilderAccess.RunAndCollect : AssemblyBuilderAccess.Run;
            var builder = assemblyAttributes != null
                ? AssemblyBuilder.DefineDynamicAssembly(name, effectiveAccess, assemblyAttributes)
                : AssemblyBuilder.DefineDynamicAssembly(name, effectiveAccess);
            if (collectible)
            {
                var owner = callerAlc is Unbound.Runtime.GameDomain.GameLoadContext { IsCollectible: true }
                    ? callerAlc
                    : currentGame;
                if (owner != null)
                    Unbound.Runtime.GameDomain.RegisterDynamicAssembly(builder, owner);
            }
            return builder;
        }
    }

    /// <summary>
    /// <c>ILGenerator.Emit</c> and <c>EmitCall</c> with Mono's tolerance for already-baked
    /// <see cref="FieldBuilder"/>, <see cref="MethodBuilder"/>, <see cref="ConstructorBuilder"/>,
    /// and <see cref="TypeBuilder"/> operands on a <see cref="DynamicMethod"/>'s
    /// <see cref="ILGenerator"/>. CoreCLR's <c>DynamicILGenerator</c> throws
    /// <see cref="ArgumentException"/> unless every operand is a runtime reflection object, whereas
    /// Unity's Mono accepts builders whose declaring <see cref="TypeBuilder"/> has already been
    /// created (for example, emitted serializer formatters that hold static fields on a helper
    /// <see cref="TypeBuilder"/> and read them from a <see cref="DynamicMethod"/>). Calls on
    /// non-dynamic <see cref="ILGenerator"/>s, already-runtime operands, <see cref="DynamicMethod"/>
    /// targets, and uncreated builders pass straight through untouched. Game assemblies' virtual
    /// calls are redirected here when they load (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class MonoILGenerator
    {
        static readonly Type s_DynamicILGeneratorType =
            new DynamicMethod("_unbound_ilgen_probe", typeof(void), Type.EmptyTypes).GetILGenerator().GetType();
        static readonly Type s_RuntimeType = typeof(int).GetType();
        static readonly Type s_RuntimeFieldType = typeof(string).GetField(nameof(string.Empty))!.GetType();
        static readonly Type s_RuntimeMethodType = typeof(object).GetMethod(nameof(object.ToString))!.GetType();
        static readonly Type s_RuntimeConstructorType = typeof(object).GetConstructor(Type.EmptyTypes)!.GetType();

        const BindingFlags DeclaredMembers =
            BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

        public static void Emit(ILGenerator gen, OpCode opcode, FieldInfo field)
        {
            if (gen is null) throw new NullReferenceException();
            if (field != null && ReferenceEquals(gen.GetType(), s_DynamicILGeneratorType)
                && !ReferenceEquals(field.GetType(), s_RuntimeFieldType))
            {
                field = ResolveField(field);
            }
            gen.Emit(opcode, field);
        }

        public static void Emit(ILGenerator gen, OpCode opcode, MethodInfo meth)
        {
            if (gen is null) throw new NullReferenceException();
            if (meth != null && ReferenceEquals(gen.GetType(), s_DynamicILGeneratorType)
                && !ReferenceEquals(meth.GetType(), s_RuntimeMethodType))
            {
                meth = ResolveMethod(meth);
            }
            gen.Emit(opcode, meth);
        }

        public static void Emit(ILGenerator gen, OpCode opcode, ConstructorInfo con)
        {
            if (gen is null) throw new NullReferenceException();
            if (con != null && ReferenceEquals(gen.GetType(), s_DynamicILGeneratorType)
                && !ReferenceEquals(con.GetType(), s_RuntimeConstructorType))
            {
                con = ResolveConstructor(con);
            }
            gen.Emit(opcode, con);
        }

        public static void Emit(ILGenerator gen, OpCode opcode, Type cls)
        {
            if (gen is null) throw new NullReferenceException();
            if (cls != null && ReferenceEquals(gen.GetType(), s_DynamicILGeneratorType)
                && !ReferenceEquals(cls.GetType(), s_RuntimeType))
            {
                cls = ResolveType(cls);
            }
            gen.Emit(opcode, cls);
        }

        public static void EmitCall(ILGenerator gen, OpCode opcode, MethodInfo methodInfo, Type[] optionalParameterTypes)
        {
            if (gen is null) throw new NullReferenceException();
            if (ReferenceEquals(gen.GetType(), s_DynamicILGeneratorType))
            {
                if (methodInfo != null && !ReferenceEquals(methodInfo.GetType(), s_RuntimeMethodType))
                    methodInfo = ResolveMethod(methodInfo);
                if (optionalParameterTypes != null)
                {
                    Type[] resolved = null;
                    for (int i = 0; i < optionalParameterTypes.Length; i++)
                    {
                        var t = optionalParameterTypes[i];
                        var r = t != null && !ReferenceEquals(t.GetType(), s_RuntimeType) ? ResolveType(t) : t;
                        if (!ReferenceEquals(r, t))
                        {
                            if (resolved == null)
                            {
                                resolved = new Type[optionalParameterTypes.Length];
                                Array.Copy(optionalParameterTypes, resolved, i);
                            }
                        }
                        if (resolved != null) resolved[i] = r;
                    }
                    if (resolved != null) optionalParameterTypes = resolved;
                }
            }
            gen.EmitCall(opcode, methodInfo, optionalParameterTypes);
        }

        static Type ResolveType(Type type)
        {
            if (type == null || ReferenceEquals(type.GetType(), s_RuntimeType)) return type;
            if (type is TypeBuilder tb)
                return tb.IsCreated() ? (tb.CreateType() ?? type) : type;
            if (type.HasElementType)
            {
                var elem = type.GetElementType();
                var resolved = ResolveType(elem);
                if (ReferenceEquals(resolved, elem) || !ReferenceEquals(resolved.GetType(), s_RuntimeType))
                    return type;
                if (type.IsByRef) return resolved.MakeByRefType();
                if (type.IsPointer) return resolved.MakePointerType();
                return type.IsSZArray ? resolved.MakeArrayType() : resolved.MakeArrayType(type.GetArrayRank());
            }
            if (type.IsGenericType && !type.IsGenericTypeDefinition)
            {
                var def = type.GetGenericTypeDefinition();
                var rDef = ResolveType(def);
                var args = type.GetGenericArguments();
                bool changed = !ReferenceEquals(rDef, def);
                Type[] rArgs = null;
                for (int i = 0; i < args.Length; i++)
                {
                    var r = ResolveType(args[i]);
                    if (!ReferenceEquals(r, args[i]))
                    {
                        if (rArgs == null)
                        {
                            rArgs = new Type[args.Length];
                            Array.Copy(args, rArgs, i);
                        }
                        changed = true;
                    }
                    if (rArgs != null) rArgs[i] = r;
                }
                if (!changed || !ReferenceEquals(rDef.GetType(), s_RuntimeType)) return type;
                var finalArgs = rArgs ?? args;
                for (int i = 0; i < finalArgs.Length; i++)
                    if (!ReferenceEquals(finalArgs[i].GetType(), s_RuntimeType))
                        return type;
                return rDef.MakeGenericType(finalArgs);
            }
            return type;
        }

        static FieldInfo ResolveField(FieldInfo field)
        {
            if (field is FieldBuilder fb)
            {
                if (fb.DeclaringType is TypeBuilder tb && tb.IsCreated())
                {
                    var baked = tb.CreateType();
                    if (baked != null)
                        return baked.Module.ResolveField(fb.MetadataToken, baked.IsGenericType ? baked.GetGenericArguments() : null, null) ?? field;
                }
                return field;
            }
            var decl = field.DeclaringType;
            if (decl != null)
            {
                var rDecl = ResolveType(decl);
                if (!ReferenceEquals(rDecl, decl) && ReferenceEquals(rDecl.GetType(), s_RuntimeType))
                {
                    int token = 0;
                    try { token = field.MetadataToken; }
                    catch (Exception e) when (e is InvalidOperationException || e is NotSupportedException) { }
                    if (rDecl.IsGenericType && !rDecl.IsGenericTypeDefinition)
                    {
                        if (token != 0)
                        {
                            foreach (var cand in rDecl.GetFields(DeclaredMembers))
                                if (cand.MetadataToken == token) return cand;
                        }
                        return rDecl.GetField(field.Name, DeclaredMembers) ?? field;
                    }
                    if (token != 0)
                    {
                        var resolved = rDecl.Module.ResolveField(token);
                        if (resolved != null) return resolved;
                    }
                    return rDecl.GetField(field.Name, DeclaredMembers) ?? field;
                }
            }
            return field;
        }

        static MethodInfo ResolveMethod(MethodInfo meth)
        {
            if (meth is MethodBuilder mb)
            {
                if (mb.DeclaringType is TypeBuilder tb && tb.IsCreated())
                {
                    var baked = tb.CreateType();
                    if (baked != null)
                    {
                        return baked.Module.ResolveMethod(
                            mb.MetadataToken,
                            baked.IsGenericType ? baked.GetGenericArguments() : null,
                            null) as MethodInfo ?? meth;
                    }
                }
                return meth;
            }
            if (meth.IsGenericMethod && !meth.IsGenericMethodDefinition)
            {
                var def = meth.GetGenericMethodDefinition();
                var rDef = ResolveMethod(def);
                var args = meth.GetGenericArguments();
                bool changed = !ReferenceEquals(rDef, def);
                Type[] rArgs = null;
                for (int i = 0; i < args.Length; i++)
                {
                    var r = ResolveType(args[i]);
                    if (!ReferenceEquals(r, args[i]))
                    {
                        if (rArgs == null)
                        {
                            rArgs = new Type[args.Length];
                            Array.Copy(args, rArgs, i);
                        }
                        changed = true;
                    }
                    if (rArgs != null) rArgs[i] = r;
                }
                if (!changed || !ReferenceEquals(rDef.GetType(), s_RuntimeMethodType)) return meth;
                var finalArgs = rArgs ?? args;
                for (int i = 0; i < finalArgs.Length; i++)
                    if (!ReferenceEquals(finalArgs[i].GetType(), s_RuntimeType))
                        return meth;
                return rDef.MakeGenericMethod(finalArgs);
            }
            var decl = meth.DeclaringType;
            if (decl != null)
            {
                var rDecl = ResolveType(decl);
                if (!ReferenceEquals(rDecl, decl) && ReferenceEquals(rDecl.GetType(), s_RuntimeType))
                {
                    int token = 0;
                    try { token = meth.MetadataToken; }
                    catch (Exception e) when (e is InvalidOperationException || e is NotSupportedException) { }
                    if (token != 0)
                    {
                        if (rDecl.IsGenericType && !rDecl.IsGenericTypeDefinition)
                        {
                            foreach (var cand in rDecl.GetMethods(DeclaredMembers))
                                if (cand.MetadataToken == token) return cand;
                        }
                        else if (rDecl.Module.ResolveMethod(
                            token,
                            rDecl.IsGenericType ? rDecl.GetGenericArguments() : null,
                            null) is MethodInfo resolved)
                        {
                            return resolved;
                        }
                    }
                    return MatchMethodOnDeclaringType(meth, rDecl) ?? meth;
                }
            }
            return meth;
        }

        static Type SubstituteTypeParameters(Type type, Type[] genericTypeArgs)
        {
            if (type == null) return null;
            if (type.IsGenericTypeParameter)
                return genericTypeArgs != null && type.GenericParameterPosition < genericTypeArgs.Length
                    ? genericTypeArgs[type.GenericParameterPosition]
                    : type;
            if (type.HasElementType)
            {
                var elem = type.GetElementType();
                var sub = SubstituteTypeParameters(elem, genericTypeArgs);
                if (ReferenceEquals(sub, elem)) return ResolveType(type);
                if (type.IsByRef) return sub.MakeByRefType();
                if (type.IsPointer) return sub.MakePointerType();
                return type.IsSZArray ? sub.MakeArrayType() : sub.MakeArrayType(type.GetArrayRank());
            }
            if (type.IsGenericType && !type.IsGenericTypeDefinition)
            {
                var def = ResolveType(type.GetGenericTypeDefinition());
                var args = type.GetGenericArguments();
                bool changed = !ReferenceEquals(def, type.GetGenericTypeDefinition());
                Type[] subArgs = null;
                for (int i = 0; i < args.Length; i++)
                {
                    var s = SubstituteTypeParameters(args[i], genericTypeArgs);
                    if (!ReferenceEquals(s, args[i]))
                    {
                        if (subArgs == null)
                        {
                            subArgs = new Type[args.Length];
                            Array.Copy(args, subArgs, i);
                        }
                        changed = true;
                    }
                    if (subArgs != null) subArgs[i] = s;
                }
                if (changed && ReferenceEquals(def.GetType(), s_RuntimeType))
                {
                    var finalArgs = subArgs ?? args;
                    bool allRuntime = true;
                    for (int i = 0; i < finalArgs.Length; i++)
                        if (!ReferenceEquals(finalArgs[i].GetType(), s_RuntimeType)) { allRuntime = false; break; }
                    if (allRuntime) return def.MakeGenericType(finalArgs);
                }
            }
            return ResolveType(type);
        }

        static MethodInfo MatchMethodOnDeclaringType(MethodInfo meth, Type rDecl)
        {
            ParameterInfo[] wantedParams = null;
            try { wantedParams = meth.GetParameters(); }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is InvalidOperationException) { }
            int wantedArity = meth.IsGenericMethod ? meth.GetGenericArguments().Length : 0;
            Type[] declGenArgs = rDecl.IsGenericType && !rDecl.IsGenericTypeDefinition ? rDecl.GetGenericArguments() : null;
            MethodInfo singleByNameAndArity = null;
            int byNameCount = 0;
            foreach (var cand in rDecl.GetMethods(DeclaredMembers))
            {
                if (cand.Name != meth.Name || cand.IsStatic != meth.IsStatic) continue;
                int candArity = cand.IsGenericMethod ? cand.GetGenericArguments().Length : 0;
                if (candArity != wantedArity) continue;
                byNameCount++;
                singleByNameAndArity = cand;
                if (wantedParams == null) continue;
                var candParams = cand.GetParameters();
                if (candParams.Length != wantedParams.Length) continue;
                bool match = true;
                for (int i = 0; i < candParams.Length; i++)
                {
                    var wt = SubstituteTypeParameters(wantedParams[i].ParameterType, declGenArgs);
                    var ct = candParams[i].ParameterType;
                    if (wt.IsGenericMethodParameter && ct.IsGenericMethodParameter)
                    {
                        if (wt.GenericParameterPosition != ct.GenericParameterPosition) { match = false; break; }
                    }
                    else if (wt != ct) { match = false; break; }
                }
                if (match) return cand;
            }
            return wantedParams == null && byNameCount == 1 ? singleByNameAndArity : null;
        }

        static ConstructorInfo ResolveConstructor(ConstructorInfo con)
        {
            if (con is ConstructorBuilder cb)
            {
                if (cb.DeclaringType is TypeBuilder tb && tb.IsCreated())
                {
                    var baked = tb.CreateType();
                    if (baked != null)
                        return baked.Module.ResolveMethod(cb.MetadataToken, baked.IsGenericType ? baked.GetGenericArguments() : null, null) as ConstructorInfo ?? con;
                }
                return con;
            }
            var decl = con.DeclaringType;
            if (decl != null)
            {
                var rDecl = ResolveType(decl);
                if (!ReferenceEquals(rDecl, decl) && ReferenceEquals(rDecl.GetType(), s_RuntimeType))
                {
                    int token = 0;
                    try { token = con.MetadataToken; }
                    catch (Exception e) when (e is InvalidOperationException || e is NotSupportedException) { }
                    if (token != 0)
                    {
                        if (rDecl.IsGenericType && !rDecl.IsGenericTypeDefinition)
                        {
                            foreach (var cand in rDecl.GetConstructors(DeclaredMembers))
                                if (cand.MetadataToken == token) return cand;
                        }
                        else if (rDecl.Module.ResolveMethod(token, rDecl.IsGenericType ? rDecl.GetGenericArguments() : null, null) is ConstructorInfo resolved)
                        {
                            return resolved;
                        }
                    }
                    ParameterInfo[] wantedParams = null;
                    try { wantedParams = con.GetParameters(); }
                    catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is InvalidOperationException) { }
                    Type[] declGenArgs = rDecl.IsGenericType && !rDecl.IsGenericTypeDefinition ? rDecl.GetGenericArguments() : null;
                    ConstructorInfo single = null;
                    int count = 0;
                    foreach (var cand in rDecl.GetConstructors(DeclaredMembers))
                    {
                        if (cand.IsStatic != con.IsStatic) continue;
                        count++;
                        single = cand;
                        if (wantedParams == null) continue;
                        var candParams = cand.GetParameters();
                        if (candParams.Length != wantedParams.Length) continue;
                        bool match = true;
                        for (int i = 0; i < candParams.Length; i++)
                            if (SubstituteTypeParameters(wantedParams[i].ParameterType, declGenArgs) != candParams[i].ParameterType) { match = false; break; }
                        if (match) return cand;
                    }
                    if (wantedParams == null && count == 1) return single;
                }
            }
            return con;
        }
    }

    /// <summary>
    /// Mono-compatible Unix <see cref="ProcessStartInfo.Arguments"/> splitting for
    /// <see cref="Process.Start()"/>, <see cref="Process.Start(ProcessStartInfo)"/>, and
    /// <see cref="Process.Start(string, string)"/>. On Unix, Unity's Mono runtime parses single-quoted
    /// segments (<c>'...'</c>) in <see cref="ProcessStartInfo.Arguments"/> (used by Editor build scripts
    /// invoking <c>/bin/bash -c '...'</c>), whereas .NET Core's <see cref="Process"/> only recognizes
    /// double quotes. Editor assemblies' calls are redirected here when they load
    /// (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class MonoProcess
    {
        public static bool Start(Process process)
        {
            if (process == null) throw new NullReferenceException();
            var startInfo = process.StartInfo;
            if (TryPrepareUnixSingleQuoteArgs(startInfo, out var savedArgs))
            {
                try
                {
                    return process.Start();
                }
                finally
                {
                    startInfo.ArgumentList.Clear();
                    startInfo.Arguments = savedArgs;
                }
            }
            return process.Start();
        }

        public static Process Start(ProcessStartInfo startInfo)
        {
            if (startInfo == null) throw new ArgumentNullException(nameof(startInfo));
            if (TryPrepareUnixSingleQuoteArgs(startInfo, out var savedArgs))
            {
                try
                {
                    return Process.Start(startInfo);
                }
                finally
                {
                    startInfo.ArgumentList.Clear();
                    startInfo.Arguments = savedArgs;
                }
            }
            return Process.Start(startInfo);
        }

        public static Process Start(string fileName, string arguments)
        {
            if (!OperatingSystem.IsWindows()
                && !string.IsNullOrEmpty(arguments)
                && arguments.IndexOf('\'') >= 0)
            {
                var startInfo = new ProcessStartInfo(fileName, arguments);
                return Start(startInfo);
            }
            return Process.Start(fileName, arguments);
        }

        internal static bool TryPrepareUnixSingleQuoteArgs(ProcessStartInfo startInfo, out string savedArgs)
        {
            savedArgs = null;
            if (OperatingSystem.IsWindows() || startInfo == null || startInfo.UseShellExecute)
                return false;
            if (startInfo.ArgumentList.Count > 0)
                return false;
            var args = startInfo.Arguments;
            if (string.IsNullOrEmpty(args) || args.IndexOf('\'') < 0)
                return false;

            var tokens = new List<string>();
            if (!TrySplitUnixArguments(args, tokens))
                return false;

            savedArgs = args;
            startInfo.Arguments = string.Empty;
            for (int i = 0; i < tokens.Count; i++)
                startInfo.ArgumentList.Add(tokens[i]);
            return true;
        }

        internal static bool TrySplitUnixArguments(string arguments, List<string> tokens)
        {
            if (arguments == null) return false;
            var current = new StringBuilder();
            bool inSingle = false;
            bool inDouble = false;
            bool hasToken = false;

            for (int i = 0; i < arguments.Length; i++)
            {
                char c = arguments[i];
                if (inSingle)
                {
                    if (c == '\'')
                        inSingle = false;
                    else
                        current.Append(c);
                    continue;
                }
                if (inDouble)
                {
                    if (c == '"')
                    {
                        inDouble = false;
                    }
                    else if (c == '\\' && i + 1 < arguments.Length)
                    {
                        char next = arguments[i + 1];
                        if (next == '"' || next == '\\' || next == '$' || next == '`' || next == '\n')
                        {
                            current.Append(next);
                            i++;
                        }
                        else
                        {
                            current.Append(c);
                        }
                    }
                    else
                    {
                        current.Append(c);
                    }
                    continue;
                }

                if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                {
                    if (hasToken)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                        hasToken = false;
                    }
                    continue;
                }

                hasToken = true;
                if (c == '\'')
                {
                    inSingle = true;
                }
                else if (c == '"')
                {
                    inDouble = true;
                }
                else if (c == '\\' && i + 1 < arguments.Length)
                {
                    current.Append(arguments[++i]);
                }
                else
                {
                    current.Append(c);
                }
            }

            if (inSingle || inDouble)
                return false;

            if (hasToken)
                tokens.Add(current.ToString());
            return true;
        }
    }

    /// <summary>
    /// Collectible-safe replacement for <see cref="System.Buffers.ArrayPool{T}.Shared"/>.
    /// .NET's default <c>SharedArrayPool&lt;T&gt;</c> registers a <c>Gen2GcCallback</c> whose
    /// delegate references the closed generic <c>SharedArrayPool&lt;T&gt;</c> inside <typeparamref name="T"/>'s
    /// collectible <c>LoaderAllocator</c>, keeping <c>ArrayPool&lt;T&gt;.s_shared</c> alive across
    /// every Gen2 GC and causing the callback to re-register itself indefinitely. Returning a
    /// standalone <see cref="System.Buffers.ArrayPool{T}.Create()"/> pool when <typeparamref name="T"/>
    /// belongs to a collectible load context avoids that cycle while delegating non-collectible
    /// element types directly to <see cref="System.Buffers.ArrayPool{T}.Shared"/>.
    /// </summary>
    public static class MonoArrayPool
    {
        public static System.Buffers.ArrayPool<T> GetShared<T>() => Cache<T>.Instance;

        static class Cache<T>
        {
            internal static readonly System.Buffers.ArrayPool<T> Instance =
                IsCollectibleType(typeof(T))
                    ? System.Buffers.ArrayPool<T>.Create()
                    : System.Buffers.ArrayPool<T>.Shared;
        }

        static bool IsCollectibleType(Type type)
        {
            if (type == null) return false;
            var alc = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(type.Assembly);
            if (alc != null && alc.IsCollectible) return true;
            if (type.HasElementType && IsCollectibleType(type.GetElementType())) return true;
            if (type.IsGenericType)
            {
                foreach (var arg in type.GetGenericArguments())
                    if (IsCollectibleType(arg)) return true;
            }
            return false;
        }
    }

    /// <summary>Records a cross-generic-parameter constraint (<c>where T : U</c>) that Unbound's
    /// IL compatibility pass relaxed on a declaring type so CoreCLR permits Mono-style
    /// partially-open <see cref="Type.MakeGenericType"/> instantiations, while
    /// <see cref="MonoGenericConstraints.GetGenericParameterConstraints"/> restores the original
    /// constraint metadata for reflection callers.</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface, AllowMultiple = true, Inherited = false)]
    public sealed class RelaxedGenericConstraintAttribute : Attribute
    {
        public int ParameterPosition { get; }
        public int ConstraintParameterPosition { get; }
        public Type[] PropagatedConstraints { get; }

        public RelaxedGenericConstraintAttribute(int parameterPosition, int constraintParameterPosition, Type[] propagatedConstraints)
        {
            ParameterPosition = parameterPosition;
            ConstraintParameterPosition = constraintParameterPosition;
            PropagatedConstraints = propagatedConstraints ?? Array.Empty<Type>();
        }
    }

    /// <summary>Restores cross-generic-parameter constraints recorded by
    /// <see cref="RelaxedGenericConstraintAttribute"/> when reflection callers query
    /// <see cref="Type.GetGenericParameterConstraints"/>.</summary>
    public static class MonoGenericConstraints
    {
        public static Type[] GetGenericParameterConstraints(Type type)
        {
            var constraints = type.GetGenericParameterConstraints();
            if (!type.IsGenericTypeParameter) return constraints;
            var decl = type.DeclaringType;
            if (decl == null || !decl.IsDefined(typeof(RelaxedGenericConstraintAttribute), false))
                return constraints;
            var attrs = (RelaxedGenericConstraintAttribute[])decl.GetCustomAttributes(typeof(RelaxedGenericConstraintAttribute), false);
            int pos = type.GenericParameterPosition;
            List<Type> result = null;
            Type[] declArgs = null;
            for (int i = 0; i < attrs.Length; i++)
            {
                var attr = attrs[i];
                if (attr.ParameterPosition != pos) continue;
                declArgs ??= decl.GetGenericArguments();
                if ((uint)attr.ConstraintParameterPosition >= (uint)declArgs.Length) continue;
                if (result == null)
                {
                    result = new List<Type>(constraints.Length + 1);
                    for (int c = 0; c < constraints.Length; c++)
                        result.Add(constraints[c]);
                }
                var propagated = attr.PropagatedConstraints;
                for (int p = 0; p < propagated.Length; p++)
                    result.Remove(propagated[p]);
                var restored = declArgs[attr.ConstraintParameterPosition];
                if (!result.Contains(restored))
                    result.Add(restored);
            }
            return result != null ? result.ToArray() : constraints;
        }
    }

    /// <summary>
    /// Mono-compatible <see cref="System.Globalization.CultureInfo.GetCultures(System.Globalization.CultureTypes)"/>.
    /// On .NET Core / ICU, <see cref="System.Globalization.CultureInfo.GetCultures"/> includes
    /// ICU-only cultures assigned custom placeholder LCIDs (<c>0x1000</c>
    /// <c>LOCALE_CUSTOM_UNSPECIFIED</c>, <c>0x0C00</c> <c>LOCALE_CUSTOM_DEFAULT</c>,
    /// <c>0x1400</c> <c>LOCALE_CUSTOM_UI_DEFAULT</c>) that throw <see cref="ArgumentException"/>
    /// when passed to <c>new RegionInfo(culture.LCID)</c>. Unity 6000.0.71f1's Mono runtime only
    /// enumerates cultures with valid non-custom LCIDs so iterating
    /// <see cref="System.Globalization.CultureInfo.GetCultures"/> and constructing
    /// <see cref="System.Globalization.RegionInfo"/> by <see cref="System.Globalization.CultureInfo.LCID"/>
    /// succeeds without throwing. Assemblies calling <c>CultureInfo.GetCultures</c> are redirected
    /// here when they load or are prepared for standalone player builds (Unbound.Host.FrameworkShims).
    /// </summary>
    public static class MonoCultureInfo
    {
        const int LocaleCustomDefault = 0x0C00;
        const int LocaleCustomUnspecified = 0x1000;
        const int LocaleCustomUiDefault = 0x1400;

        static bool IsCustomPlaceholderLcid(int lcid) =>
            lcid == LocaleCustomUnspecified || lcid == LocaleCustomDefault || lcid == LocaleCustomUiDefault;

        public static System.Globalization.CultureInfo[] GetCultures(System.Globalization.CultureTypes types)
        {
            var raw = System.Globalization.CultureInfo.GetCultures(types);
            int count = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                if (!IsCustomPlaceholderLcid(raw[i].LCID))
                    count++;
            }
            if (count == raw.Length)
                return raw;
            if (count == 0)
                return Array.Empty<System.Globalization.CultureInfo>();
            var filtered = new System.Globalization.CultureInfo[count];
            int dst = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                if (!IsCustomPlaceholderLcid(raw[i].LCID))
                    filtered[dst++] = raw[i];
            }
            return filtered;
        }
    }
}
