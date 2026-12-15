using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Unbound.Host;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>Marshal.GetFunctionPointerForDelegate of a delegate of a generic type, which the
    /// Editor's Mono marshals and .NET refuses: game assemblies' calls are redirected to
    /// Unbound.MonoMarshal (tests/projects/pluginbundle `callback.generic`).</summary>
    public class GenericCallbackTests
    {
        const string Source = @"
using System;
using System.Runtime.InteropServices;
public delegate void Plain(int x);
public delegate void Marshalled<T>([MarshalAs(UnmanagedType.I1)] bool ok, T data);
[UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
public delegate void Wide<T>(string text, T data);
public struct Flags { public bool On; public int Count; }
public delegate void Touch<T>([In] ref Flags flags, T data);
public static class Probe
{
    public static string Received = ""not called"";
    static readonly Action<string, int, string> s_Callback = (a, b, c) => Received = a + ""|"" + b + ""|"" + c;
    static readonly Func<int, int> s_Twice = x => 2 * x;
    public static IntPtr Generic() => Marshal.GetFunctionPointerForDelegate(s_Callback);
    static void Record(string a, int b, string c) => Received = a + ""/"" + b + ""/"" + c;
    // A temporary delegate of a static method, as plugins pass one.
    public static IntPtr Temporary() => Marshal.GetFunctionPointerForDelegate(new Action<string, int, string>(Record));
    public static IntPtr AsDelegate() => Marshal.GetFunctionPointerForDelegate((Delegate)s_Twice);
    public static int Seen;
    static void Store(int x) => Seen = x;
    // A temporary delegate of a non-generic type: .NET's own marshalling, kept alive as under Mono.
    public static IntPtr TemporaryPlain() => Marshal.GetFunctionPointerForDelegate(new Plain(Store));
    static void Ignore(bool ok, int data) { }
    public static string WideText;
    static void ReadWide(string text, int data) => WideText = text + ""/"" + data;
    static readonly Wide<int> s_Wide = ReadWide;
    public static IntPtr WideCallback() => Marshal.GetFunctionPointerForDelegate(s_Wide);
    // Flags is not blittable (bool): an [In] parameter is marshalled in only, so the change does not
    // reach the caller's memory.
    public static string Touched;
    static void Change(ref Flags flags, int data)
    {
        Touched = flags.On + ""/"" + flags.Count + ""/"" + data;
        flags.Count = data;
    }
    static readonly Touch<int> s_Touch = Change;
    public static IntPtr TouchCallback() => Marshal.GetFunctionPointerForDelegate(s_Touch);
    // Marshal.GetFunctionPointerForDelegate as a method group.
    public static IntPtr Group()
    {
        Func<Delegate, IntPtr> pointer = Marshal.GetFunctionPointerForDelegate;
        return pointer(s_Callback);
    }
    // A P/Invoke taking a delegate of a generic type: libc's qsort with its comparison.
    [DllImport(""libc"")] static extern void qsort(IntPtr items, UIntPtr count, UIntPtr size, Func<IntPtr, IntPtr, int> compare);
    public static unsafe string Sorted()
    {
        var items = new[] { 3, 1, 2 };
        fixed (int* first = items)
            qsort((IntPtr)first, (UIntPtr)3, (UIntPtr)4, (a, b) => *(int*)a - *(int*)b);
        return string.Join("","", items);
    }
    // A null delegate of a generic type passed to the P/Invoke (no item to compare, so qsort
    // never calls it): it reaches the native function as 0.
    public static void SortNothing() => qsort(IntPtr.Zero, UIntPtr.Zero, (UIntPtr)4, null);
    // Non-by-value delegate P/Invoke parameters (ref/array) must not be rewritten into invalid IL.
    [DllImport(""libc"")] public static extern void non_value_ref_delegate(ref Plain cb);
    [DllImport(""libc"")] public static extern void non_value_array_delegate(Plain[] cbs);
    public static IntPtr WithMarshalling() => Marshal.GetFunctionPointerForDelegate(new Marshalled<int>(Ignore));
}";

        static Assembly Compiled(bool redirected)
        {
            var image = WideFloatsTests.Emit(WideFloatsTests.Compilation(Source, OptimizationLevel.Release, "GenericCallbackProbe")).Image;
            // Not collectible, as the game's load context: the emitted callback types reference its types.
            // As the game's loader filters images: P/Invokes first, then framework calls.
            return new System.Runtime.Loader.AssemblyLoadContext("generic callbacks " + Guid.NewGuid())
                .LoadFromStream(new System.IO.MemoryStream(redirected ? FrameworkShims.Redirect(NativeCallbacks.KeepAlive(image)) : image));
        }

        static object Call(Assembly assembly, string method)
        {
            try { return assembly.GetType("Probe")!.GetMethod(method)!.Invoke(null, null)!; }
            catch (TargetInvocationException e) { throw e.InnerException!; }
        }

        [Fact]
        public unsafe void AGenericDelegateBecomesANativeCallback()
        {
            var probe = Compiled(redirected: true);
            var pointer = (IntPtr)Call(probe, "Generic");
            Assert.Equal(pointer, (IntPtr)Call(probe, "Generic")); // one callable delegate per delegate
            var first = Marshal.StringToHGlobalAnsi("native");
            var last = Marshal.StringToHGlobalAnsi("call");
            try { ((delegate* unmanaged<IntPtr, int, IntPtr, void>)pointer)(first, 17, last); }
            finally
            {
                Marshal.FreeHGlobal(first);
                Marshal.FreeHGlobal(last);
            }
            Assert.Equal("native|17|call", probe.GetType("Probe")!.GetField("Received")!.GetValue(null));
            // A temporary delegate stays callable after collections, as under Mono.
            var temporary = (IntPtr)Call(probe, "Temporary");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            first = Marshal.StringToHGlobalAnsi("later");
            try { ((delegate* unmanaged<IntPtr, int, IntPtr, void>)temporary)(first, 3, first); }
            finally { Marshal.FreeHGlobal(first); }
            Assert.Equal("later/3/later", probe.GetType("Probe")!.GetField("Received")!.GetValue(null));
            // Through the overload taking a Delegate too.
            var twice = (IntPtr)Call(probe, "AsDelegate");
            Assert.Equal(42, ((delegate* unmanaged<int, int>)twice)(21));
        }

        [Fact]
        public unsafe void ATemporaryNonGenericDelegateStaysCallable()
        {
            var probe = Compiled(redirected: true);
            var first = (IntPtr)Call(probe, "TemporaryPlain");
            // A second distinct delegate instance wrapping the same static method must canonicalize
            // to the rooted instance so CoreCLR/NativeAOT's reference-keyed thunk cache never
            // issues a temporary thunk that GC would free on collection.
            var second = (IntPtr)Call(probe, "TemporaryPlain");
            Assert.Equal(first, second);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            ((delegate* unmanaged<int, void>)first)(5);
            Assert.Equal(5, probe.GetType("Probe")!.GetField("Seen")!.GetValue(null));
            ((delegate* unmanaged<int, void>)second)(9);
            Assert.Equal(9, probe.GetType("Probe")!.GetField("Seen")!.GetValue(null));
        }

        [Fact]
        public void NativeCallbackRootsCanonicalizesAndPinsDistinctEqualDelegates()
        {
            static void Target(int x) { _ = x; }

            var canonical1 = (Action<int>)Unbound.NativeCallbackRoots.KeepCanonical(new Action<int>(Target));
            var canonical2 = (Action<int>)Unbound.NativeCallbackRoots.KeepCanonical(new Action<int>(Target));
            Assert.Same(canonical1, canonical2);

            // Direct void Keep() calls must root every distinct delegate instance even when value-equal.
            WeakReference CreateAndPinDistinct()
            {
                var first = new Action<int>(Target);
                var second = new Action<int>(Target);
                Assert.NotSame(first, second);
                Unbound.NativeCallbackRoots.Keep(first);
                Unbound.NativeCallbackRoots.Keep(second);
                return new WeakReference(second);
            }

            var weakSecond = CreateAndPinDistinct();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.True(weakSecond.IsAlive);
        }

        [Fact]
        public unsafe void TheGenericTypesMarshallingAndDirectionsAreKept()
        {
            var probe = Compiled(redirected: true);
            // CharSet.Unicode of [UnmanagedFunctionPointer]: the string arrives as UTF-16.
            var wide = (IntPtr)Call(probe, "WideCallback");
            var text = Marshal.StringToHGlobalUni("h\u00e9llo");
            try { ((delegate* unmanaged[Cdecl]<IntPtr, int, void>)wide)(text, 4); }
            finally { Marshal.FreeHGlobal(text); }
            Assert.Equal("h\u00e9llo/4", probe.GetType("Probe")!.GetField("WideText")!.GetValue(null));
            // An [In] parameter is not written back (its direction is the generic Invoke's).
            var touch = (IntPtr)Call(probe, "TouchCallback");
            var flags = stackalloc int[2] { 1, 1 }; // a 4-byte BOOL and the count, as marshalled
            ((delegate* unmanaged<int*, int, void>)touch)(flags, 99);
            Assert.Equal("True/1/99", probe.GetType("Probe")!.GetField("Touched")!.GetValue(null));
            Assert.Equal(1, flags[1]);
        }

        [Fact]
        public unsafe void AMethodGroupIsRedirectedToo()
        {
            var probe = Compiled(redirected: true);
            var pointer = (IntPtr)Call(probe, "Group");
            var text = Marshal.StringToHGlobalAnsi("group");
            try { ((delegate* unmanaged<IntPtr, int, IntPtr, void>)pointer)(text, 1, text); }
            finally { Marshal.FreeHGlobal(text); }
            Assert.Equal("group|1|group", probe.GetType("Probe")!.GetField("Received")!.GetValue(null));
            Assert.Throws<ArgumentException>(() => Call(Compiled(redirected: false), "Group"));
        }

        [Fact]
        public void APInvokeTakesADelegateOfAGenericType()
        {
            Assert.Equal("1,2,3", Call(Compiled(redirected: true), "Sorted"));
            Assert.Throws<MarshalDirectiveException>(() => Call(Compiled(redirected: false), "Sorted"));
        }

        [Fact]
        public void ANullDelegateOfAGenericTypeReachesThePInvokeAsZero()
        {
            Assert.Null(Call(Compiled(redirected: true), "SortNothing"));
            Assert.Equal(IntPtr.Zero, Unbound.MonoMarshal.ToNative(null));
            Assert.Throws<MarshalDirectiveException>(() => Call(Compiled(redirected: false), "SortNothing"));
        }

        [Fact]
        public void PerParameterMarshallingFailsLoudly()
        {
            var error = Assert.Throws<NotSupportedException>(() => Call(Compiled(redirected: true), "WithMarshalling"));
            Assert.Contains("[MarshalAs]", error.Message);
        }

        [Fact]
        public void RefAndArrayDelegatePInvokesAreNotRewrittenIntoInvalidIl()
        {
            var probe = Compiled(redirected: true);
            var probeType = probe.GetType("Probe")!;
            var refMethod = probeType.GetMethod("non_value_ref_delegate")!;
            var arrayMethod = probeType.GetMethod("non_value_array_delegate")!;
            Assert.True((refMethod.Attributes & MethodAttributes.PinvokeImpl) != 0);
            Assert.True((arrayMethod.Attributes & MethodAttributes.PinvokeImpl) != 0);
            Assert.Null(probeType.GetMethod("non_value_ref_delegate__native", BindingFlags.NonPublic | BindingFlags.Static));
            Assert.Null(probeType.GetMethod("non_value_array_delegate__native", BindingFlags.NonPublic | BindingFlags.Static));
        }

        [Fact]
        public void WithoutTheRedirectNetRefusesIt() =>
            Assert.Throws<ArgumentException>(() => Call(Compiled(redirected: false), "Generic"));
    }
}
