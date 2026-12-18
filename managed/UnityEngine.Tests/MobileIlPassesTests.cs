using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Mono.Cecil;
using Unbound.Host;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    public sealed class MobileIlPassesTests
    {
        [Fact]
        public void RewriteMobileAssemblies_RunsAllEightCecilPassesAndEmitsEngineMathWhenOptedIn()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"unbound_mobile_il_passes_{Guid.NewGuid():N}");
            string facadeDir = Path.Combine(tempDir, "facades");
            string gameDir = Path.Combine(tempDir, "game");
            Directory.CreateDirectory(facadeDir);
            Directory.CreateDirectory(gameDir);

            bool prevMonoFloats = Compat.MonoFloats;
            try
            {
                // Seed checked-members.txt so LifetimeChecks instruments Transform.get_position.
                File.WriteAllText(
                    Path.Combine(facadeDir, "checked-members.txt"),
                    "UnityEngine.Transform::get_position()\n");

                // 1. Game assembly exercising FrameworkShims (Stopwatch.Frequency), NumberFormatShims
                //    (float.ToString + BCL enum DayOfWeek.ToString), WideFloats (Vector3.Dot + float
                //    arithmetic), LifetimeChecks (Transform.position), and NativeCallbacks
                //    (Marshal.GetFunctionPointerForDelegate).
                const string gameSource = @"
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;

public static class MobileProbe
{
    public static long Freq() => Stopwatch.Frequency;
    public static string FormatFloat(float v) => v.ToString();
    public static string FormatEnum(DayOfWeek d) => d.ToString();
    public static float Dot(Vector3 a, Vector3 b) => Vector3.Dot(a, b);
    public static float SumWide(float a, float b, float c) => a * b + c;
    public static Vector3 ReadPos(Transform t) => t.position;
    public static string[] Args() => Environment.GetCommandLineArgs();
    public static IntPtr KeepCallback(Action cb) => Marshal.GetFunctionPointerForDelegate(cb);
}
";
                var (gameBytes, _) = WideFloatsTests.Emit(
                    WideFloatsTests.Compilation(gameSource, OptimizationLevel.Release, "MobileProbeGame", engine: true));
                string gameDllPath = Path.Combine(gameDir, "MobileProbeGame.dll");
                File.WriteAllBytes(gameDllPath, gameBytes);

                // 2. Opt in to Mono float evaluation (UNBOUND_MONO_FLOATS=1) for 6000.0.71f1 and pass
                //    EMPTY SearchDirectories to confirm RewriteMobileAssemblies automatically adds
                //    UnityEngine + .NET BCL directories (needed on iOS for BCL enum resolution,
                //    LifetimeChecks, and MissingImplementations).
                Compat.MonoFloats = true;
                var resp = BuildCallbacksHost.RewriteMobileAssemblies(new RewriteMobileAssembliesRequest
                {
                    Directory = gameDir,
                    FacadeDir = facadeDir,
                    UnityRelease = "6000.0.71f1",
                    Platform = "iOS",
                    SearchDirectories = new List<string>(),
                    PluginDllNames = new List<string>(),
                });

                Assert.Equal(11, resp.PassesExecuted.Count);
                Assert.Equal(
                    new[]
                    {
                        "ModuleNestedTypes",
                        "GenericConstraints",
                        "AccessChecks",
                        "NativeCallbacks",
                        "FrameworkShims",
                        "NumberFormatShims",
                        "WideFloats",
                        "LifetimeChecks",
                        "MissingImplementations",
                        "GenericInterfaceDelegates",
                        "GenericRecursionCycleBreaker",
                    },
                    resp.PassesExecuted);
                Assert.True(resp.Rewritten >= 1, "expected MobileProbeGame.dll to be rewritten");
                Assert.Equal("Unbound.EngineMath.dll", resp.EngineMathDll);
                string engineMathPath = Path.Combine(gameDir, "Unbound.EngineMath.dll");
                Assert.True(File.Exists(engineMathPath), "expected Unbound.EngineMath.dll next to rewritten mobile DLLs");

                // Inspect rewritten IL to verify each pass left its expected transformation.
                byte[] rewritten = File.ReadAllBytes(gameDllPath);
                using (var module = ModuleDefinition.ReadModule(new MemoryStream(rewritten)))
                {
                    // LifetimeChecks added <Unbound>LifetimeCalls helper type.
                    Assert.NotNull(module.GetType(Unbound.Runtime.Lifetime.CallsType));

                    // NumberFormatShims.TryRedirectForPlayer must NOT emit the hot-reload-only holder type.
                    Assert.Null(module.GetType("<Unbound>NumberFormatShims"));

                    // WideFloats added assembly reference to Unbound.EngineMath.
                    Assert.Contains(module.AssemblyReferences, r => r.Name == "Unbound.EngineMath");

                    var probeType = module.GetType("MobileProbe");
                    Assert.NotNull(probeType);

                    // FrameworkShims.RedirectForPlayer redirected Stopwatch.Frequency to MonoStopwatch.Frequency.
                    var freq = probeType!.Methods.Single(m => m.Name == "Freq");
                    Assert.Contains(freq.Body.Instructions, i => i.Operand is FieldReference f && f.DeclaringType.FullName == "Unbound.MonoStopwatch");

                    // FrameworkShims.RedirectForPlayer did NOT redirect Editor-only Environment.GetCommandLineArgs.
                    var args = probeType.Methods.Single(m => m.Name == "Args");
                    Assert.Contains(args.Body.Instructions, i => i.Operand is MethodReference mr && mr.DeclaringType.FullName == "System.Environment" && mr.Name == "GetCommandLineArgs");

                    // NumberFormatShims redirected float.ToString and BCL enum DayOfWeek.ToString to
                    // Unbound.MonoNumberFormat (confirming BCL dir was auto-added even with empty SearchDirectories).
                    var fmt = probeType.Methods.Single(m => m.Name == "FormatFloat");
                    Assert.Contains(fmt.Body.Instructions, i => i.Operand is MethodReference mr && mr.DeclaringType.FullName == "Unbound.MonoNumberFormat");
                    var fmtEnum = probeType.Methods.Single(m => m.Name == "FormatEnum");
                    Assert.Contains(fmtEnum.Body.Instructions, i => i.Operand is MethodReference mr && mr.DeclaringType.FullName == "Unbound.MonoNumberFormat" && mr.Name == "ConstrainedToString");

                    // NativeCallbacks routed Marshal.GetFunctionPointerForDelegate through the keepalive helper.
                    var keepCb = probeType.Methods.Single(m => m.Name == "KeepCallback");
                    Assert.Contains(keepCb.Body.Instructions, i => i.Operand is MethodReference mr && mr.Name == "GetFunctionPointerForDelegate" && mr.DeclaringType.FullName != "System.Runtime.InteropServices.Marshal");

                    // WideFloats widened SumWide with conv.r8 and redirected Vector3.Dot to Unbound.EngineMath.
                    var dot = probeType.Methods.Single(m => m.Name == "Dot");
                    Assert.Contains(dot.Body.Instructions, i => i.Operand is MethodReference mr && mr.DeclaringType.FullName == "Unbound.EngineMath");
                    var sumWide = probeType.Methods.Single(m => m.Name == "SumWide");
                    Assert.Contains(sumWide.Body.Instructions, i => i.OpCode == Mono.Cecil.Cil.OpCodes.Conv_R8);
                }

                // Execute rewritten assembly with Unbound.EngineMath.dll in an isolated ALC to confirm
                // the rewritten IL is valid and runs cleanly.
                var alc = new AssemblyLoadContext("MobileIlPassesProbe", isCollectible: true);
                try
                {
                    alc.Resolving += (ctx, name) =>
                        name.Name == "Unbound.EngineMath"
                            ? ctx.LoadFromStream(new MemoryStream(File.ReadAllBytes(engineMathPath)))
                            : null;
                    var asm = alc.LoadFromStream(new MemoryStream(rewritten));
                    var probe = asm.GetType("MobileProbe")!;
                    var dotRes = (float)probe.GetMethod("Dot")!.Invoke(null, new object[] { new Vector3(1f, 2f, 3f), new Vector3(4f, 5f, 6f) })!;
                    Assert.Equal(32f, dotRes);
                    var strRes = (string)probe.GetMethod("FormatFloat")!.Invoke(null, new object[] { 1.5f })!;
                    Assert.Equal("1.5", strRes);
                    var enumRes = (string)probe.GetMethod("FormatEnum")!.Invoke(null, new object[] { DayOfWeek.Monday })!;
                    Assert.Equal("Monday", enumRes);
                }
                finally
                {
                    alc.Unload();
                }

                // Control 1: default mobile mode (MonoFloats=false) does NOT emit Unbound.EngineMath.dll,
                // while still running FrameworkShims, NumberFormatShims, and LifetimeChecks.
                Compat.MonoFloats = false;
                string defaultDir = Path.Combine(tempDir, "default");
                Directory.CreateDirectory(defaultDir);
                File.WriteAllBytes(Path.Combine(defaultDir, "MobileProbeGame.dll"), gameBytes);
                var defaultResp = BuildCallbacksHost.RewriteMobileAssemblies(new RewriteMobileAssembliesRequest
                {
                    Directory = defaultDir,
                    FacadeDir = facadeDir,
                    UnityRelease = "6000.0.71f1",
                    Platform = "Android",
                    SearchDirectories = new List<string>(),
                });
                Assert.Equal(11, defaultResp.PassesExecuted.Count);
                Assert.True(defaultResp.Rewritten >= 1);
                Assert.Null(defaultResp.EngineMathDll);
                Assert.False(File.Exists(Path.Combine(defaultDir, "Unbound.EngineMath.dll")));

                // Control 2: under an unmeasured Unity release family (6000.3.0f1), even with MonoFloats=true,
                // WideFloats must NOT emit Unbound.EngineMath.dll.
                Compat.MonoFloats = true;
                string controlDir = Path.Combine(tempDir, "control");
                Directory.CreateDirectory(controlDir);
                File.WriteAllBytes(Path.Combine(controlDir, "MobileProbeGame.dll"), gameBytes);
                var controlResp = BuildCallbacksHost.RewriteMobileAssemblies(new RewriteMobileAssembliesRequest
                {
                    Directory = controlDir,
                    FacadeDir = facadeDir,
                    UnityRelease = "6000.3.0f1",
                    Platform = "Android",
                    SearchDirectories = new List<string>(),
                });
                Assert.Equal(11, controlResp.PassesExecuted.Count);
                Assert.Null(controlResp.EngineMathDll);
                Assert.False(File.Exists(Path.Combine(controlDir, "Unbound.EngineMath.dll")));
            }
            finally
            {
                Compat.MonoFloats = prevMonoFloats;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void RewriteMobileAssemblies_RepairsMissingImplementationsOnlyForListedPlugins()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"unbound_mobile_missing_impl_{Guid.NewGuid():N}");
            string pluginDir = Path.Combine(tempDir, "plugin");
            string gameOnlyDir = Path.Combine(tempDir, "game_only");
            Directory.CreateDirectory(pluginDir);
            Directory.CreateDirectory(gameOnlyDir);

            try
            {
                byte[] coreOld = BuildDll("MobileCore", @"
namespace MobileCore
{
    public abstract class Shape { public abstract float Area(); }
}");
                byte[] coreNew = BuildDll("MobileCore", @"
namespace MobileCore
{
    public abstract class Shape { public abstract float Area(float scale); }
}");
                byte[] stalePlugin = BuildDll("StalePlugin", @"
namespace StalePlugin
{
    public sealed class Circle : MobileCore.Shape
    {
        public override float Area() => 3f;
    }
}", coreOld);

                // Listed in PluginDllNames -> MissingImplementations.Repair adds stub for Area(float)
                // even when SearchDirectories is empty (BCL + directory auto-resolved).
                File.WriteAllBytes(Path.Combine(pluginDir, "MobileCore.dll"), coreNew);
                File.WriteAllBytes(Path.Combine(pluginDir, "StalePlugin.dll"), stalePlugin);
                var pluginResp = BuildCallbacksHost.RewriteMobileAssemblies(new RewriteMobileAssembliesRequest
                {
                    Directory = pluginDir,
                    UnityRelease = "6000.0.71f1",
                    Platform = "iOS",
                    SearchDirectories = new List<string>(),
                    PluginDllNames = new List<string> { "StalePlugin.dll" },
                });
                Assert.True(pluginResp.Rewritten >= 1);
                using (var mod = ModuleDefinition.ReadModule(Path.Combine(pluginDir, "StalePlugin.dll")))
                {
                    var circle = mod.GetType("StalePlugin.Circle");
                    Assert.NotNull(circle);
                    Assert.Contains(circle!.Methods, m => m.Name.StartsWith("<Unbound>Missing.", StringComparison.Ordinal) && m.Parameters.Count == 1);
                }

                // Control: empty PluginDllNames -> MissingImplementations.Repair must NOT rewrite game DLLs.
                File.WriteAllBytes(Path.Combine(gameOnlyDir, "MobileCore.dll"), coreNew);
                File.WriteAllBytes(Path.Combine(gameOnlyDir, "StalePlugin.dll"), stalePlugin);
                BuildCallbacksHost.RewriteMobileAssemblies(new RewriteMobileAssembliesRequest
                {
                    Directory = gameOnlyDir,
                    UnityRelease = "6000.0.71f1",
                    Platform = "Android",
                    SearchDirectories = new List<string>(),
                    PluginDllNames = new List<string>(),
                });
                using (var mod = ModuleDefinition.ReadModule(Path.Combine(gameOnlyDir, "StalePlugin.dll")))
                {
                    var circle = mod.GetType("StalePlugin.Circle");
                    Assert.NotNull(circle);
                    Assert.DoesNotContain(circle!.Methods, m => m.Name.StartsWith("<Unbound>Missing.", StringComparison.Ordinal));
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void GenericInterfaceDelegates_PromotesPrivateGenericInterfaceDelegateTargetsToVirtual()
        {
            const string src = @"
using System;

public class Emitter
{
    public event Action<Emitter> Loaded;
    public void Fire() => Loaded?.Invoke(this);
}

public interface IBaseRenderer<T> where T : IBaseRenderer<T>
{
    int CallCount { get; set; }
    protected void Register(Emitter e) => CallCount++;
}

public interface INonGeneric
{
    public void Bind(Emitter e) => e.Loaded += OnNonGeneric;
    private void OnNonGeneric(Emitter e) { }
}

public interface IActorRenderer<T> : IBaseRenderer<T> where T : IActorRenderer<T>
{
    Emitter Host { get; }
    public void Enable() => Host.Loaded += OnLoaded;
    public void Disable() => Host.Loaded -= OnLoaded;
    public void DirectCall() => OnLoaded(Host);
    public void BindProtected() => Host.Loaded += OnProtected;
    public void BindStatic() => Host.Loaded += OnStatic;
    private void OnLoaded(Emitter e) => Register(e);
    protected void OnProtected(Emitter e) => Register(e);
    private static void OnStatic(Emitter e) { }
    private void UntouchedHelper() { }
}

public sealed class Impl : IActorRenderer<Impl>
{
    public Emitter Host { get; } = new Emitter();
    public int CallCount { get; set; }
}

public static class Harness
{
    public static int Run()
    {
        var impl = new Impl();
        IActorRenderer<Impl> r = impl;
        r.Enable();
        impl.Host.Fire();
        r.DirectCall();
        r.Disable();
        impl.Host.Fire();
        return impl.CallCount;
    }
}
";
            byte[] original = BuildDll("GenericDimDelegateTest", src);
            byte[] repaired = GenericInterfaceDelegates.Repair(original);
            Assert.NotSame(original, repaired);

            // Idempotence: running again on repaired image returns the exact same reference.
            Assert.Same(repaired, GenericInterfaceDelegates.Repair(repaired));

            // Control: clean assembly without generic interfaces stays untouched.
            byte[] clean = BuildDll("CleanNoDimTest", "public static class C { public static int X() => 1; }");
            Assert.Same(clean, GenericInterfaceDelegates.Repair(clean));

            using (var mod = ModuleDefinition.ReadModule(new MemoryStream(repaired)))
            {
                var iface = mod.GetType("IActorRenderer`1");
                Assert.NotNull(iface);

                var onLoaded = iface!.Methods.Single(m => m.Name == "OnLoaded");
                Assert.True(onLoaded.IsVirtual);
                Assert.True(onLoaded.IsNewSlot);
                Assert.True(onLoaded.IsFamily);

                var untouched = iface.Methods.Single(m => m.Name == "UntouchedHelper");
                Assert.False(untouched.IsVirtual);
                Assert.True(untouched.IsPrivate);

                // Controls: static method on generic interface, already-virtual protected method,
                // and private method on non-generic interface must NOT be rewritten.
                var staticMethod = iface.Methods.Single(m => m.Name == "OnStatic");
                Assert.False(staticMethod.IsVirtual);
                Assert.True(staticMethod.IsStatic);
                var bindStatic = iface.Methods.Single(m => m.Name == "BindStatic");
                Assert.Contains(bindStatic.Body.Instructions, i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldftn);

                var protectedMethod = iface.Methods.Single(m => m.Name == "OnProtected");
                Assert.True(protectedMethod.IsVirtual);
                Assert.True(protectedMethod.IsFamily);

                var nonGeneric = mod.GetType("INonGeneric");
                Assert.NotNull(nonGeneric);
                var nonGenericPrivate = nonGeneric!.Methods.Single(m => m.Name == "OnNonGeneric");
                Assert.False(nonGenericPrivate.IsVirtual);
                Assert.True(nonGenericPrivate.IsPrivate);

                foreach (string mName in new[] { "Enable", "Disable" })
                {
                    var m = iface.Methods.Single(x => x.Name == mName);
                    Assert.DoesNotContain(m.Body.Instructions, i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldftn);
                    Assert.Contains(m.Body.Instructions, i => i.OpCode.Code == Mono.Cecil.Cil.Code.Dup);
                    Assert.Contains(m.Body.Instructions, i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldvirtftn);
                }

                var direct = iface.Methods.Single(x => x.Name == "DirectCall");
                Assert.Contains(direct.Body.Instructions, i => i.OpCode.Code == Mono.Cecil.Cil.Code.Callvirt
                    && i.Operand is MethodReference mr && mr.Name == "OnLoaded");
            }

            // Runtime execution: subscribe (+1), direct call (+1), unsubscribe (fire -> +0) == 2.
            UnityEngine.Tests.CollectibleContexts.Use("GenericDimDelegateRun", ctx =>
            {
                var asm = ctx.LoadFromStream(new MemoryStream(repaired));
                var result = (int)asm.GetType("Harness")!.GetMethod("Run")!.Invoke(null, null)!;
                Assert.Equal(2, result);
            });
        }

        [Fact]
        public void GenericRecursionCycleBreaker_RelocatesDirectMutualAndStructCyclesAndPreservesSemantics()
        {
            const string src = @"
using System;
using System.Collections.Generic;
using System.Linq;

public interface IChain<T>
{
    T Value { get; }
}

public class Chain<T> : IChain<T>
{
    private readonly T _value;
    public T Value => _value;

    private Chain(T value) => _value = value;
    public static Chain<T> Resolved(T value) => new Chain<T>(value);

        // Direct self-expanding static method with 2-level nested closures (outer + inner lambda),
        // private ctor/helper, and 4+ arguments.
        public static IChain<IEnumerable<T>> Combine(IEnumerable<IChain<T>> items, int a, int b, int c)
        {
            var arr = items.ToArray();
            if (arr.Length == 0)
                return Chain<IEnumerable<T>>.Resolved(Enumerable.Empty<T>());
            var list = new List<T>(arr.Length);
            int extra = a + b + c;
            Action<IChain<T>, int> collect = (item, idx) =>
            {
                Func<T> read = () => idx >= 0 && extra >= 0 ? item.Value : default!;
                list.Add(read());
            };
            for (int i = 0; i < arr.Length; i++)
                collect(arr[i], i);
            return CreateWrapped(list);
        }

    private static Chain<IEnumerable<T>> CreateWrapped(IEnumerable<T> items) => new Chain<IEnumerable<T>>(items);

    // Direct self-expanding instance method on a reference type.
    public Chain<T[]> WrapAsArray() => new Chain<T[]>(new[] { _value });

    // Non-expanding method: must NOT be rewritten.
    public Chain<T> Identity() => new Chain<T>(_value);
}

public struct ValueBox<T>
{
    public T Item;
    public int Calls;

    // Direct self-expanding instance method on a generic struct (mutates `this` via ref __this).
    public ValueBox<T[]> SnapshotAndBump()
    {
        Calls++;
        return new ValueBox<T[]> { Item = new[] { Item }, Calls = Calls };
    }
}

// Mutual 2-type expanding cycle: MutualA<T> -> MutualB<List<T>> -> MutualA<U>.
public class MutualA<T>
{
    public T Data;
    public MutualB<List<T>> WrapInB() => new MutualB<List<T>> { Payload = new List<T> { Data } };
}

public class MutualB<U>
{
    public U Payload;
    public MutualA<U> UnwrapToA() => new MutualA<U> { Data = Payload };
}

// Constrained generic type with generic method.
public class ConstrainedBox<T> where T : class, new()
{
    public static ConstrainedBox<List<T>> CreateWithExtra<TExtra>(TExtra extra, out string tag)
    {
        tag = typeof(T).Name + "":"" + extra;
        return new ConstrainedBox<List<T>>();
    }
}

public static class CycleHarness
{
    public static string Run()
    {
        var empty = Chain<string>.Combine(Array.Empty<IChain<string>>(), 1, 2, 3);
        var combined = Chain<string>.Combine(new IChain<string>[] { Chain<string>.Resolved(""a""), Chain<string>.Resolved(""b"") }, 1, 2, 3);
        var wrapped = Chain<int>.Resolved(42).WrapAsArray();
        var id = Chain<int>.Resolved(7).Identity();

        var vb = new ValueBox<int> { Item = 9, Calls = 1 };
        var snap = vb.SnapshotAndBump();

        var ma = new MutualA<string> { Data = ""hi"" };
        var back = ma.WrapInB().UnwrapToA();

        var cb = ConstrainedBox<object>.CreateWithExtra(99, out string tag);
        return $""{empty.Value.Count()}|{string.Join("","", combined.Value)}|{wrapped.Value[0]}|{id.Value}|{vb.Calls}|{snap.Item[0]}|{back.Data[0]}|{cb != null}|{tag}"";
    }
}
";
            string tempDir = Path.Combine(Path.GetTempPath(), $"unbound_cycle_breaker_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                string runtimeDir = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
                // External base assembly to test refusal controls (external `protected` / `protected internal`
                // and `base.VirtualMethod()` must NOT be relocated to the sibling trampoline).
                const string extSrc = @"
public class ExternalBase<T>
{
    protected class ProtectedNested { }
    protected internal class ProtectedInternalNested { }
    protected virtual int Compute() => 1;
    protected internal int ProtectedInternalHelper() => 2;
}
";
                byte[] extBytes = BuildDll("ExternalBaseLib", extSrc);
                File.WriteAllBytes(Path.Combine(tempDir, "ExternalBaseLib.dll"), extBytes);
                AccessChecks.SetSearchDirectories(
                    new[] { tempDir, runtimeDir },
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

                byte[] original = BuildDll("GenericCycleTest", src);
                byte[] repaired = GenericRecursionCycleBreaker.Repair(original);
                Assert.NotSame(original, repaired);

                // Idempotence: running again on repaired image returns exact same reference.
                Assert.Same(repaired, GenericRecursionCycleBreaker.Repair(repaired));

                // Controls: clean generic type without expanding cycles and non-cycling wrapper stay untouched.
                const string cleanSrc = @"
using System.Collections.Generic;
public class PlainBox<T>
{
    public T Value;
    public PlainBox<T> Copy() => new PlainBox<T> { Value = Value };
    public List<T[]> OneWay() => new List<T[]> { new[] { Value } };
}
";
                byte[] clean = BuildDll("CleanGenericNoCycle", cleanSrc);
                Assert.Same(clean, GenericRecursionCycleBreaker.Repair(clean));

                // Refusal controls: methods calling `base.VirtualMethod()` or external `protected internal`
                // members must NOT be relocated (so accessibility and ECMA-335 verification hold).
                const string unsafeSrc = @"
using System.Collections.Generic;
public class DerivedUnsafe<T> : ExternalBase<T>
{
    protected override int Compute() => 10;
    public DerivedUnsafe<List<T>> CallsBaseVirtual()
    {
        _ = base.Compute();
        return new DerivedUnsafe<List<T>>();
    }
    public DerivedUnsafe<List<T>> CallsExternalProtectedInternal()
    {
        _ = ProtectedInternalHelper();
        return new DerivedUnsafe<List<T>>();
    }
    protected DerivedUnsafe<List<T>> UsesExternalProtectedNestedParam(ProtectedNested _)
    {
        return new DerivedUnsafe<List<T>>();
    }
    protected DerivedUnsafe<List<T>> UsesExternalProtectedInternalConstraint<U>() where U : ProtectedInternalNested
    {
        return new DerivedUnsafe<List<T>>();
    }
}
";
                byte[] unsafeAsm = BuildDll("UnsafeRelocationControls", unsafeSrc, extBytes);
                Assert.Same(unsafeAsm, GenericRecursionCycleBreaker.Repair(unsafeAsm));

                // Edge cases: `starg`/`ldarga`, long branch widening past 127 bytes, and Portable PDB round-trip.
                const string edgeSrc = @"
using System;
using System.Collections.Generic;
public class EdgeCycle<T>
{
    public static EdgeCycle<List<T>> MutateArgAndBranch(int x, ref int y, int a, int b)
    {
        x = x + a + b;
        Mutate(ref x);
        y += x;
        int acc = 0;
        if (x > 0)
        {
            acc += x + 1; acc += x + 2; acc += x + 3; acc += x + 4; acc += x + 5;
            acc += x + 6; acc += x + 7; acc += x + 8; acc += x + 9; acc += x + 10;
            acc += x + 11; acc += x + 12; acc += x + 13; acc += x + 14; acc += x + 15;
            acc += x + 16; acc += x + 17; acc += x + 18; acc += x + 19; acc += x + 20;
        }
        y += acc;
        return new EdgeCycle<List<T>>();
    }
    static void Mutate(ref int v) => v *= 2;
}
";
                var (edgeBytes, edgePdb) = BuildDllWithPdb("EdgeCyclePdbTest", edgeSrc);
                AccessChecks.Symbols = edgePdb;
                byte[] edgeRepaired;
                try
                {
                    edgeRepaired = GenericRecursionCycleBreaker.Repair(edgeBytes);
                }
                finally
                {
                    AccessChecks.Symbols = null;
                }
                Assert.NotSame(edgeBytes, edgeRepaired);
                UnityEngine.Tests.CollectibleContexts.Use("EdgeCycleRun", ctx =>
                {
                    var asm = ctx.LoadFromStream(new MemoryStream(edgeRepaired));
                    var edgeType = asm.GetType("EdgeCycle`1")!.MakeGenericType(typeof(int));
                    object?[] callArgs = { 1, 5, 2, 3 };
                    var ret = edgeType.GetMethod("MutateArgAndBranch")!.Invoke(null, callArgs);
                    Assert.NotNull(ret);
                    // x = (1+2+3)*2 = 12; y = 5 + 12 + sum(12+1..12+20) = 17 + 20*12 + 210 = 467
                    Assert.Equal(467, callArgs[1]);
                });

                using (var mod = ModuleDefinition.ReadModule(new MemoryStream(repaired)))
                {
                    var iface = mod.GetType(GenericRecursionCycleBreaker.TrampolineInterfaceName);
                    var impl = mod.GetType(GenericRecursionCycleBreaker.TrampolineImplName);
                    Assert.NotNull(iface);
                    Assert.NotNull(impl);
                    Assert.True(iface!.IsInterface);
                    Assert.True(impl!.IsSealed);

                    // Chain<T>.Combine, CreateWrapped, WrapAsArray should be forwarding stubs via callvirt to trampoline.
                    var chain = mod.GetType("Chain`1")!;
                    foreach (string mName in new[] { "Combine", "CreateWrapped", "WrapAsArray" })
                    {
                        var m = chain.Methods.Single(x => x.Name == mName);
                        Assert.Contains(m.Body.Instructions, i => i.OpCode.Code == Mono.Cecil.Cil.Code.Callvirt
                            && i.Operand is MethodReference mr
                            && mr.DeclaringType.Name == GenericRecursionCycleBreaker.TrampolineInterfaceName);
                        Assert.Empty(m.Body.Variables);
                    }

                    // Chain<T>.Identity is non-expanding and must NOT be routed through the trampoline.
                    var identity = chain.Methods.Single(x => x.Name == "Identity");
                    Assert.DoesNotContain(identity.Body.Instructions, i => i.OpCode.Code == Mono.Cecil.Cil.Code.Callvirt
                        && i.Operand is MethodReference mr
                        && mr.DeclaringType.Name == GenericRecursionCycleBreaker.TrampolineInterfaceName);

                    // Exclusively owned 2-level nested display classes for Chain<T>.Combine must be
                    // de-marked (renamed out of `<>c__DisplayClass*` and stripped of `[CompilerGenerated]`)
                    // so NativeAOT's `CompilerGeneratedState.TypeCache` does not throw KeyNotFoundException.
                    var demarkedClosures = chain.NestedTypes
                        .Where(t => t.Name.StartsWith("__UnboundCycleClosure_", StringComparison.Ordinal))
                        .ToList();
                    Assert.True(demarkedClosures.Count >= 2, $"expected >= 2 de-marked nested closures, got {demarkedClosures.Count}");
                    Assert.DoesNotContain(chain.NestedTypes, t => t.Name.Contains("DisplayClass", StringComparison.Ordinal));
                    foreach (var c in demarkedClosures)
                    {
                        Assert.DoesNotContain(c.CustomAttributes, a => a.AttributeType.Name == "CompilerGeneratedAttribute");
                    }

                    // ValueBox<T>.SnapshotAndBump should be routed through the trampoline with ref ValueBox<T>.
                    var valueBox = mod.GetType("ValueBox`1")!;
                    var snapMethod = valueBox.Methods.Single(x => x.Name == "SnapshotAndBump");
                    Assert.Contains(snapMethod.Body.Instructions, i => i.OpCode.Code == Mono.Cecil.Cil.Code.Callvirt
                        && i.Operand is MethodReference mr
                        && mr.DeclaringType.Name == GenericRecursionCycleBreaker.TrampolineInterfaceName);

                    // MutualA<T>.WrapInB should be routed through the trampoline.
                    var mutualA = mod.GetType("MutualA`1")!;
                    var wrapInB = mutualA.Methods.Single(x => x.Name == "WrapInB");
                    Assert.Contains(wrapInB.Body.Instructions, i => i.OpCode.Code == Mono.Cecil.Cil.Code.Callvirt
                        && i.Operand is MethodReference mr
                        && mr.DeclaringType.Name == GenericRecursionCycleBreaker.TrampolineInterfaceName);
                }

                UnityEngine.Tests.CollectibleContexts.Use("GenericCycleRun", ctx =>
                {
                    var asm = ctx.LoadFromStream(new MemoryStream(repaired));
                    var result = (string)asm.GetType("CycleHarness")!.GetMethod("Run")!.Invoke(null, null)!;
                    Assert.Equal("0|a,b|42|7|2|9|hi|True|Object:99", result);
                });
            }
            finally
            {
                AccessChecks.SetSearchDirectories(
                    Array.Empty<string>(),
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
                AccessChecks.ReleaseResolved();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        static (byte[] Image, byte[] Pdb) BuildDllWithPdb(string name, string source, params byte[][] references)
        {
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
                .Concat(references.Select(r => MetadataReference.CreateFromImage(r)));
            var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                name,
                new[] { Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source, path: $"{name}.cs", encoding: System.Text.Encoding.UTF8) },
                refs,
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            using var pdb = new MemoryStream();
            var result = compilation.Emit(
                image,
                pdb,
                options: new Microsoft.CodeAnalysis.Emit.EmitOptions(
                    debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb));
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            return (image.ToArray(), pdb.ToArray());
        }

        static byte[] BuildDll(string name, string source, params byte[][] references)
        {
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
                .Concat(references.Select(r => MetadataReference.CreateFromImage(r)));
            var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                name,
                new[] { Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source) },
                refs,
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            var result = compilation.Emit(image);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            return image.ToArray();
        }
    }
}
