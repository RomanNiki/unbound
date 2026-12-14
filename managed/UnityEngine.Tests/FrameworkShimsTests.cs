using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.CodeAnalysis;
using Mono.Cecil;
using Unbound.Host;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection(CollectibleContexts.Name)]
    public sealed class FrameworkShimsTests
    {
        static byte[] Compile(string source) =>
            WideFloatsTests.Emit(WideFloatsTests.Compilation(source, OptimizationLevel.Release, "FrameworkShimProbe")).Image;

        [Fact]
        public void GenericPluginMethodsWithShimmedNamesStillLoadAndRun()
        {
            var image = Compile("""
                public sealed class Endpoint<TRequest, TResponse>
                {
                    public string GetName() => "endpoint";
                }

                public static class Probe
                {
                    public static string Run() => new Endpoint<int, string>().GetName();
                }
                """);

            var redirected = FrameworkShims.Redirect(image);
            Assert.Same(image, redirected);
            CollectibleContexts.Use(nameof(GenericPluginMethodsWithShimmedNamesStillLoadAndRun), context =>
            {
                var plugin = context.LoadFromStream(new MemoryStream(redirected));
                Assert.Equal("endpoint", plugin.GetType("Probe").GetMethod("Run").Invoke(null, null));
            });
        }

        [Fact]
        public void FrameworkOnlyInstanceOverloadStillRunsThroughItsShim()
        {
            var image = Compile("""
                using System.Reflection;
                using System.Reflection.Emit;

                public static class Probe
                {
                    public static AssemblyBuilder Run() =>
                        AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("ProbeDynamic"), AssemblyBuilderAccess.Run);
                }
                """);

            using var source = new MemoryStream(image);
            using var module = ModuleDefinition.ReadModule(source);
            var run = module.GetType("Probe").Methods.Single(m => m.Name == "Run");
            var call = run.Body.Instructions.Single(i => i.Operand is MethodReference method &&
                method.Name == nameof(AssemblyBuilder.DefineDynamicAssembly));
            var original = (MethodReference)call.Operand;
            var legacy = new MethodReference(original.Name, original.ReturnType, module.ImportReference(typeof(AppDomain)))
            {
                HasThis = true,
            };
            foreach (var parameter in original.Parameters)
                legacy.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
            call.Operand = legacy;
            var currentDomain = typeof(AppDomain).GetProperty(nameof(AppDomain.CurrentDomain)).GetMethod;
            var il = run.Body.GetILProcessor();
            il.InsertBefore(run.Body.Instructions[0], il.Create(Mono.Cecil.Cil.OpCodes.Call, module.ImportReference(currentDomain)));

            using var emitted = new MemoryStream();
            module.Write(emitted);
            var redirected = FrameworkShims.Redirect(emitted.ToArray());
            CollectibleContexts.Use(nameof(FrameworkOnlyInstanceOverloadStillRunsThroughItsShim), context =>
            {
                var plugin = context.LoadFromStream(new MemoryStream(redirected));
                var result = Assert.IsAssignableFrom<AssemblyBuilder>(plugin.GetType("Probe").GetMethod("Run").Invoke(null, null));
                Assert.Equal("ProbeDynamic", result.GetName().Name);
            });
        }

        [Fact]
        public void GCHandleAllocAndFreeRedirectThroughMonoGCHandle()
        {
            var image = Compile("""
                using System;
                using System.Runtime.InteropServices;

                public static class Probe
                {
                    public static bool Run()
                    {
                        var h1 = GCHandle.Alloc("one");
                        var buf = new byte[] { 1, 2, 3, 4 };
                        var h2 = GCHandle.Alloc(buf, GCHandleType.Pinned);
                        Func<object, GCHandle> factory = GCHandle.Alloc;
                        var h3 = factory("three");
                        bool ok = h1.IsAllocated && h2.IsAllocated && h3.IsAllocated
                            && (string)h1.Target == "one"
                            && h2.AddrOfPinnedObject() != IntPtr.Zero
                            && (string)h3.Target == "three";
                        h1.Free();
                        h2.Free();
                        h3.Free();
                        return ok && !h1.IsAllocated && !h2.IsAllocated && !h3.IsAllocated;
                    }
                }
                """);

            var redirected = FrameworkShims.Redirect(image);
            Assert.NotSame(image, redirected);

            using (var ms = new MemoryStream(redirected))
            using (var module = ModuleDefinition.ReadModule(ms))
            {
                var run = module.GetType("Probe").Methods.Single(m => m.Name == "Run");
                var refs = run.Body.Instructions
                    .Select(i => i.Operand as MethodReference)
                    .Where(m => m != null && m.DeclaringType.FullName == typeof(Unbound.MonoGCHandle).FullName)
                    .Select(m => m.Name)
                    .ToList();
                Assert.Equal(3, refs.Count(n => n == nameof(Unbound.MonoGCHandle.Alloc)));
                Assert.Equal(3, refs.Count(n => n == nameof(Unbound.MonoGCHandle.Free)));
            }

            CollectibleContexts.Use(nameof(GCHandleAllocAndFreeRedirectThroughMonoGCHandle), context =>
            {
                var plugin = context.LoadFromStream(new MemoryStream(redirected));
                Assert.True((bool)plugin.GetType("Probe").GetMethod("Run").Invoke(null, null));
            });
        }

        [Fact]
        public void AppDomainAssemblyResolveGuardsSameNameVersionStripAndCycleReentrancy()
        {
            var image = Compile("""
                using System;
                using System.Reflection;

                public static class Probe
                {
                    public static int SameNameCalls;
                    public static int VersionStripCalls;
                    public static int CycleACalls;
                    public static int CycleBCalls;

                    static Assembly OnSameName(object sender, ResolveEventArgs args)
                    {
                        if (!args.Name.StartsWith("MissingSameNameProbe", StringComparison.Ordinal))
                            return null;
                        SameNameCalls++;
                        try { return Assembly.Load(new AssemblyName(args.Name)); }
                        catch { return null; }
                    }

                    static Assembly OnVersionStrip(object sender, ResolveEventArgs args)
                    {
                        if (!args.Name.StartsWith("MissingVersionStripProbe", StringComparison.Ordinal))
                            return null;
                        VersionStripCalls++;
                        var name = args.Name;
                        int comma = name.IndexOf(',');
                        if (comma >= 0) name = name.Substring(0, comma);
                        try { return Assembly.Load(name); }
                        catch { return null; }
                    }

                    static Assembly OnCycle(object sender, ResolveEventArgs args)
                    {
                        if (args.Name.StartsWith("MissingCycleA", StringComparison.Ordinal))
                        {
                            CycleACalls++;
                            try { return Assembly.Load("MissingCycleB"); }
                            catch { return null; }
                        }
                        if (args.Name.StartsWith("MissingCycleB", StringComparison.Ordinal))
                        {
                            CycleBCalls++;
                            try { return Assembly.Load("MissingCycleA"); }
                            catch { return null; }
                        }
                        return null;
                    }

                    public static (int SameName, int VersionStrip, int CycleA, int CycleB) Run()
                    {
                        AppDomain.CurrentDomain.AssemblyResolve += OnSameName;
                        AppDomain.CurrentDomain.AssemblyResolve += OnVersionStrip;
                        AppDomain.CurrentDomain.AssemblyResolve += OnCycle;
                        try
                        {
                            _ = Type.GetType("Ns.Missing, MissingSameNameProbe");
                            _ = Type.GetType("Ns.Missing, MissingVersionStripProbe, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null");
                            _ = Type.GetType("Ns.Missing, MissingCycleA");
                            return (SameNameCalls, VersionStripCalls, CycleACalls, CycleBCalls);
                        }
                        finally
                        {
                            AppDomain.CurrentDomain.AssemblyResolve -= OnSameName;
                            AppDomain.CurrentDomain.AssemblyResolve -= OnVersionStrip;
                            AppDomain.CurrentDomain.AssemblyResolve -= OnCycle;
                        }
                    }
                }
                """);

            var redirected = FrameworkShims.Redirect(image);
            Assert.NotSame(image, redirected);

            using (var ms = new MemoryStream(redirected))
            using (var module = ModuleDefinition.ReadModule(ms))
            {
                var run = module.GetType("Probe").Methods.Single(m => m.Name == "Run");
                var refs = run.Body.Instructions
                    .Select(i => i.Operand as MethodReference)
                    .Where(m => m != null && m.DeclaringType.FullName == typeof(Unbound.MonoAppDomain).FullName)
                    .Select(m => m.Name)
                    .ToList();
                Assert.Equal(3, refs.Count(n => n == nameof(Unbound.MonoAppDomain.add_AssemblyResolve)));
                Assert.Equal(3, refs.Count(n => n == nameof(Unbound.MonoAppDomain.remove_AssemblyResolve)));
            }

            // Control without the shim: raw CoreCLR AppDomain.AssemblyResolve re-enters recursively
            // until the handler itself stops it (otherwise overflowing the stack).
            int unguardedCalls = 0;
            ResolveEventHandler unguarded = (_, args) =>
            {
                if (!args.Name.StartsWith("MissingUnguardedControl", StringComparison.Ordinal))
                    return null;
                unguardedCalls++;
                if (unguardedCalls >= 5) return null;
                try { return Assembly.Load(args.Name); }
                catch { return null; }
            };
            AppDomain.CurrentDomain.AssemblyResolve += unguarded;
            try
            {
                _ = Type.GetType("Ns.Missing, MissingUnguardedControl");
            }
            finally
            {
                AppDomain.CurrentDomain.AssemblyResolve -= unguarded;
            }
            Assert.Equal(5, unguardedCalls);

            int registeredBefore = Unbound.MonoAppDomain.RegisteredCount;
            CollectibleContexts.Use(nameof(AppDomainAssemblyResolveGuardsSameNameVersionStripAndCycleReentrancy), context =>
            {
                var plugin = context.LoadFromStream(new MemoryStream(redirected));
                var result = ((int SameName, int VersionStrip, int CycleA, int CycleB))
                    plugin.GetType("Probe").GetMethod("Run").Invoke(null, null);
                Assert.Equal(1, result.SameName);
                // Once for the versioned name, once for the stripped short name; the recursive
                // third lookup of the stripped name is short-circuited.
                Assert.Equal(2, result.VersionStrip);
                Assert.Equal(1, result.CycleA);
                Assert.Equal(1, result.CycleB);
            });
            Assert.Equal(registeredBefore, Unbound.MonoAppDomain.RegisteredCount);
        }

        [Fact]
        public void AppDomainAssemblyResolvePreservesLegitimateNestedAndMultiHandlerResolution()
        {
            var suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
            var targetName = "ResolveTarget_" + suffix;
            var depName = "ResolveInnerDep_" + suffix;
            var outerName = "ResolveOuter_" + suffix;

            var targetBytes = WideFloatsTests.Emit(WideFloatsTests.Compilation(
                "public static class TargetMarker { public const int Value = 42; }",
                OptimizationLevel.Release, targetName)).Image;
            var depBytes = WideFloatsTests.Emit(WideFloatsTests.Compilation(
                "public static class InnerDepMarker { public const int Value = 7; }",
                OptimizationLevel.Release, depName)).Image;
            var outerBytes = WideFloatsTests.Emit(WideFloatsTests.Compilation(
                "public static class OuterMarker { public const int Value = 99; }",
                OptimizationLevel.Release, outerName)).Image;

            var probeSource = $$"""
                using System;
                using System.IO;
                using System.Reflection;
                using System.Runtime.Loader;

                public static class Probe
                {
                    public static (int TargetValue, int OuterValue, int DepValue) Run(byte[] targetBytes, byte[] depBytes, byte[] outerBytes)
                    {
                        var ctx = AssemblyLoadContext.GetLoadContext(typeof(Probe).Assembly);
                        Assembly loadedTarget = null;
                        Assembly loadedDep = null;
                        Assembly loadedOuter = null;

                        // First handler strips versions and re-issues Assembly.Load(shortName),
                        // falling through to the second handler once re-entry on shortName is blocked.
                        ResolveEventHandler versionStripper = (_, args) =>
                        {
                            if (!args.Name.StartsWith("{{targetName}}", StringComparison.Ordinal))
                                return null;
                            var name = args.Name;
                            int comma = name.IndexOf(',');
                            if (comma >= 0) name = name.Substring(0, comma);
                            try { return Assembly.Load(name); }
                            catch { return null; }
                        };

                        // Second handler resolves the stripped target and resolves outer by
                        // performing a legitimate nested Assembly.Load of a distinct dependency.
                        ResolveEventHandler loader = (_, args) =>
                        {
                            var shortName = new AssemblyName(args.Name).Name;
                            if (shortName == "{{targetName}}")
                                return loadedTarget ??= ctx.LoadFromStream(new MemoryStream(targetBytes));
                            if (shortName == "{{depName}}")
                                return loadedDep ??= ctx.LoadFromStream(new MemoryStream(depBytes));
                            if (shortName == "{{outerName}}")
                            {
                                var dep = Assembly.Load("{{depName}}");
                                if (dep == null) return null;
                                return loadedOuter ??= ctx.LoadFromStream(new MemoryStream(outerBytes));
                            }
                            return null;
                        };

                        AppDomain.CurrentDomain.AssemblyResolve += versionStripper;
                        AppDomain.CurrentDomain.AssemblyResolve += loader;
                        try
                        {
                            var targetType = Type.GetType("TargetMarker, {{targetName}}, Version=1.2.3.4, Culture=neutral, PublicKeyToken=null");
                            var outerAsm = Assembly.Load("{{outerName}}");
                            var targetValue = (int)targetType.GetField("Value").GetRawConstantValue();
                            var outerValue = (int)outerAsm.GetType("OuterMarker").GetField("Value").GetRawConstantValue();
                            var depValue = (int)loadedDep.GetType("InnerDepMarker").GetField("Value").GetRawConstantValue();
                            return (targetValue, outerValue, depValue);
                        }
                        finally
                        {
                            AppDomain.CurrentDomain.AssemblyResolve -= loader;
                            AppDomain.CurrentDomain.AssemblyResolve -= versionStripper;
                        }
                    }
                }
                """;

            var redirected = FrameworkShims.Redirect(Compile(probeSource));
            int registeredBefore = Unbound.MonoAppDomain.RegisteredCount;
            // CoreCLR forbids AppDomain.AssemblyResolve from returning a collectible assembly, so
            // this positive resolution control runs in a non-collectible context (like Play Mode).
            var context = new System.Runtime.Loader.AssemblyLoadContext(
                nameof(AppDomainAssemblyResolvePreservesLegitimateNestedAndMultiHandlerResolution) + "_" + suffix,
                isCollectible: false);
            var plugin = context.LoadFromStream(new MemoryStream(redirected));
            var result = ((int TargetValue, int OuterValue, int DepValue))
                plugin.GetType("Probe").GetMethod("Run").Invoke(null, new object[] { targetBytes, depBytes, outerBytes });
            Assert.Equal(42, result.TargetValue);
            Assert.Equal(99, result.OuterValue);
            Assert.Equal(7, result.DepValue);
            Assert.Equal(registeredBefore, Unbound.MonoAppDomain.RegisteredCount);
        }

        [Fact]
        public void AppDomainAssemblyResolveSupportsMulticastExceptionCleanupAndDomainUnload()
        {
            var probeSource = """
                using System;
                using System.Reflection;

                public static class Probe
                {
                    public static int H1Calls;
                    public static int H2Calls;

                    static Assembly H1(object s, ResolveEventArgs e)
                    {
                        if (e.Name.StartsWith("MulticastProbeMissing", StringComparison.Ordinal)) H1Calls++;
                        return null;
                    }

                    static Assembly H2(object s, ResolveEventArgs e)
                    {
                        if (e.Name.StartsWith("MulticastProbeMissing", StringComparison.Ordinal)) H2Calls++;
                        return null;
                    }

                    public static bool RunMulticastAndNullChecks()
                    {
                        // Null handler add/remove are no-ops; null domain throws NullReferenceException.
                        AppDomain.CurrentDomain.AssemblyResolve += null;
                        AppDomain.CurrentDomain.AssemblyResolve -= null;
                        bool threwOnNullAdd = false;
                        try
                        {
                            AppDomain none = null;
                            none.AssemblyResolve += H1;
                        }
                        catch (NullReferenceException)
                        {
                            threwOnNullAdd = true;
                        }
                        bool threwOnNullRemove = false;
                        try
                        {
                            AppDomain none = null;
                            none.AssemblyResolve -= H1;
                        }
                        catch (NullReferenceException)
                        {
                            threwOnNullRemove = true;
                        }

                        // Multicast subscribe, partial remove, duplicate subscribe, subsequence remove.
                        ResolveEventHandler combined = (ResolveEventHandler)Delegate.Combine((ResolveEventHandler)H1, (ResolveEventHandler)H2);
                        AppDomain.CurrentDomain.AssemblyResolve += combined;
                        AppDomain.CurrentDomain.AssemblyResolve -= H1;
                        _ = Type.GetType("Ns.T, MulticastProbeMissing");
                        bool afterPartialRemove = H1Calls == 0 && H2Calls == 1;

                        AppDomain.CurrentDomain.AssemblyResolve += H1;
                        AppDomain.CurrentDomain.AssemblyResolve += H2;
                        AppDomain.CurrentDomain.AssemblyResolve -= combined;
                        _ = Type.GetType("Ns.T, MulticastProbeMissing");
                        bool afterSubsequenceRemove = H1Calls == 0 && H2Calls == 2;
                        AppDomain.CurrentDomain.AssemblyResolve -= H2;

                        return threwOnNullAdd && threwOnNullRemove && afterPartialRemove && afterSubsequenceRemove;
                    }

                    public static void SubscribeWithoutUnsubscribing()
                    {
                        AppDomain.CurrentDomain.AssemblyResolve += H1;
                    }
                }
                """;

            var redirected = FrameworkShims.Redirect(Compile(probeSource));
            int registeredBefore = Unbound.MonoAppDomain.RegisteredCount;

            // A throwing handler must still clear its per-thread re-entrancy entry so subsequent
            // lookups of the same assembly name invoke the handler again. Runs in the default ALC
            // because CoreCLR's binder retains a collectible ALC whose resolve handler throws.
            int throwingCalls = 0;
            ResolveEventHandler throwing = (_, e) =>
            {
                if (e.Name.StartsWith("ThrowProbeMissing", StringComparison.Ordinal))
                {
                    throwingCalls++;
                    throw new InvalidOperationException("boom");
                }
                return null;
            };
            Unbound.MonoAppDomain.add_AssemblyResolve(AppDomain.CurrentDomain, throwing);
            try
            {
                var ex1 = Assert.Throws<FileLoadException>(() => Assembly.Load("ThrowProbeMissing"));
                Assert.IsType<InvalidOperationException>(ex1.InnerException);
                var ex2 = Assert.Throws<FileLoadException>(() => Assembly.Load("ThrowProbeMissing"));
                Assert.IsType<InvalidOperationException>(ex2.InnerException);
            }
            finally
            {
                Unbound.MonoAppDomain.remove_AssemblyResolve(AppDomain.CurrentDomain, throwing);
            }
            Assert.Equal(2, throwingCalls);
            Assert.Equal(registeredBefore, Unbound.MonoAppDomain.RegisteredCount);

            // Keep a host handler registered across domain reload stripping to confirm only the
            // unloading context's handlers are removed.
            ResolveEventHandler hostHandler = (_, _) => null;
            Unbound.MonoAppDomain.add_AssemblyResolve(AppDomain.CurrentDomain, hostHandler);
            try
            {
                CollectibleContexts.Use(nameof(AppDomainAssemblyResolveSupportsMulticastExceptionCleanupAndDomainUnload), context =>
                {
                    var plugin = context.LoadFromStream(new MemoryStream(redirected));
                    Assert.True((bool)plugin.GetType("Probe").GetMethod("RunMulticastAndNullChecks").Invoke(null, null));

                    // Leave a handler subscribed from this collectible context and verify domain
                    // delegate stripping removes only it so the context unloads cleanly.
                    plugin.GetType("Probe").GetMethod("SubscribeWithoutUnsubscribing").Invoke(null, null);
                    Assert.Equal(registeredBefore + 2, Unbound.MonoAppDomain.RegisteredCount);
                    UnityEditor.EditStartupDomainReload.StripAllDomainDelegates(context);
                    Assert.Equal(registeredBefore + 1, Unbound.MonoAppDomain.RegisteredCount);
                });
            }
            finally
            {
                Unbound.MonoAppDomain.remove_AssemblyResolve(AppDomain.CurrentDomain, hostHandler);
            }
            Assert.Equal(registeredBefore, Unbound.MonoAppDomain.RegisteredCount);
        }

        [Fact]
        public void DynamicMethodEmitAcceptsBakedTypeAndMemberBuilders()
        {
            var probeSource = """
                using System;
                using System.Reflection;
                using System.Reflection.Emit;

                public class CustomILGeneratorProbe : ILGenerator
                {
                    public int BaseCalls;
                    public override int ILOffset => 0;
                    public override void BeginCatchBlock(Type exceptionType) { }
                    public override void BeginExceptFilterBlock() { }
                    public override Label BeginExceptionBlock() => default;
                    public override void BeginFaultBlock() { }
                    public override void BeginFinallyBlock() { }
                    public override void BeginScope() { }
                    public override LocalBuilder DeclareLocal(Type localType, bool pinned) => null;
                    public override Label DefineLabel() => default;
                    public override void Emit(OpCode opcode) { }
                    public override void Emit(OpCode opcode, byte arg) { }
                    public override void Emit(OpCode opcode, ConstructorInfo con) { }
                    public override void Emit(OpCode opcode, double arg) { }
                    public override void Emit(OpCode opcode, FieldInfo field) { BaseCalls++; }
                    public override void Emit(OpCode opcode, float arg) { }
                    public override void Emit(OpCode opcode, int arg) { }
                    public override void Emit(OpCode opcode, Label label) { }
                    public override void Emit(OpCode opcode, Label[] labels) { }
                    public override void Emit(OpCode opcode, LocalBuilder local) { }
                    public override void Emit(OpCode opcode, long arg) { }
                    public override void Emit(OpCode opcode, MethodInfo meth) { }
                    public override void Emit(OpCode opcode, short arg) { }
                    public override void Emit(OpCode opcode, SignatureHelper signature) { }
                    public override void Emit(OpCode opcode, string str) { }
                    public override void Emit(OpCode opcode, Type cls) { }
                    public override void EmitCall(OpCode opcode, MethodInfo methodInfo, Type[] optionalParameterTypes) { }
                    public override void EmitCalli(OpCode opcode, CallingConventions callingConvention, Type returnType, Type[] parameterTypes, Type[] optionalParameterTypes) { }
                    public override void EmitCalli(OpCode opcode, System.Runtime.InteropServices.CallingConvention unmanagedCallConv, Type returnType, Type[] parameterTypes) { }
                    public override void EndExceptionBlock() { }
                    public override void EndScope() { }
                    public override void MarkLabel(Label loc) { }
                    public override void UsingNamespace(string usingNamespace) { }
                }

                public sealed class DerivedILGeneratorProbe : CustomILGeneratorProbe
                {
                    public override void Emit(OpCode opcode, FieldInfo field)
                    {
                        base.Emit(opcode, field);
                    }
                }

                public static class EmitProbe
                {
                    public static int RunBakedBuilders()
                    {
                        var asm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Unbound.EmitProbe.Dyn"), AssemblyBuilderAccess.Run);
                        var mod = asm.DefineDynamicModule("Dyn");

                        // Helper type with static FieldBuilder, MethodBuilder, ConstructorBuilder
                        // (same pattern emitted serializers use when storing lookup/serializer tables).
                        var tb = mod.DefineType("Helper", TypeAttributes.Public);
                        var fb = tb.DefineField("Value", typeof(int), FieldAttributes.Public | FieldAttributes.Static);
                        var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
                        {
                            var cil = ctor.GetILGenerator();
                            cil.Emit(OpCodes.Ldarg_0);
                            cil.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes));
                            cil.Emit(OpCodes.Ret);
                        }
                        var addOne = tb.DefineMethod("AddOne", MethodAttributes.Public | MethodAttributes.Static, typeof(int), new[] { typeof(int) });
                        {
                            var mil = addOne.GetILGenerator();
                            // Non-dynamic ILGenerator emitting an uncreated FieldBuilder must still work.
                            mil.Emit(OpCodes.Ldsfld, fb);
                            mil.Emit(OpCodes.Ldarg_0);
                            mil.Emit(OpCodes.Add);
                            mil.Emit(OpCodes.Ldc_I4_1);
                            mil.Emit(OpCodes.Add);
                            mil.Emit(OpCodes.Ret);
                        }
                        var identity = tb.DefineMethod("Identity", MethodAttributes.Public | MethodAttributes.Static);
                        var idGp = identity.DefineGenericParameters("T")[0];
                        identity.SetReturnType(idGp);
                        identity.SetParameters(idGp);
                        {
                            var gil = identity.GetILGenerator();
                            gil.Emit(OpCodes.Ldarg_0);
                            gil.Emit(OpCodes.Ret);
                        }
                        var baked = tb.CreateType();
                        baked.GetField("Value").SetValue(null, 10);

                        // Generic TypeBuilder + closed FieldOnTypeBuilderInstantiation.
                        var gtb = mod.DefineType("Box`1", TypeAttributes.Public);
                        var gp = gtb.DefineGenericParameters("T")[0];
                        var gfb = gtb.DefineField("Bonus", gp, FieldAttributes.Public | FieldAttributes.Static);
                        var gBaked = gtb.CreateType();
                        gBaked.MakeGenericType(typeof(int)).GetField("Bonus").SetValue(null, 5);
                        var closedFieldBuilder = TypeBuilder.GetField(gtb.MakeGenericType(typeof(int)), gfb);

                        // MethodOnTypeBuilderInstantiation with type-level generic parameter (List<tb>.Add / get_Count).
                        var listOfTb = typeof(System.Collections.Generic.List<>).MakeGenericType(tb);
                        var listCtor = TypeBuilder.GetConstructor(listOfTb, typeof(System.Collections.Generic.List<>).GetConstructor(Type.EmptyTypes));
                        var listAdd = TypeBuilder.GetMethod(listOfTb, typeof(System.Collections.Generic.List<>).GetMethod("Add"));
                        var listCount = TypeBuilder.GetMethod(listOfTb, typeof(System.Collections.Generic.List<>).GetProperty("Count").GetGetMethod());

                        // DynamicMethod calling another DynamicMethod must keep working.
                        var innerDm = new DynamicMethod("Inner", typeof(int), new[] { typeof(int) }, true);
                        {
                            var iil = innerDm.GetILGenerator();
                            iil.Emit(OpCodes.Ldarg_0);
                            iil.Emit(OpCodes.Ldc_I4_2);
                            iil.Emit(OpCodes.Mul);
                            iil.Emit(OpCodes.Ret);
                        }

                        var dm = new DynamicMethod("Run", typeof(int), Type.EmptyTypes, true);
                        var il = dm.GetILGenerator();
                        // Emit using FieldBuilder, ConstructorBuilder, TypeBuilder, compound TypeBuilder[],
                        // MethodBuilder, generic MethodBuilder, EmitCall, MethodOnTypeBuilderInstantiation,
                        // FieldOnTypeBuilderInstantiation, and DynamicMethod.
                        var listLocal = il.DeclareLocal(typeof(System.Collections.Generic.List<>).MakeGenericType(baked));
                        il.Emit(OpCodes.Newobj, listCtor);
                        il.Emit(OpCodes.Stloc, listLocal);
                        il.Emit(OpCodes.Ldloc, listLocal);
                        il.Emit(OpCodes.Newobj, ctor);
                        il.Emit(OpCodes.Callvirt, listAdd);
                        il.Emit(OpCodes.Ldtoken, tb);
                        il.Emit(OpCodes.Pop);
                        il.Emit(OpCodes.Ldtoken, tb.MakeArrayType());
                        il.Emit(OpCodes.Pop);
                        il.Emit(OpCodes.Ldsfld, fb);
                        il.EmitCall(OpCodes.Call, addOne, null); // 10 + 10 + 1 = 21
                        il.Emit(OpCodes.Call, identity.MakeGenericMethod(typeof(int))); // 21
                        il.Emit(OpCodes.Ldsfld, closedFieldBuilder); // + 5 = 26
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Ldloc, listLocal);
                        il.Emit(OpCodes.Callvirt, listCount); // + 1 = 27
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Call, innerDm); // * 2 = 54
                        il.Emit(OpCodes.Ret);

                        var fn = (Func<int>)dm.CreateDelegate(typeof(Func<int>));
                        return fn();
                    }

                    public static bool RunUncreatedThrowsAndControlsWork()
                    {
                        var asm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Unbound.EmitProbe.Uncreated"), AssemblyBuilderAccess.Run);
                        var mod = asm.DefineDynamicModule("Dyn");
                        var tb = mod.DefineType("UncreatedHelper", TypeAttributes.Public);
                        var fb = tb.DefineField("X", typeof(int), FieldAttributes.Public | FieldAttributes.Static);

                        bool threwUncreated = false;
                        try
                        {
                            var dm = new DynamicMethod("Fail", typeof(int), Type.EmptyTypes, true);
                            dm.GetILGenerator().Emit(OpCodes.Ldsfld, fb);
                        }
                        catch (ArgumentException)
                        {
                            threwUncreated = true;
                        }
                        // Uncreated TypeBuilder must NOT have been baked by the failed Emit.
                        bool stillUncreated = !tb.IsCreated();

                        // Null ILGenerator throws NullReferenceException.
                        bool threwNull = false;
                        try
                        {
                            ILGenerator none = null;
                            none.Emit(OpCodes.Ldsfld, typeof(string).GetField(nameof(string.Empty)));
                        }
                        catch (NullReferenceException)
                        {
                            threwNull = true;
                        }

                        // Non-virtual base.Emit call inside an ILGenerator subclass does not recurse.
                        var derived = new DerivedILGeneratorProbe();
                        derived.Emit(OpCodes.Ldsfld, typeof(string).GetField(nameof(string.Empty)));
                        bool baseCallOk = derived.BaseCalls == 1;

                        return threwUncreated && stillUncreated && threwNull && baseCallOk;
                    }
                }
                """;

            var raw = Compile(probeSource);

            // Control without FrameworkShims.Redirect: CoreCLR rejects FieldBuilder on DynamicMethod.
            CollectibleContexts.Use(nameof(DynamicMethodEmitAcceptsBakedTypeAndMemberBuilders) + "_raw", context =>
            {
                var plugin = context.LoadFromStream(new MemoryStream(raw));
                var ex = Assert.Throws<TargetInvocationException>(() => plugin.GetType("EmitProbe").GetMethod("RunBakedBuilders").Invoke(null, null));
                Assert.IsType<ArgumentException>(ex.InnerException);
            });

            // With FrameworkShims.Redirect (Editor) and RedirectForPlayer (Player): builders resolve and execute cleanly.
            foreach (var image in new[] { FrameworkShims.Redirect(raw), FrameworkShims.RedirectForPlayer(raw) })
            {
                CollectibleContexts.Use(nameof(DynamicMethodEmitAcceptsBakedTypeAndMemberBuilders) + "_fixed", context =>
                {
                    var plugin = context.LoadFromStream(new MemoryStream(image));
                    Assert.Equal(54, (int)plugin.GetType("EmitProbe").GetMethod("RunBakedBuilders").Invoke(null, null));
                    Assert.True((bool)plugin.GetType("EmitProbe").GetMethod("RunUncreatedThrowsAndControlsWork").Invoke(null, null));
                });
            }
        }

        [Fact]
        public void TypeGetTypeResolvesDllSuffixedAssemblyNamesAndCallerLocalTypes()
        {
            const string source = """
                using System;
                using System.Collections.Generic;
                using System.Reflection;

                public sealed class LocalProbeType { }
                public sealed class LocalGeneric<T> { }

                public static class TypeProbe
                {
                    public static bool ResolveDllSuffixed()
                    {
                        var mm = Type.GetType("UnityEditor.Modules.ModuleManager, UnityEditor.dll");
                        var method = mm?.GetMethod("GetTargetStringFromBuildTargetGroup", BindingFlags.Static | BindingFlags.NonPublic);
                        var engineType = Type.GetType("UnityEngine.GameObject, UnityEngine.dll");
                        var local = Type.GetType("LocalProbeType");
                        var localIgnoreCase = Type.GetType("localprobetype", throwOnError: false, ignoreCase: true);
                        var generic = Type.GetType("System.Collections.Generic.List`1[[UnityEngine.Vector3, UnityEngine.dll]]");
                        var localArgGeneric = Type.GetType("System.Collections.Generic.List`1[[LocalProbeType]]");
                        var localOuterGeneric = Type.GetType("LocalGeneric`1[[System.Int32, mscorlib]]");
                        var leakedEngine = Type.GetType("UnityEngine.GameObject");
                        return mm != null
                            && method != null
                            && engineType != null && engineType.FullName == "UnityEngine.GameObject"
                            && local == typeof(LocalProbeType)
                            && localIgnoreCase == typeof(LocalProbeType)
                            && generic != null
                            && generic.IsGenericType
                            && generic.GetGenericTypeDefinition() == typeof(List<>)
                            && generic.GetGenericArguments()[0].FullName == "UnityEngine.Vector3"
                            && localArgGeneric == typeof(List<LocalProbeType>)
                            && localOuterGeneric == typeof(LocalGeneric<int>)
                            && leakedEngine == null;
                    }

                    public static int MissingDllSuffixedAssemblyResolveCount()
                    {
                        int calls = 0;
                        ResolveEventHandler handler = (_, args) =>
                        {
                            if (args.Name.StartsWith("MissingDllProbe", StringComparison.Ordinal))
                                calls++;
                            return null;
                        };
                        AppDomain.CurrentDomain.AssemblyResolve += handler;
                        try
                        {
                            _ = Type.GetType("Ns.Missing, MissingDllProbe.dll");
                            return calls;
                        }
                        finally
                        {
                            AppDomain.CurrentDomain.AssemblyResolve -= handler;
                        }
                    }

                    public static bool MissingThrowsWhenRequested()
                    {
                        if (Type.GetType("No.Such.Type, UnityEditor.dll", throwOnError: false) != null)
                            return false;
                        try
                        {
                            _ = Type.GetType("No.Such.Type, UnityEditor.dll", throwOnError: true);
                            return false;
                        }
                        catch (TypeLoadException)
                        {
                            return true;
                        }
                    }
                }
                """;

            var raw = Compile(source);

            // Control without FrameworkShims.Redirect: CoreCLR rejects "UnityEditor.dll" as an assembly simple name.
            CollectibleContexts.Use(nameof(TypeGetTypeResolvesDllSuffixedAssemblyNamesAndCallerLocalTypes) + "_raw", context =>
            {
                var plugin = context.LoadFromStream(new MemoryStream(raw));
                Assert.False((bool)plugin.GetType("TypeProbe").GetMethod("ResolveDllSuffixed").Invoke(null, null));
            });

            var redirected = FrameworkShims.Redirect(raw);
            Assert.NotSame(raw, redirected);
            CollectibleContexts.Use(nameof(TypeGetTypeResolvesDllSuffixedAssemblyNamesAndCallerLocalTypes) + "_fixed", context =>
            {
                var plugin = context.LoadFromStream(new MemoryStream(redirected));
                Assert.True((bool)plugin.GetType("TypeProbe").GetMethod("ResolveDllSuffixed").Invoke(null, null));
                Assert.True((bool)plugin.GetType("TypeProbe").GetMethod("MissingThrowsWhenRequested").Invoke(null, null));
                Assert.Equal(1, (int)plugin.GetType("TypeProbe").GetMethod("MissingDllSuffixedAssemblyResolveCount").Invoke(null, null));
            });

            // NativeAOT with StackTraceSupport=false has no calling assembly; Resolve(null, ...) must still work.
            Assert.Equal(typeof(UnityEngine.GameObject), Unbound.MonoType.Resolve(null, "UnityEngine.GameObject, UnityEngine.dll", false, false));
            Assert.Equal(typeof(int), Unbound.MonoType.Resolve(null, "System.Int32", false, false));
            Assert.Null(Unbound.MonoType.Resolve(null, "NonExistent.Type, NonExistent.Assembly", false, false));
        }

        [Fact]
        public void AppDomainGetAssembliesIncludesUnityEngineFacadeOnStandalonePlayer()
        {
            const string source = """
                using System;
                using System.Linq;
                using System.Reflection;

                public static class AppDomainProbe
                {
                    public static string DetectPlatformViaUnityEngineFacade()
                    {
                        Func<Assembly[]> getAssemblies = AppDomain.CurrentDomain.GetAssemblies;
                        var asm = getAssemblies()
                            .FirstOrDefault(a => a.GetName().Name == "UnityEngine");
                        if (asm == null) return "MISSING";
                        if (asm.GetTypes().Length != 0) return "NONEMPTY_TYPES";
                        if (asm.GetCustomAttributes(false).Length != 0) return "CUSTOM_ATTRS";
                        if (asm.GetCustomAttributes(typeof(AssemblyTitleAttribute), false).Length != 0) return "TYPED_ATTRS";
                        if (asm.GetCustomAttribute<AssemblyTitleAttribute>() != null) return "EXT_ATTR";
                        if (asm.IsDefined(typeof(AssemblyTitleAttribute), false)) return "IS_DEFINED";
                        if (asm.GetCustomAttributesData().Count != 0) return "ATTR_DATA";
                        if (asm.GetReferencedAssemblies().Length != 0) return "REFS";
                        if (asm.GetManifestResourceNames().Length != 0) return "RES";
                        if (asm.ManifestModule == null) return "NO_MANIFEST_MODULE";
                        if (asm.GetModules().Length != 1) return "MODULES";
                        if (asm.GetLoadedModules().Length != 1) return "LOADED_MODULES";
                        var appType = asm.GetType("UnityEngine.Application");
                        var prop = appType?.GetProperty("platform", BindingFlags.Static | BindingFlags.Public);
                        return prop?.GetValue(null)?.ToString() ?? "NULL";
                    }
                }
                """;

            var raw = Compile(source);
            var redirected = FrameworkShims.RedirectForPlayer(raw);
            Assert.NotSame(raw, redirected);

            bool prevIos = ProjectInfo.IsIosPlayer;
            try
            {
                ProjectInfo.IsIosPlayer = true;
                CollectibleContexts.Use(nameof(AppDomainGetAssembliesIncludesUnityEngineFacadeOnStandalonePlayer), context =>
                {
                    var plugin = context.LoadFromStream(new MemoryStream(redirected));
                    var platform = (string)plugin.GetType("AppDomainProbe")
                        .GetMethod("DetectPlatformViaUnityEngineFacade")
                        .Invoke(null, null);
                    Assert.Equal("IPhonePlayer", platform);
                });
            }
            finally
            {
                ProjectInfo.IsIosPlayer = prevIos;
            }
        }
    }
}
