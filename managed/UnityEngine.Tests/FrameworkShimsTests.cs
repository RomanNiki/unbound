using System;
using System.Collections.Generic;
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

        [Fact]
        public void AssemblyGetReferencedAssembliesRedirectsToMonoTypeNames()
        {
            const string source = """
                using System.Linq;
                using System.Reflection;

                public static class RefProbe
                {
                    public static string[] ReadRefs(Assembly asm) =>
                        asm.GetReferencedAssemblies().Select(r => r.FullName).ToArray();
                }
                """;

            var raw = Compile(source);
            var redirected = FrameworkShims.RedirectForPlayer(raw);
            Assert.NotSame(raw, redirected);

            const string expectedRef = "SampleRegisteredDep, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null";
            try
            {
                CollectibleContexts.Use(nameof(AssemblyGetReferencedAssembliesRedirectsToMonoTypeNames), context =>
                {
                    var plugin = context.LoadFromStream(new MemoryStream(redirected));
                    string pluginName = plugin.GetName().Name!;
                    Unbound.MonoTypeNames.RegisterReferencedAssemblies(pluginName, new[] { expectedRef });
                    var refs = (string[])plugin.GetType("RefProbe")!
                        .GetMethod("ReadRefs")!
                        .Invoke(null, new object[] { plugin })!;
                    Assert.Equal(new[] { expectedRef }, refs);
                });
            }
            finally
            {
                Unbound.MonoTypeNames.ClearReferencedAssemblies();
            }
        }

        [Fact]
        public void DefineDynamicAssemblyPromotesToCollectibleInCollectibleContextAndReferencesGameTypes()
        {
            const string source = """
                using System;
                using System.Collections.Generic;
                using System.Reflection;
                using System.Reflection.Emit;

                public sealed class DomainPayload
                {
                    public int Value;
                }

                public static class DynamicEmitProbe
                {
                    static int EmitAndInvoke(AssemblyBuilder asm, string typeName)
                    {
                        var mod = asm.DefineDynamicModule("Mod");
                        var tb = mod.DefineType(typeName, TypeAttributes.Public | TypeAttributes.Sealed);
                        var field = tb.DefineField("Sample", typeof(DomainPayload), FieldAttributes.Public | FieldAttributes.Static);
                        var method = tb.DefineMethod(
                            "ReadValue",
                            MethodAttributes.Public | MethodAttributes.Static,
                            typeof(int),
                            new[] { typeof(DomainPayload) });
                        var il = method.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Stsfld, field);
                        il.Emit(OpCodes.Ldsfld, field);
                        il.Emit(OpCodes.Ldfld, typeof(DomainPayload).GetField(nameof(DomainPayload.Value)));
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Ret);

                        var created = tb.CreateType();
                        return (int)created.GetMethod("ReadValue").Invoke(null, new object[] { new DomainPayload { Value = 41 } });
                    }

                    public static (bool IsCollectible, int Result) RunStaticTwoArg()
                    {
                        var asm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Unbound.DynProbe.Static2"), AssemblyBuilderAccess.Run);
                        return (asm.IsCollectible, EmitAndInvoke(asm, "Helper2"));
                    }

                    public static (bool IsCollectible, int Result, string Title) RunStaticThreeArg()
                    {
                        var attr = new CustomAttributeBuilder(
                            typeof(AssemblyTitleAttribute).GetConstructor(new[] { typeof(string) }),
                            new object[] { "ProbeTitle3" });
                        var asm = AssemblyBuilder.DefineDynamicAssembly(
                            new AssemblyName("Unbound.DynProbe.Static3"),
                            AssemblyBuilderAccess.Run,
                            new[] { attr });
                        var title = asm.GetCustomAttribute<AssemblyTitleAttribute>()?.Title;
                        return (asm.IsCollectible, EmitAndInvoke(asm, "Helper3"), title);
                    }

                    public static bool RunNonCollectibleControl(bool requestCollectible)
                    {
                        var access = requestCollectible ? AssemblyBuilderAccess.RunAndCollect : AssemblyBuilderAccess.Run;
                        var asm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Unbound.DynProbe.Ctrl_" + requestCollectible), access);
                        return asm.IsCollectible;
                    }
                }
                """;

            var raw = Compile(source);

            // Negative control: a non-collectible dynamic assembly created from a non-collectible
            // assembly (matching what FrameworkCompat in UnityEngine.CoreModule did before promoting
            // to RunAndCollect) cannot reference a type loaded in a collectible AssemblyLoadContext.
            CollectibleContexts.Use(nameof(DefineDynamicAssemblyPromotesToCollectibleInCollectibleContextAndReferencesGameTypes) + "_raw", context =>
            {
                var plugin = context.LoadFromStream(new MemoryStream(raw));
                var payloadType = plugin.GetType("DomainPayload");
                Assert.True(payloadType.Assembly.IsCollectible);
                var nonCollectibleAsm = AssemblyBuilder.DefineDynamicAssembly(
                    new AssemblyName("Unbound.DynProbe.RawNonCollectible"),
                    AssemblyBuilderAccess.Run);
                Assert.False(nonCollectibleAsm.IsCollectible);
                var mod = nonCollectibleAsm.DefineDynamicModule("Mod");
                var tb = mod.DefineType("BadHelper", System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Sealed);
                Assert.Throws<NotSupportedException>(() =>
                {
                    tb.DefineField("Sample", payloadType, System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);
                    tb.CreateType();
                });
            });

            // Legacy AppDomain.DefineDynamicAssembly (2-arg and 3-arg with IEnumerable<CustomAttributeBuilder>)
            // rewritten to call AppDomain instance overloads, matching .NET Framework / Mono plugins.
            byte[] RewriteToLegacyAppDomain(byte[] input)
            {
                using var ms = new MemoryStream(input);
                using var module = ModuleDefinition.ReadModule(ms);
                var currentDomain = module.ImportReference(typeof(AppDomain).GetProperty(nameof(AppDomain.CurrentDomain)).GetMethod);
                var appDomainType = module.ImportReference(typeof(AppDomain));
                foreach (var methodName in new[] { "RunStaticTwoArg", "RunStaticThreeArg" })
                {
                    var m = module.GetType("DynamicEmitProbe").Methods.Single(x => x.Name == methodName);
                    var call = m.Body.Instructions.Single(i =>
                        i.Operand is MethodReference mr && mr.Name == nameof(AssemblyBuilder.DefineDynamicAssembly));
                    var orig = (MethodReference)call.Operand;
                    var legacy = new MethodReference(orig.Name, orig.ReturnType, appDomainType) { HasThis = true };
                    foreach (var p in orig.Parameters)
                        legacy.Parameters.Add(new ParameterDefinition(p.ParameterType));
                    call.Operand = legacy;
                    // Push AppDomain.CurrentDomain before the first argument to DefineDynamicAssembly.
                    // In both methods, the `new AssemblyName(...)` ldstr is the first argument loaded.
                    var anchor = m.Body.Instructions.First(i =>
                        i.OpCode == Mono.Cecil.Cil.OpCodes.Ldstr
                        && i.Operand is string s
                        && s.StartsWith("Unbound.DynProbe.Static", StringComparison.Ordinal));
                    var il = m.Body.GetILProcessor();
                    il.InsertBefore(anchor, il.Create(Mono.Cecil.Cil.OpCodes.Call, currentDomain));
                }
                using var outMs = new MemoryStream();
                module.Write(outMs);
                return outMs.ToArray();
            }

            var redirectedStatic = FrameworkShims.Redirect(raw);
            var redirectedPlayer = FrameworkShims.RedirectForPlayer(raw);
            var redirectedLegacy = FrameworkShims.Redirect(RewriteToLegacyAppDomain(raw));
            Assert.NotSame(raw, redirectedStatic);
            Assert.NotSame(raw, redirectedPlayer);

            foreach (var image in new[] { redirectedStatic, redirectedPlayer, redirectedLegacy })
            {
                CollectibleContexts.Use(nameof(DefineDynamicAssemblyPromotesToCollectibleInCollectibleContextAndReferencesGameTypes) + "_fixed", context =>
                {
                    var plugin = context.LoadFromStream(new MemoryStream(image));
                    var probe = plugin.GetType("DynamicEmitProbe");
                    var r2 = ((bool IsCollectible, int Result))probe.GetMethod("RunStaticTwoArg").Invoke(null, null);
                    Assert.True(r2.IsCollectible);
                    Assert.Equal(42, r2.Result);

                    var r3 = ((bool IsCollectible, int Result, string Title))probe.GetMethod("RunStaticThreeArg").Invoke(null, null);
                    Assert.True(r3.IsCollectible);
                    Assert.Equal(42, r3.Result);
                    Assert.Equal("ProbeTitle3", r3.Title);
                });
            }

            // Control in a non-collectible context with no collectible GameDomain: Run stays non-collectible
            // while explicit RunAndCollect remains collectible. (Earlier tests in this collection may leave
            // a non-collectible GameDomain active; either null or non-collectible must keep Run non-collectible.)
            Assert.False(Unbound.Runtime.GameDomain.CurrentContext?.IsCollectible == true);
            var nonCollectible = new System.Runtime.Loader.AssemblyLoadContext(
                "DynProbeNonCollectible_" + Guid.NewGuid().ToString("N").Substring(0, 8),
                isCollectible: false);
            var ncPlugin = nonCollectible.LoadFromStream(new MemoryStream(redirectedStatic));
            var ncProbe = ncPlugin.GetType("DynamicEmitProbe");
            Assert.False((bool)ncProbe.GetMethod("RunNonCollectibleControl").Invoke(null, new object[] { false }));
            Assert.True((bool)ncProbe.GetMethod("RunNonCollectibleControl").Invoke(null, new object[] { true }));
        }

        [Fact]
        public void AppDomainGetAssembliesHidesStaleCollectibleDomainAndDynamicAssembliesAfterReload()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-appdomain-getasm-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = Unbound.Runtime.GameDomain.ImageFilter;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
                Unbound.Runtime.GameDomain.ImageFilter = (image, pdb) => (FrameworkShims.Redirect(image), pdb);

                var (gen1Weak, gen2Weak, ilppWeak, failure) = RunStaleCollectibleDomainScenario(tempDir);

                // Drain every unloaded collectible context before returning so deferred collection
                // never flushes CoreCLR's cast table during a later test (CollectibleContexts contract).
                Assert.True(gen1Weak == null || CollectibleContexts.WaitForCollection(gen1Weak), "Gen 1 collectible GameLoadContext was not collected");
                Assert.True(gen2Weak == null || CollectibleContexts.WaitForCollection(gen2Weak), "Gen 2 collectible GameLoadContext was not collected");
                Assert.True(ilppWeak == null || CollectibleContexts.WaitForCollection(ilppWeak), "Unloading ILPP probe context was not collected");
                failure?.Throw();
            }
            finally
            {
                Unbound.Runtime.GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static (WeakReference Gen1, WeakReference Gen2, WeakReference Ilpp, System.Runtime.ExceptionServices.ExceptionDispatchInfo Failure)
            RunStaleCollectibleDomainScenario(string tempDir)
        {
            var suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
            var depName = "StaleDep_" + suffix;
            var consumerName = "StaleConsumer_" + suffix;
            var scannerName = "StaleScanner_" + suffix;
            WeakReference gen1Weak = null;
            WeakReference gen2Weak = null;
            WeakReference ilppWeak = null;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo failure = null;
            try
            {
                // Compile a dependency assembly and a consumer referencing it (without touching
                // Consumer.GetTypes() in Gen 1 so its dependency type stays unresolved across unload).
                var depComp = WideFloatsTests.Compilation("public class DepBase { }", OptimizationLevel.Release, depName);
                var depBytes = WideFloatsTests.Emit(depComp).Image;
                var depPath = Path.Combine(tempDir, depName + ".dll");
                File.WriteAllBytes(depPath, depBytes);

                var consumerComp = WideFloatsTests.Compilation(
                    "public sealed class ConsumerDerived : DepBase { }",
                    OptimizationLevel.Release,
                    consumerName).AddReferences(MetadataReference.CreateFromImage(depBytes));
                var consumerBytes = WideFloatsTests.Emit(consumerComp).Image;
                var consumerPath = Path.Combine(tempDir, consumerName + ".dll");
                File.WriteAllBytes(consumerPath, consumerBytes);

                var scannerComp = WideFloatsTests.Compilation("""
                    using System;
                    using System.Reflection;
                    using System.Reflection.Emit;

                    public static class Scanner
                    {
                        public static Assembly EmitDynamic()
                        {
                            var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("StaleDyn_" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
                            var mod = ab.DefineDynamicModule("Mod");
                            var tb = mod.DefineType("DynMarker", TypeAttributes.Public | TypeAttributes.Sealed);
                            return tb.CreateType().Assembly;
                        }

                        public static Assembly[] LiveAssemblies() => AppDomain.CurrentDomain.GetAssemblies();

                        public static Assembly[] LiveAssembliesViaDelegate()
                        {
                            Func<Assembly[]> fn = AppDomain.CurrentDomain.GetAssemblies;
                            return fn();
                        }

                        public static bool NullDomainThrows()
                        {
                            try
                            {
                                AppDomain none = null;
                                _ = none.GetAssemblies();
                                return false;
                            }
                            catch (NullReferenceException)
                            {
                                return true;
                            }
                        }

                        public static int CountTypesAcrossLiveAssemblies(string consumerPrefix)
                        {
                            int found = 0;
                            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                            {
                                var name = asm.GetName().Name;
                                if (name != null && name.StartsWith(consumerPrefix, StringComparison.Ordinal))
                                    found += asm.GetTypes().Length;
                            }
                            return found;
                        }
                    }
                    """, OptimizationLevel.Release, scannerName);
                var scannerBytes = WideFloatsTests.Emit(scannerComp).Image;
                var scannerPath = Path.Combine(tempDir, scannerName + ".dll");
                File.WriteAllBytes(scannerPath, scannerBytes);

                var gameAssemblies = new List<Unbound.Runtime.GameAssembly>
                {
                    new() { Name = depName, Dll = depPath, SourcePath = "Assets/Dep.cs", Sources = new[] { "Assets/Dep.cs" } },
                    new() { Name = consumerName, Dll = consumerPath, SourcePath = "Assets/Consumer.cs", Sources = new[] { "Assets/Consumer.cs" } },
                    new() { Name = scannerName, Dll = scannerPath, SourcePath = "Assets/Scanner.cs", Sources = new[] { "Assets/Scanner.cs" } },
                };

                // Gen 1: load collectible domain, emit a dynamic assembly, and keep a strong reference
                // to the Gen 1 consumer + dynamic assembly so Gen 1 stays alive after Unload().
                Unbound.Runtime.GameDomain.Load(gameAssemblies, facadeDir: null, collectible: true);
                var pinnedGen1Consumer = Unbound.Runtime.GameDomain.Find(consumerName);
                var gen1Scanner = Unbound.Runtime.GameDomain.Find(scannerName);
                Assert.NotNull(pinnedGen1Consumer);
                Assert.NotNull(gen1Scanner);
                var pinnedGen1Dynamic = (Assembly)gen1Scanner.GetType("Scanner").GetMethod("EmitDynamic").Invoke(null, null);
                Assert.True(pinnedGen1Dynamic.IsCollectible);

                // While Gen 1 is active, both its consumer and its emitted dynamic assembly are visible.
                var gen1Visible = (Assembly[])gen1Scanner.GetType("Scanner").GetMethod("LiveAssemblies").Invoke(null, null);
                Assert.Contains(pinnedGen1Consumer, gen1Visible);
                Assert.Contains(pinnedGen1Dynamic, gen1Visible);
                Assert.False(Unbound.Runtime.GameDomain.IsStaleCollectible(pinnedGen1Consumer));
                Assert.False(Unbound.Runtime.GameDomain.IsStaleCollectible(pinnedGen1Dynamic));

                // Reload into Gen 2 while Gen 1 stays referenced (simulating collected=False).
                gen1Weak = Unbound.Runtime.GameDomain.UnloadCurrent();
                Unbound.Runtime.GameDomain.ReloadAfterUnload(collectible: true);

                var gen2Consumer = Unbound.Runtime.GameDomain.Find(consumerName);
                var gen2Scanner = Unbound.Runtime.GameDomain.Find(scannerName);
                Assert.NotNull(gen2Consumer);
                Assert.NotSame(pinnedGen1Consumer, gen2Consumer);
                Assert.True(Unbound.Runtime.GameDomain.IsStaleCollectible(pinnedGen1Consumer));
                Assert.True(Unbound.Runtime.GameDomain.IsStaleCollectible(pinnedGen1Dynamic));
                Assert.False(Unbound.Runtime.GameDomain.IsStaleCollectible(gen2Consumer));

                // Negative control: raw AppDomain.CurrentDomain.GetAssemblies() still leaks the
                // unloading Gen 1 assemblies into the process-wide AppDomain list.
                var rawAll = AppDomain.CurrentDomain.GetAssemblies();
                Assert.Contains(pinnedGen1Consumer, rawAll);
                Assert.Contains(pinnedGen1Dynamic, rawAll);

                // Fixed via FrameworkShims: shimmed AppDomain.GetAssemblies() hides stale Gen 1
                // assemblies and their dynamic assemblies, exposes Gen 2, and avoids ReflectionTypeLoadException.
                var scannerType = gen2Scanner.GetType("Scanner");
                var gen2Visible = (Assembly[])scannerType.GetMethod("LiveAssemblies").Invoke(null, null);
                var gen2DelegateVisible = (Assembly[])scannerType.GetMethod("LiveAssembliesViaDelegate").Invoke(null, null);
                Assert.DoesNotContain(pinnedGen1Consumer, gen2Visible);
                Assert.DoesNotContain(pinnedGen1Dynamic, gen2Visible);
                Assert.Contains(gen2Consumer, gen2Visible);
                Assert.DoesNotContain(pinnedGen1Consumer, gen2DelegateVisible);
                Assert.Contains(gen2Consumer, gen2DelegateVisible);
                Assert.True((bool)scannerType.GetMethod("NullDomainThrows").Invoke(null, null));
                Assert.Equal(1, (int)scannerType.GetMethod("CountTypesAcrossLiveAssemblies").Invoke(null, new object[] { consumerName }));

                // Also verify that an unloading collectible ILPP context ("ILPP context ...")
                // whose assembly references an un-loaded dependency is hidden from shimmed
                // AppDomain.GetAssemblies() (preventing ReflectionTypeLoadException 0x80131509),
                // while raw AppDomain.CurrentDomain.GetAssemblies() still exposes it.
                var ilppAlc = new UnloadingIlppProbeAlc(depBytes);
                ilppWeak = new WeakReference(ilppAlc, trackResurrection: true);
                var ilppConsumer = ilppAlc.LoadFromStream(new MemoryStream(consumerBytes));
                ilppAlc.Unload();
                Assert.True(Unbound.Runtime.GameDomain.IsStaleCollectible(ilppConsumer));
                Assert.Contains(ilppConsumer, AppDomain.CurrentDomain.GetAssemblies());
                // Negative control: calling GetTypes() on the unloading ILPP assembly throws
                // ReflectionTypeLoadException with 0x80131509.
                var rtl = Assert.Throws<ReflectionTypeLoadException>(() => ilppConsumer.GetTypes());
                Assert.Contains(rtl.LoaderExceptions, e => e != null && e.HResult == unchecked((int)0x80131509));

                var visibleWithIlpp = (Assembly[])scannerType.GetMethod("LiveAssemblies").Invoke(null, null);
                Assert.DoesNotContain(ilppConsumer, visibleWithIlpp);
                Assert.Equal(1, (int)scannerType.GetMethod("CountTypesAcrossLiveAssemblies").Invoke(null, new object[] { consumerName }));
            }
            catch (Exception e)
            {
                failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
            }
            finally
            {
                gen2Weak = Unbound.Runtime.GameDomain.UnloadCurrent();
            }
            return (gen1Weak, gen2Weak, ilppWeak, failure);
        }

        sealed class UnloadingIlppProbeAlc : System.Runtime.Loader.AssemblyLoadContext
        {
            readonly byte[] m_DepBytes;
            internal UnloadingIlppProbeAlc(byte[] depBytes) : base("ILPP context probe", isCollectible: true) => m_DepBytes = depBytes;
            protected override Assembly Load(AssemblyName assemblyName) =>
                assemblyName.Name != null && assemblyName.Name.StartsWith("StaleDep_", StringComparison.Ordinal)
                    ? LoadFromStream(new MemoryStream(m_DepBytes))
                    : null;
        }

        [Fact]
        public void MonoProcess_SplitsUnixSingleQuotedArguments_AndRedirectsProcessStart()
        {
            var tokens = new List<string>();
            Assert.True(Unbound.MonoProcess.TrySplitUnixArguments("'/bin/sh' -c 'echo hello world'", tokens));
            Assert.Equal(new[] { "/bin/sh", "-c", "echo hello world" }, tokens);

            // Escaped quote & adjacent quoted/unquoted segments.
            tokens.Clear();
            Assert.True(Unbound.MonoProcess.TrySplitUnixArguments("-o 'path/with spaces/out.txt' --flag=\"a b\"", tokens));
            Assert.Equal(new[] { "-o", "path/with spaces/out.txt", "--flag=a b" }, tokens);

            // Unterminated single quote returns false so caller falls back cleanly.
            tokens.Clear();
            Assert.False(Unbound.MonoProcess.TrySplitUnixArguments("-c 'unterminated", tokens));

            // End-to-end Process.Start redirect on Unix executes single-quoted args properly.
            if (!OperatingSystem.IsWindows())
            {
                var image = Compile("""
                    using System.Diagnostics;

                    public static class ProcessProbe
                    {
                        public static string Run()
                        {
                            var psi = new ProcessStartInfo
                            {
                                FileName = "/bin/sh",
                                Arguments = "-c 'printf ok-single-quote'",
                                UseShellExecute = false,
                                RedirectStandardOutput = true,
                                CreateNoWindow = true,
                            };
                            using var p = Process.Start(psi);
                            string stdout = p.StandardOutput.ReadToEnd();
                            p.WaitForExit();
                            return stdout;
                        }
                    }
                    """);

                var redirected = FrameworkShims.Redirect(image);
                Assert.NotSame(image, redirected);
                CollectibleContexts.Use(nameof(MonoProcess_SplitsUnixSingleQuotedArguments_AndRedirectsProcessStart), context =>
                {
                    var asm = context.LoadFromStream(new MemoryStream(redirected));
                    var output = (string)asm.GetType("ProcessProbe").GetMethod("Run").Invoke(null, null);
                    Assert.Equal("ok-single-quote", output);
                });
            }
        }

        [Fact]
        public void ArrayPoolSharedRedirectsCallAndLdftnForEditorAndUnloadsCollectibleAlc()
        {
            var image = Compile("""
                using System;
                using System.Buffers;

                public struct CollectiblePoolItem { public int Value; }

                public static class ArrayPoolProbe
                {
                    public static bool RunDirect()
                    {
                        var collectiblePool = ArrayPool<CollectiblePoolItem>.Shared;
                        var buf = collectiblePool.Rent(4);
                        buf[0].Value = 42;
                        collectiblePool.Return(buf);

                        var nonCollectiblePool = ArrayPool<byte>.Shared;
                        return !ReferenceEquals(collectiblePool, null)
                            && ReferenceEquals(nonCollectiblePool, ArrayPool<byte>.Shared);
                    }

                    public static bool RunViaDelegate()
                    {
                        Func<ArrayPool<CollectiblePoolItem>> getter = GetSharedPool;
                        var pool = getter();
                        var buf = pool.Rent(2);
                        pool.Return(buf);
                        return pool != null;
                    }

                    static ArrayPool<CollectiblePoolItem> GetSharedPool() => ArrayPool<CollectiblePoolItem>.Shared;
                }
                """);

            // Add an explicit Ldftn of ArrayPool<CollectiblePoolItem>.get_Shared in IL to verify both Call and Ldftn rewrites.
            byte[] withLdftn;
            using (var ms = new MemoryStream(image))
            using (var module = ModuleDefinition.ReadModule(ms))
            {
                var probe = module.GetType("ArrayPoolProbe");
                var direct = probe.Methods.Single(m => m.Name == "RunDirect");
                var getSharedRef = direct.Body.Instructions
                    .Select(i => i.Operand as MethodReference)
                    .First(m => m != null && m.Name == "get_Shared" && m.DeclaringType.FullName.Contains("CollectiblePoolItem"));

                var viaLdftn = probe.Methods.Single(m => m.Name == "RunViaDelegate");
                var ldftn = viaLdftn.Body.Instructions.Single(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ldftn);
                ldftn.Operand = getSharedRef;

                using var outMs = new MemoryStream();
                module.Write(outMs);
                withLdftn = outMs.ToArray();
            }

            // Control: player-only rewrite must NOT redirect ArrayPool<T>.Shared.
            var playerRedirected = FrameworkShims.RedirectForPlayer(withLdftn);
            Assert.Same(withLdftn, playerRedirected);

            // Editor rewrite must redirect both Call and Ldftn to Unbound.MonoArrayPool.GetShared<T>().
            var redirected = FrameworkShims.Redirect(withLdftn);
            Assert.NotSame(withLdftn, redirected);

            using (var ms = new MemoryStream(redirected))
            using (var module = ModuleDefinition.ReadModule(ms))
            {
                var probe = module.GetType("ArrayPoolProbe");
                var directRefs = probe.Methods.Single(m => m.Name == "RunDirect").Body.Instructions
                    .Where(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Call && i.Operand is MethodReference)
                    .Select(i => (MethodReference)i.Operand)
                    .Where(m => m.DeclaringType.FullName == typeof(Unbound.MonoArrayPool).FullName && m.Name == nameof(Unbound.MonoArrayPool.GetShared))
                    .ToList();
                Assert.Equal(3, directRefs.Count);

                var ldftnTarget = probe.Methods.Single(m => m.Name == "RunViaDelegate").Body.Instructions
                    .Where(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ldftn && i.Operand is MethodReference)
                    .Select(i => (MethodReference)i.Operand)
                    .Single();
                Assert.Equal(typeof(Unbound.MonoArrayPool).FullName, ldftnTarget.DeclaringType.FullName);
                Assert.Equal(nameof(Unbound.MonoArrayPool.GetShared), ldftnTarget.Name);
            }

            // Execute rewritten assembly inside a collectible ALC and confirm the ALC collects cleanly.
            var weakAlc = RunRedirectedArrayPoolProbe(redirected);
            for (int i = 0; i < 15 && weakAlc.IsAlive; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
            Assert.False(weakAlc.IsAlive, "Collectible ALC using rewritten ArrayPool<T>.Shared must unload cleanly");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference RunRedirectedArrayPoolProbe(byte[] redirected)
        {
            var alc = new System.Runtime.Loader.AssemblyLoadContext("ArrayPoolShimProbe", isCollectible: true);
            var weak = new WeakReference(alc, trackResurrection: true);
            try
            {
                var asm = alc.LoadFromStream(new MemoryStream(redirected));
                var probe = asm.GetType("ArrayPoolProbe");
                Assert.True((bool)probe.GetMethod("RunDirect").Invoke(null, null));
                Assert.True((bool)probe.GetMethod("RunViaDelegate").Invoke(null, null));
            }
            finally
            {
                alc.Unload();
            }
            return weak;
        }

        [Fact]
        public void BinaryFormatterDeserializeResolvesCollectibleGameDomainAssembliesAndPreservesSettings()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-bf-collectible-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = Unbound.Runtime.GameDomain.ImageFilter;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));

                var (rawWeak, fixedWeak, failure) = RunCollectibleBinaryFormatterScenario(tempDir);

                // Drain every unloaded collectible context before returning or rethrowing so deferred
                // collection never flushes CoreCLR's cast table during a later test (CollectibleContexts contract).
                bool rawCollected = rawWeak == null || CollectibleContexts.WaitForCollection(rawWeak);
                bool fixedCollected = fixedWeak == null || CollectibleContexts.WaitForCollection(fixedWeak);
                failure?.Throw();
                Assert.NotNull(rawWeak);
                Assert.NotNull(fixedWeak);
                Assert.True(rawCollected, "Raw collectible GameLoadContext was not collected");
                Assert.True(fixedCollected, "Redirected collectible GameLoadContext was not collected");
            }
            finally
            {
                Unbound.Runtime.GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static (WeakReference RawWeak, WeakReference FixedWeak, System.Runtime.ExceptionServices.ExceptionDispatchInfo Failure)
            RunCollectibleBinaryFormatterScenario(string tempDir)
        {
            var suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
            var modelName = "BfDataModel_" + suffix;
            var readerName = "BfReader_" + suffix;
            WeakReference rawWeak = null;
            WeakReference fixedWeak = null;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo failure = null;
            try
            {
                var srfRef = MetadataReference.CreateFromFile(
                    typeof(System.Runtime.Serialization.Formatters.Binary.BinaryFormatter).Assembly.Location);

                const string modelSource = """
                    using System;
                    using System.Reflection;

                    [assembly: AssemblyVersion("1.0.0.0")]

                    namespace BfProbeModel
                    {
                        [Serializable]
                        public class RecordBase
                        {
                            public int Id;
                        }

                        [Serializable]
                        public sealed class NestedPayload
                        {
                            public int[] Scores;
                        }

                        [Serializable]
                        public sealed class ItemRecord : RecordBase
                        {
                            public string Label;
                            public NestedPayload Nested;
                        }

                        [Serializable]
                        public sealed class Envelope
                        {
                            public System.Collections.Generic.List<RecordBase> Items;
                            public ItemRecord[] Flat;
                            public ItemRecord[,] Grid;
                        }

                        [Serializable]
                        public sealed class SurrogateTarget
                        {
                            public int Value;
                        }
                    }
                    """;

                var modelComp = WideFloatsTests.Compilation(modelSource, OptimizationLevel.Release, modelName);
                var modelBytes = WideFloatsTests.Emit(modelComp).Image;
                var modelPath = Path.Combine(tempDir, modelName + ".dll");
                File.WriteAllBytes(modelPath, modelBytes);

                const string readerSource = """
                    using System;
                    using System.Collections.Generic;
                    using System.IO;
                    using System.Runtime.Serialization;
                    using System.Runtime.Serialization.Formatters;
                    using System.Runtime.Serialization.Formatters.Binary;
                    using BfProbeModel;

                    #pragma warning disable SYSLIB0011

                    public static class BfReaderProbe
                    {
                        public static byte[] SerializeEnvelope()
                        {
                            var a = new ItemRecord { Id = 10, Label = "alpha", Nested = new NestedPayload { Scores = new[] { 3, 5, 8 } } };
                            var b = new ItemRecord { Id = 20, Label = "beta", Nested = new NestedPayload { Scores = new[] { 13 } } };
                            var env = new Envelope
                            {
                                Items = new List<RecordBase> { a, b },
                                Flat = new[] { a, b },
                                Grid = new[,] { { a }, { b } },
                            };
                            using var ms = new MemoryStream();
                            new BinaryFormatter().Serialize(ms, env);
                            return ms.ToArray();
                        }

                        public static byte[] SerializeListOnly()
                        {
                            var list = new List<RecordBase>
                            {
                                new ItemRecord { Id = 42, Label = "list-item", Nested = new NestedPayload { Scores = new[] { 7, 9 } } },
                            };
                            using var ms = new MemoryStream();
                            new BinaryFormatter().Serialize(ms, list);
                            return ms.ToArray();
                        }

                        public static string DeserializeDirect(byte[] data)
                        {
                            var bf = new BinaryFormatter();
                            using var ms = new MemoryStream(data);
                            var env = (Envelope)bf.Deserialize(ms);
                            if (bf.Binder != null) return "MUTATED_BINDER";
                            var first = (ItemRecord)env.Items[0];
                            var second = env.Grid[1, 0];
                            return $"{env.Items.Count}:{first.Id}:{first.Label}:{first.Nested.Scores[2]}:{env.Flat.Length}:{second.Id}:{second.Label}";
                        }

                        public static string DeserializeListViaInterface(byte[] data)
                        {
                            IFormatter fmt = new BinaryFormatter();
                            using var ms = new MemoryStream(data);
                            var list = (List<RecordBase>)fmt.Deserialize(ms);
                            var item = (ItemRecord)list[0];
                            return $"{list.Count}:{item.Id}:{item.Label}:{item.Nested.Scores[1]}";
                        }

                        sealed class PassthroughBinder : SerializationBinder
                        {
                            public int Calls;
                            public override Type BindToType(string assemblyName, string typeName)
                            {
                                Calls++;
                                return null;
                            }
                        }

                        sealed class RejectingBinder : SerializationBinder
                        {
                            public override Type BindToType(string assemblyName, string typeName) =>
                                throw new InvalidOperationException("blocked-by-binder");
                        }

                        sealed class RemappingBinder : SerializationBinder
                        {
                            public override Type BindToType(string assemblyName, string typeName)
                            {
                                if (typeName == typeof(RecordBase).FullName)
                                    return typeof(ItemRecord);
                                return null;
                            }
                        }

                        public static bool CustomBindersAreHonored(byte[] listBytes)
                        {
                            // 1. Passthrough custom binder returning null runs first, then falls back cleanly.
                            var pass = new PassthroughBinder();
                            var bfPass = new BinaryFormatter { Binder = pass };
                            using (var ms = new MemoryStream(listBytes))
                            {
                                var list = (List<RecordBase>)bfPass.Deserialize(ms);
                                if (list.Count != 1 || pass.Calls == 0 || !ReferenceEquals(bfPass.Binder, pass))
                                    return false;
                            }

                            // 2. Rejecting custom binder exception propagates untouched.
                            var bfReject = new BinaryFormatter { Binder = new RejectingBinder() };
                            bool rejected = false;
                            try
                            {
                                using var ms = new MemoryStream(listBytes);
                                _ = bfReject.Deserialize(ms);
                            }
                            catch (SerializationException ex) when (ex.InnerException is InvalidOperationException io && io.Message == "blocked-by-binder")
                            {
                                rejected = true;
                            }
                            catch (InvalidOperationException ex) when (ex.Message == "blocked-by-binder")
                            {
                                rejected = true;
                            }
                            if (!rejected) return false;

                            // 3. Remapping binder returning a non-null Type takes precedence.
                            byte[] baseBytes;
                            using (var ms = new MemoryStream())
                            {
                                new BinaryFormatter().Serialize(ms, new RecordBase { Id = 99 });
                                baseBytes = ms.ToArray();
                            }
                            var bfRemap = new BinaryFormatter { Binder = new RemappingBinder() };
                            using (var ms = new MemoryStream(baseBytes))
                            {
                                var obj = bfRemap.Deserialize(ms);
                                if (obj is not ItemRecord rec || rec.Id != 99) return false;
                            }
                            return true;
                        }

                        sealed class TargetSurrogate : ISerializationSurrogate
                        {
                            public void GetObjectData(object obj, SerializationInfo info, StreamingContext context) =>
                                info.AddValue("v", ((SurrogateTarget)obj).Value);

                            public object SetObjectData(object obj, SerializationInfo info, StreamingContext context, ISurrogateSelector selector)
                            {
                                var t = (SurrogateTarget)obj;
                                t.Value = info.GetInt32("v") + (int)context.Context;
                                return t;
                            }
                        }

                        public static int PreservesSurrogateAndContext()
                        {
                            var selector = new SurrogateSelector();
                            var ctx = new StreamingContext(StreamingContextStates.Other, 100);
                            selector.AddSurrogate(typeof(SurrogateTarget), ctx, new TargetSurrogate());
                            var bf = new BinaryFormatter(selector, ctx);
                            byte[] data;
                            using (var ms = new MemoryStream())
                            {
                                bf.Serialize(ms, new SurrogateTarget { Value = 23 });
                                data = ms.ToArray();
                            }
                            using (var ms = new MemoryStream(data))
                            {
                                var res = (SurrogateTarget)bf.Deserialize(ms);
                                return res.Value;
                            }
                        }

                        public static bool AssemblyFormatSimpleVsFull(byte[] listBytes)
                        {
                            // Patch "Version=1.0.0.0" -> "Version=9.0.0.0" in the serialized payload.
                            var patched = (byte[])listBytes.Clone();
                            var needle = System.Text.Encoding.ASCII.GetBytes("Version=1.0.0.0");
                            var replacement = System.Text.Encoding.ASCII.GetBytes("Version=9.0.0.0");
                            int count = 0;
                            for (int i = 0; i <= patched.Length - needle.Length; i++)
                            {
                                bool match = true;
                                for (int j = 0; j < needle.Length; j++)
                                    if (patched[i + j] != needle[j]) { match = false; break; }
                                if (match)
                                {
                                    Array.Copy(replacement, 0, patched, i, replacement.Length);
                                    count++;
                                }
                            }
                            if (count == 0) return false;

                            // FormatterAssemblyStyle.Simple ignores version mismatch.
                            var bfSimple = new BinaryFormatter { AssemblyFormat = FormatterAssemblyStyle.Simple };
                            using (var ms = new MemoryStream(patched))
                            {
                                var list = (List<RecordBase>)bfSimple.Deserialize(ms);
                                if (list.Count != 1) return false;
                            }

                            // FormatterAssemblyStyle.Full rejects version mismatch with SerializationException.
                            var bfFull = new BinaryFormatter { AssemblyFormat = FormatterAssemblyStyle.Full };
                            try
                            {
                                using var ms = new MemoryStream(patched);
                                _ = bfFull.Deserialize(ms);
                                return false;
                            }
                            catch (SerializationException)
                            {
                                return true;
                            }
                        }

                        public static bool MissingAssemblyStillThrowsSerializationException(byte[] listBytes, string modelName)
                        {
                            var patched = (byte[])listBytes.Clone();
                            var needle = System.Text.Encoding.ASCII.GetBytes(modelName);
                            var replacement = System.Text.Encoding.ASCII.GetBytes("NoSuchAsm" + new string('X', modelName.Length - 9));
                            int count = 0;
                            for (int i = 0; i <= patched.Length - needle.Length; i++)
                            {
                                bool match = true;
                                for (int j = 0; j < needle.Length; j++)
                                    if (patched[i + j] != needle[j]) { match = false; break; }
                                if (match)
                                {
                                    Array.Copy(replacement, 0, patched, i, replacement.Length);
                                    count++;
                                }
                            }
                            if (count == 0) return false;
                            try
                            {
                                using var ms = new MemoryStream(patched);
                                _ = new BinaryFormatter().Deserialize(ms);
                                return false;
                            }
                            catch (SerializationException)
                            {
                                return true;
                            }
                        }

                        public static bool NullReceiverThrows()
                        {
                            bool a = false, b = false;
                            try { BinaryFormatter bf = null; _ = bf.Deserialize(Stream.Null); }
                            catch (NullReferenceException) { a = true; }
                            try { IFormatter fmt = null; _ = fmt.Deserialize(Stream.Null); }
                            catch (NullReferenceException) { b = true; }
                            return a && b;
                        }

                        sealed class CustomFormatter : IFormatter
                        {
                            public SerializationBinder Binder { get; set; }
                            public StreamingContext Context { get; set; }
                            public ISurrogateSelector SurrogateSelector { get; set; }
                            public int DeserializeCalls;
                            public object Deserialize(Stream serializationStream)
                            {
                                DeserializeCalls++;
                                return "custom:" + serializationStream.Length;
                            }
                            public void Serialize(Stream serializationStream, object graph) => throw new NotImplementedException();
                        }

                        public static string CustomIFormatterPassthrough()
                        {
                            var custom = new CustomFormatter();
                            IFormatter fmt = custom;
                            using var ms = new MemoryStream(new byte[] { 1, 2, 3, 4 });
                            var result = (string)fmt.Deserialize(ms);
                            return $"{result}:{custom.DeserializeCalls}";
                        }
                    }
                    """;

                var readerComp = WideFloatsTests.Compilation(readerSource, OptimizationLevel.Release, readerName)
                    .AddReferences(MetadataReference.CreateFromImage(modelBytes), srfRef);
                var readerBytes = WideFloatsTests.Emit(readerComp).Image;
                var readerPath = Path.Combine(tempDir, readerName + ".dll");
                File.WriteAllBytes(readerPath, readerBytes);

                // Player-only redirect routes BinaryFormatter Serialize/Deserialize through MonoBinaryFormatter
                // so zero-JIT NativeAOT hosts use NrbfBinaryFormatter while CoreCLR JIT players pass through.
                var playerRedirected = FrameworkShims.RedirectForPlayer(readerBytes);
                using (var playerStream = new MemoryStream(playerRedirected))
                using (var playerModule = ModuleDefinition.ReadModule(playerStream))
                {
                    var calls = playerModule.GetType("BfReaderProbe").Methods
                        .Where(m => m.HasBody)
                        .SelectMany(m => m.Body.Instructions)
                        .Select(i => i.Operand as MethodReference)
                        .Where(r => r != null && r.DeclaringType.FullName == typeof(Unbound.MonoBinaryFormatter).FullName)
                        .ToList();
                    Assert.NotEmpty(calls);
                }

                var gameAssemblies = new List<Unbound.Runtime.GameAssembly>
                {
                    new() { Name = modelName, Dll = modelPath, PluginGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", SourcePath = "Assets/Plugins/Model.dll" },
                    new() { Name = readerName, Dll = readerPath, SourcePath = "Assets/Reader.cs", Sources = new[] { "Assets/Reader.cs" } },
                };

                // Negative control WITHOUT FrameworkShims.Redirect: CoreCLR BinaryFormatter in default ALC
                // fails with SerializationException ("Unable to find assembly '...'") on collectible GameDomain.
                Unbound.Runtime.GameDomain.ImageFilter = null;
                Unbound.Runtime.GameDomain.Load(gameAssemblies, facadeDir: null, collectible: true);
                try
                {
                    var rawReader = Unbound.Runtime.GameDomain.Find(readerName);
                    Assert.NotNull(rawReader);
                    var rawProbe = rawReader.GetType("BfReaderProbe");
                    var envBytes = (byte[])rawProbe.GetMethod("SerializeEnvelope").Invoke(null, null);
                    var tie = Assert.Throws<TargetInvocationException>(() => rawProbe.GetMethod("DeserializeDirect").Invoke(null, new object[] { envBytes }));
                    var serEx = Assert.IsType<System.Runtime.Serialization.SerializationException>(tie.InnerException);
                    Assert.Contains(modelName, serEx.Message, StringComparison.Ordinal);
                }
                finally
                {
                    var oldCtx = Unbound.Runtime.GameDomain.CurrentContext;
                    UnityEditor.EditStartupDomainReload.ClearBinaryFormatterCaches(oldCtx);
                    rawWeak = Unbound.Runtime.GameDomain.UnloadCurrent();
                }

                // Fixed WITH FrameworkShims.Redirect: BinaryFormatter.Deserialize and IFormatter.Deserialize
                // resolve collectible game/plugin assemblies, generics, arrays, custom binders, surrogates, and AssemblyFormat.
                Unbound.Runtime.GameDomain.ImageFilter = (image, pdb) => (FrameworkShims.Redirect(image), pdb);
                Unbound.Runtime.GameDomain.Load(gameAssemblies, facadeDir: null, collectible: true);
                try
                {
                    var reader = Unbound.Runtime.GameDomain.Find(readerName);
                    Assert.NotNull(reader);
                    var probe = reader.GetType("BfReaderProbe");
                    var envBytes = (byte[])probe.GetMethod("SerializeEnvelope").Invoke(null, null);
                    var listBytes = (byte[])probe.GetMethod("SerializeListOnly").Invoke(null, null);

                    Assert.Equal("2:10:alpha:8:2:20:beta", (string)probe.GetMethod("DeserializeDirect").Invoke(null, new object[] { envBytes }));
                    Assert.Equal("1:42:list-item:9", (string)probe.GetMethod("DeserializeListViaInterface").Invoke(null, new object[] { listBytes }));
                    Assert.True((bool)probe.GetMethod("CustomBindersAreHonored").Invoke(null, new object[] { listBytes }));
                    Assert.Equal(123, (int)probe.GetMethod("PreservesSurrogateAndContext").Invoke(null, null));
                    Assert.True((bool)probe.GetMethod("AssemblyFormatSimpleVsFull").Invoke(null, new object[] { listBytes }));
                    Assert.True((bool)probe.GetMethod("MissingAssemblyStillThrowsSerializationException").Invoke(null, new object[] { listBytes, modelName }));
                    Assert.True((bool)probe.GetMethod("NullReceiverThrows").Invoke(null, null));
                    Assert.Equal("custom:4:1", (string)probe.GetMethod("CustomIFormatterPassthrough").Invoke(null, null));
                }
                finally
                {
                    var oldCtx = Unbound.Runtime.GameDomain.CurrentContext;
                    UnityEditor.EditStartupDomainReload.ClearBinaryFormatterCaches(oldCtx);
                    fixedWeak = Unbound.Runtime.GameDomain.UnloadCurrent();
                }
            }
            catch (Exception e)
            {
                failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
            }
            return (rawWeak, fixedWeak, failure);
        }

        [Serializable]
        enum NrbfTestKind { Alpha = 1, Beta = 2 }

        [Serializable]
        class NrbfBaseEntity
        {
            public string Id;
            private int _secret = 7;
            public int Secret { get => _secret; set => _secret = value; }
        }

        [Serializable]
        sealed class NrbfDerivedEntity : NrbfBaseEntity
        {
            public NrbfTestKind Kind;
            public List<NrbfNestedChild> Children;
            public Dictionary<string, Dictionary<string, string>> LocMap;
            public Guid Token;
            public Version AppVersion;
            public HashSet<string> Tags;
            public HashSet<int> EmptyNumbers;
            public DateTime Timestamp;
            public TimeSpan Duration;
            public decimal Price;
            public int[] Scores;
            public NrbfBaseEntity SelfRef;

            [Serializable]
            public sealed class NrbfNestedChild
            {
                public string Label;
                public float Weight;
            }
        }

        [Fact]
        public void NrbfBinaryFormatterInteropsWithCoreClrBinaryFormatterAndRoundTrips()
        {
            var original = new List<NrbfBaseEntity>
            {
                new NrbfDerivedEntity
                {
                    Id = "row-1",
                    Secret = 42,
                    Kind = NrbfTestKind.Beta,
                    Children = new List<NrbfDerivedEntity.NrbfNestedChild>
                    {
                        new NrbfDerivedEntity.NrbfNestedChild { Label = "c1", Weight = 1.5f },
                        new NrbfDerivedEntity.NrbfNestedChild { Label = "c2", Weight = 2.25f },
                    },
                    LocMap = new Dictionary<string, Dictionary<string, string>>
                    {
                        ["en"] = new Dictionary<string, string> { ["ok"] = "OK", ["cancel"] = "Cancel" },
                        ["ru"] = new Dictionary<string, string> { ["ok"] = "Хорошо" },
                    },
                    Token = new Guid("12345678-1234-5678-9abc-def012345678"),
                    AppVersion = new Version(3, 18, 0, 7),
                    Tags = new HashSet<string> { "alpha", "beta" },
                    EmptyNumbers = new HashSet<int>(),
                    Timestamp = new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc),
                    Duration = TimeSpan.FromSeconds(95),
                    Price = 19.99m,
                    Scores = new[] { 10, 20, 30 },
                },
            };
            ((NrbfDerivedEntity)original[0]).SelfRef = original[0];

#pragma warning disable SYSLIB0011
            // 1) CoreCLR BinaryFormatter.Serialize -> NrbfBinaryFormatter.Deserialize
            byte[] bclBytes;
            using (var ms = new MemoryStream())
            {
                new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Serialize(ms, original);
                bclBytes = ms.ToArray();
            }

            var fromBcl = Assert.IsType<List<NrbfBaseEntity>>(
                Unbound.NrbfBinaryFormatter.Deserialize(new MemoryStream(bclBytes)));
            Assert.Single(fromBcl);
            var d1 = Assert.IsType<NrbfDerivedEntity>(fromBcl[0]);
            Assert.Equal("row-1", d1.Id);
            Assert.Equal(42, d1.Secret);
            Assert.Equal(NrbfTestKind.Beta, d1.Kind);
            Assert.Equal(2, d1.Children.Count);
            Assert.Equal("c1", d1.Children[0].Label);
            Assert.Equal(2.25f, d1.Children[1].Weight);
            Assert.Equal("Cancel", d1.LocMap["en"]["cancel"]);
            Assert.Equal("Хорошо", d1.LocMap["ru"]["ok"]);
            Assert.Equal(new Guid("12345678-1234-5678-9abc-def012345678"), d1.Token);
            Assert.Equal(new Version(3, 18, 0, 7), d1.AppVersion);
            Assert.Equal(new HashSet<string> { "alpha", "beta" }, d1.Tags);
            Assert.NotNull(d1.EmptyNumbers);
            Assert.Empty(d1.EmptyNumbers);
            Assert.Equal(new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc), d1.Timestamp);
            Assert.Equal(TimeSpan.FromSeconds(95), d1.Duration);
            Assert.Equal(19.99m, d1.Price);
            Assert.Equal(new[] { 10, 20, 30 }, d1.Scores);
            Assert.Same(d1, d1.SelfRef);

            // 2) NrbfBinaryFormatter.Serialize -> NrbfBinaryFormatter.Deserialize AND CoreCLR BinaryFormatter.Deserialize
            byte[] nrbfBytes;
            using (var ms = new MemoryStream())
            {
                Unbound.NrbfBinaryFormatter.Serialize(ms, original);
                nrbfBytes = ms.ToArray();
            }

            var fromNrbf = Assert.IsType<List<NrbfBaseEntity>>(
                Unbound.NrbfBinaryFormatter.Deserialize(new MemoryStream(nrbfBytes)));
            var d2 = Assert.IsType<NrbfDerivedEntity>(Assert.Single(fromNrbf));
            Assert.Equal("row-1", d2.Id);
            Assert.Equal(42, d2.Secret);
            Assert.Equal("OK", d2.LocMap["en"]["ok"]);
            Assert.Equal(new Version(3, 18, 0, 7), d2.AppVersion);
            Assert.Equal(new HashSet<string> { "alpha", "beta" }, d2.Tags);
            Assert.NotNull(d2.EmptyNumbers);
            Assert.Empty(d2.EmptyNumbers);
            Assert.Same(d2, d2.SelfRef);

            var backInBcl = Assert.IsType<List<NrbfBaseEntity>>(
                new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Deserialize(new MemoryStream(nrbfBytes)));
            var d3 = Assert.IsType<NrbfDerivedEntity>(Assert.Single(backInBcl));
            Assert.Equal("row-1", d3.Id);
            Assert.Equal(42, d3.Secret);
            Assert.Equal(2, d3.Children.Count);
            Assert.Equal("c2", d3.Children[1].Label);
            Assert.Equal("Хорошо", d3.LocMap["ru"]["ok"]);
            Assert.Equal(new Guid("12345678-1234-5678-9abc-def012345678"), d3.Token);
            Assert.Equal(new Version(3, 18, 0, 7), d3.AppVersion);
            Assert.Equal(new HashSet<string> { "alpha", "beta" }, d3.Tags);
            Assert.NotNull(d3.EmptyNumbers);
            Assert.Empty(d3.EmptyNumbers);
            Assert.Same(d3, d3.SelfRef);
#pragma warning restore SYSLIB0011
        }

        [Fact]
        public void NrbfBinaryFormatterRejectsMalformedTruncatedAndCyclicStreams()
        {
            static MemoryStream BuildStream(Action<BinaryWriter> writeBody)
            {
                var ms = new MemoryStream();
                using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write((byte)0); // SerializedStreamHeader
                    bw.Write(1);       // rootId
                    bw.Write(-1);      // headerId
                    bw.Write(1);       // major
                    bw.Write(0);       // minor
                    writeBody(bw);
                    bw.Write((byte)11); // MessageEnd
                }
                ms.Position = 0;
                return ms;
            }

            // 1) Truncated byte array (declares 10 bytes, only 2 present) -> EndOfStreamException
            using (var ms = BuildStream(bw =>
            {
                bw.Write((byte)15); // ArraySinglePrimitive
                bw.Write(1);        // objectId
                bw.Write(10);       // length
                bw.Write((byte)2);  // PrimByte
                bw.Write((byte)0xAA);
                bw.Write((byte)0xBB);
            }))
            {
                Assert.Throws<EndOfStreamException>(() => Unbound.NrbfBinaryFormatter.Deserialize(ms));
            }

            // 2) Negative array length -> SerializationException (not OverflowException)
            using (var ms = BuildStream(bw =>
            {
                bw.Write((byte)15); // ArraySinglePrimitive
                bw.Write(1);
                bw.Write(-5);
                bw.Write((byte)8);  // PrimInt32
            }))
            {
                Assert.Throws<System.Runtime.Serialization.SerializationException>(
                    () => Unbound.NrbfBinaryFormatter.Deserialize(ms));
            }

            // 3) ObjectNullMultiple with count == 0 (would infinite-loop without guard) -> SerializationException
            using (var ms = BuildStream(bw =>
            {
                bw.Write((byte)16); // ArraySingleObject
                bw.Write(1);
                bw.Write(2);        // 2 elements
                bw.Write((byte)14); // ObjectNullMultiple
                bw.Write(0);        // invalid count
            }))
            {
                Assert.Throws<System.Runtime.Serialization.SerializationException>(
                    () => Unbound.NrbfBinaryFormatter.Deserialize(ms));
            }

            // 4) ObjectNullMultiple256 overflowing remaining array slots -> SerializationException
            using (var ms = BuildStream(bw =>
            {
                bw.Write((byte)16); // ArraySingleObject
                bw.Write(1);
                bw.Write(2);        // 2 elements
                bw.Write((byte)13); // ObjectNullMultiple256
                bw.Write((byte)5);  // exceeds remaining 2
            }))
            {
                Assert.Throws<System.Runtime.Serialization.SerializationException>(
                    () => Unbound.NrbfBinaryFormatter.Deserialize(ms));
            }

            // 5) BinaryArray with rank 0 -> SerializationException
            using (var ms = BuildStream(bw =>
            {
                bw.Write((byte)7); // BinaryArray
                bw.Write(1);
                bw.Write((byte)0); // Single
                bw.Write(0);       // invalid rank 0
            }))
            {
                Assert.Throws<System.Runtime.Serialization.SerializationException>(
                    () => Unbound.NrbfBinaryFormatter.Deserialize(ms));
            }

            // 6) Cyclic non-pre-cached Nullable<int> self-reference -> SerializationException (not StackOverflow)
            using (var ms = BuildStream(bw =>
            {
                bw.Write((byte)4); // SystemClassWithMembersAndTypes
                bw.Write(1);
                bw.Write("System.Nullable`1[[System.Int32, mscorlib]]");
                bw.Write(2);
                bw.Write("hasValue");
                bw.Write("value");
                bw.Write((byte)0); // Primitive
                bw.Write((byte)2); // Object
                bw.Write((byte)1); // Boolean
                bw.Write(true);
                bw.Write((byte)9); // MemberReference -> self (id 1)
                bw.Write(1);
            }))
            {
                Assert.Throws<System.Runtime.Serialization.SerializationException>(
                    () => Unbound.NrbfBinaryFormatter.Deserialize(ms));
            }
        }

        [Fact]
        public void GenericConstraintsRelaxPermitsPartiallyOpenMakeGenericTypeAndRestoresReflectionMetadata()
        {
            const string source = @"
using System;

public abstract class BaseDrawer<T> { }
public abstract class BaseAttrDrawer<TAttr> where TAttr : Attribute { }
public abstract class BaseItem { }
public sealed class DerivedItem : BaseItem { }
public class CustomAttr : Attribute { }

public sealed class PhantomValueWrapper<TDrawer, TDrawnType, T> : BaseDrawer<T>
    where TDrawer : new()
    where T : TDrawnType
{
    public T Value;
}

public sealed class PhantomAttrWrapper<TDrawer, TAttr, TAttrConstraint> : BaseAttrDrawer<TAttr>
    where TDrawer : new()
    where TAttr : TAttrConstraint
    where TAttrConstraint : Attribute
{
    public TAttr Attr;
}

public class BaseWithCtor { public BaseWithCtor() { } }
public sealed class DerivedNoDefaultCtor : BaseWithCtor { public DerivedNoDefaultCtor(int x) { } }

public sealed class PhantomNewConstraintWrapper<U, T>
    where U : new()
    where T : U
{
    public T Value;
}

public sealed class NonPhantomPair<TBase, TDerived> where TDerived : TBase
{
    public TBase Upcast(TDerived value) => value;
    public sealed class Inner { }
}

public sealed class GenericMethodConstraintOwner<U, T> where T : U
{
    public void Helper<TM>() where TM : U { }
}

public static class Probe
{
    public static Type MakePartiallyOpenValue()
    {
        var def = typeof(PhantomValueWrapper<,,>);
        return def.MakeGenericType(typeof(object), typeof(BaseItem), def.GetGenericArguments()[2]);
    }

    public static Type MakePartiallyOpenAttr()
    {
        var def = typeof(PhantomAttrWrapper<,,>);
        return def.MakeGenericType(typeof(object), def.GetGenericArguments()[1], typeof(CustomAttr));
    }

    public static string[] ValueOpenParamConstraints()
    {
        var openT = MakePartiallyOpenValue().GetGenericArguments()[2];
        var cs = openT.GetGenericParameterConstraints();
        var names = new string[cs.Length];
        for (int i = 0; i < cs.Length; i++) names[i] = cs[i].Name;
        return names;
    }

    public static string[] AttrOpenParamConstraints()
    {
        var openA = MakePartiallyOpenAttr().GetGenericArguments()[1];
        var cs = openA.GetGenericParameterConstraints();
        var names = new string[cs.Length];
        for (int i = 0; i < cs.Length; i++) names[i] = cs[i].Name;
        return names;
    }

    public static bool CanInstantiateClosed()
    {
        var v = new PhantomValueWrapper<object, BaseItem, DerivedItem> { Value = new DerivedItem() };
        var a = new PhantomAttrWrapper<object, CustomAttr, Attribute> { Attr = new CustomAttr() };
        var p = new NonPhantomPair<BaseItem, DerivedItem>();
        var n = new PhantomNewConstraintWrapper<BaseWithCtor, DerivedNoDefaultCtor> { Value = new DerivedNoDefaultCtor(7) };
        return v.Value != null && a.Attr != null && p.Upcast(v.Value) == v.Value && n.Value != null;
    }

    public static Type MakePartiallyOpenNonPhantom()
    {
        var def = typeof(NonPhantomPair<,>);
        return def.MakeGenericType(typeof(BaseItem), def.GetGenericArguments()[1]);
    }

    public static Type MakePartiallyOpenNonPhantomNested()
    {
        var def = typeof(NonPhantomPair<,>.Inner);
        return def.MakeGenericType(typeof(BaseItem), def.GetGenericArguments()[1]);
    }

    public static Type MakePartiallyOpenGenericMethodConstraint()
    {
        var def = typeof(GenericMethodConstraintOwner<,>);
        return def.MakeGenericType(typeof(BaseItem), def.GetGenericArguments()[1]);
    }
}
";
            byte[] raw = Compile(source);

            // Control WITHOUT GenericConstraints.Relax: CoreCLR rejects partially-open MakeGenericType on T : TDrawnType.
            var rawAlc = new System.Runtime.Loader.AssemblyLoadContext("gc-raw", isCollectible: true);
            try
            {
                var rawAsm = rawAlc.LoadFromStream(new MemoryStream(raw));
                var rawProbe = rawAsm.GetType("Probe");
                var tie = Assert.Throws<TargetInvocationException>(() => rawProbe.GetMethod("MakePartiallyOpenValue").Invoke(null, null));
                Assert.IsType<TypeLoadException>(tie.InnerException);
            }
            finally { rawAlc.Unload(); }

            // Fixed WITH GenericConstraints.Relax + FrameworkShims.Redirect:
            byte[] adapted = FrameworkShims.Redirect(GenericConstraints.Relax(raw));
            Assert.NotSame(raw, adapted);
            var fixedAlc = new System.Runtime.Loader.AssemblyLoadContext("gc-fixed", isCollectible: true);
            try
            {
                var fixedAsm = fixedAlc.LoadFromStream(new MemoryStream(adapted));
                var probe = fixedAsm.GetType("Probe");

                var partialValue = (Type)probe.GetMethod("MakePartiallyOpenValue").Invoke(null, null);
                Assert.NotNull(partialValue);
                Assert.True(partialValue.ContainsGenericParameters);

                var partialAttr = (Type)probe.GetMethod("MakePartiallyOpenAttr").Invoke(null, null);
                Assert.NotNull(partialAttr);
                Assert.True(partialAttr.ContainsGenericParameters);

                // Reflection via FrameworkShims restores the original cross-parameter constraint names.
                Assert.Equal(new[] { "TDrawnType" }, (string[])probe.GetMethod("ValueOpenParamConstraints").Invoke(null, null));
                Assert.Equal(new[] { "TAttrConstraint" }, (string[])probe.GetMethod("AttrOpenParamConstraints").Invoke(null, null));

                // Closed instantiations and non-phantom upcast methods still verify and run cleanly.
                Assert.True((bool)probe.GetMethod("CanInstantiateClosed").Invoke(null, null));

                // Control: NonPhantomPair (and its nested type) and GenericMethodConstraintOwner are NOT relaxed.
                var nonPhantomTie = Assert.Throws<TargetInvocationException>(() => probe.GetMethod("MakePartiallyOpenNonPhantom").Invoke(null, null));
                Assert.IsType<TypeLoadException>(nonPhantomTie.InnerException);
                var nestedTie = Assert.Throws<TargetInvocationException>(() => probe.GetMethod("MakePartiallyOpenNonPhantomNested").Invoke(null, null));
                Assert.IsType<TypeLoadException>(nestedTie.InnerException);
                var methodConstraintTie = Assert.Throws<TargetInvocationException>(() => probe.GetMethod("MakePartiallyOpenGenericMethodConstraint").Invoke(null, null));
                Assert.IsType<TypeLoadException>(methodConstraintTie.InnerException);
            }
            finally { fixedAlc.Unload(); }
        }

        [Fact]
        public void AssemblyLoadFile_ReusesLoadedGameDomainAssembly_AndResolvesDomainDependencies()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-loadfile-test-" + Guid.NewGuid().ToString("N"));
            string scriptDir = Path.Combine(tempDir, "Library", "ScriptAssemblies");
            Directory.CreateDirectory(scriptDir);
            try
            {
                string depName = "LoadFileDep_" + Guid.NewGuid().ToString("N");
                string depPath = Path.Combine(scriptDir, depName + ".dll");
                byte[] depImage = WideFloatsTests.Emit(WideFloatsTests.Compilation("public class DepBase {}", OptimizationLevel.Release, depName)).Image;
                File.WriteAllBytes(depPath, depImage);

                string consumerName = "LoadFileConsumer_" + Guid.NewGuid().ToString("N");
                string consumerPath = Path.Combine(scriptDir, consumerName + ".dll");
                var consumerComp = WideFloatsTests.Compilation(@"
using System;
using System.Reflection;

public class ConsumerChild : DepBase {}

public static class LoadFileProbe
{
    public static Assembly ViaLoadFile(string p) => Assembly.LoadFile(p);
    public static Assembly ViaLoadFrom(string p) => Assembly.LoadFrom(p);
}
", OptimizationLevel.Release, consumerName)
                    .AddReferences(MetadataReference.CreateFromImage(depImage));
                byte[] consumerImage = WideFloatsTests.Emit(consumerComp).Image;
                File.WriteAllBytes(consumerPath, consumerImage);

                // Control: player redirect leaves Assembly.LoadFile untouched.
                Assert.Same(consumerImage, FrameworkShims.RedirectForPlayer(consumerImage));

                // Editor redirect rewrites Assembly.LoadFile and Assembly.LoadFrom.
                byte[] redirected = FrameworkShims.Redirect(consumerImage);
                Assert.NotSame(consumerImage, redirected);

                // Load both into a GameDomain collectible context with ShownFile pointing to Library/ScriptAssemblies/.
                string viewScriptDir = Path.Combine(tempDir, "ProjectView", "Library", "ScriptAssemblies");
                Directory.CreateDirectory(viewScriptDir);
                string viewConsumerPath = Path.Combine(viewScriptDir, consumerName + ".dll");
                File.WriteAllBytes(viewConsumerPath, consumerImage);

                var savedProject = ProjectInfo.ProjectPath;
                var savedUnbound = ProjectInfo.UnboundDirectoryPath;
                var savedFilter = Unbound.Runtime.GameDomain.ImageFilter;
                var savedVersion = Unbound.Runtime.GameDomain.ImageFilterVersion;
                WeakReference unloaded = null;
                try
                {
                    ProjectInfo.ProjectPath = tempDir;
                    ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                    Unbound.Runtime.GameDomain.ImageFilter = (img, pdb) => (FrameworkShims.Redirect(img), pdb);
                    Unbound.Runtime.GameDomain.ImageFilterVersion = "loadfile-test";
                    var gameAssemblies = new List<Unbound.Runtime.GameAssembly>
                    {
                        new() { Name = depName, Dll = depPath, SourcePath = "Assets/Dep.cs", Sources = new[] { "Assets/Dep.cs" } },
                        new() { Name = consumerName, Dll = consumerPath, SourcePath = "Assets/Consumer.cs", Sources = new[] { "Assets/Consumer.cs" } },
                    };
                    Unbound.Runtime.GameDomain.Load(gameAssemblies, facadeDir: null, collectible: true);
                    var loadedConsumer = Unbound.Runtime.GameDomain.Find(consumerName);
                    Assert.NotNull(loadedConsumer);
                    var probeType = loadedConsumer.GetType("LoadFileProbe");

                    // 1) Direct ShownFile path returns the exact loaded game-domain assembly, and GetTypes() succeeds.
                    var viaDirect = (Assembly)probeType.GetMethod("ViaLoadFile").Invoke(null, new object[] { consumerPath });
                    Assert.Same(loadedConsumer, viaDirect);
                    Assert.Contains(viaDirect.GetTypes(), t => t.Name == "ConsumerChild");

                    // 2) ProjectView/Library/ScriptAssemblies/<name>.dll alias also resolves to the loaded assembly.
                    var viaView = (Assembly)probeType.GetMethod("ViaLoadFile").Invoke(null, new object[] { viewConsumerPath });
                    Assert.Same(loadedConsumer, viaView);
                    Assert.Contains(viaView.GetTypes(), t => t.Name == "ConsumerChild");

                    // 3) Assembly.LoadFrom also reuses the loaded game-domain assembly.
                    var viaLoadFrom = (Assembly)probeType.GetMethod("ViaLoadFrom").Invoke(null, new object[] { consumerPath });
                    Assert.Same(loadedConsumer, viaLoadFrom);

                    // 4) Controls: argument and missing-file exceptions match .NET contracts.
                    Assert.Throws<ArgumentNullException>(() => Unbound.AssemblyFiles.LoadFile(null));
                    Assert.Throws<ArgumentException>(() => Unbound.AssemblyFiles.LoadFile("relative.dll"));
                    Assert.Throws<FileNotFoundException>(() => Unbound.AssemblyFiles.LoadFile(Path.Combine(scriptDir, "DoesNotExist.dll")));
                    Assert.Throws<ArgumentNullException>(() => Unbound.AssemblyFiles.LoadFrom(null));
                    Assert.Throws<ArgumentException>(() => Unbound.AssemblyFiles.LoadFrom(""));
                    Assert.Throws<FileNotFoundException>(() => Unbound.AssemblyFiles.LoadFrom(Path.Combine(scriptDir, "DoesNotExist.dll")));
                }
                finally
                {
                    unloaded = Unbound.Runtime.GameDomain.UnloadCurrent();
                    if (unloaded != null) CollectibleContexts.WaitForCollection(unloaded);
                    Unbound.Runtime.GameDomain.ImageFilter = savedFilter;
                    Unbound.Runtime.GameDomain.ImageFilterVersion = savedVersion;
                    ProjectInfo.ProjectPath = savedProject;
                    ProjectInfo.UnboundDirectoryPath = savedUnbound;
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void LegacyStaticFieldToPropertyRedirect_RewritesRecycledEditorLdsfldToGetter()
        {
            // Synthesize a Unity 2021/2022-style precompiled editor assembly containing
            // `ldsfld UnityEditor.EditorGUI::s_RecycledEditor; ret`.
            var asmName = new AssemblyNameDefinition("LegacyEditorFieldProbe_" + Guid.NewGuid().ToString("N"), new Version(1, 0, 0, 0));
            using var asmDef = AssemblyDefinition.CreateAssembly(asmName, "LegacyEditorFieldProbe.dll", ModuleKind.Dll);
            var module = asmDef.MainModule;

            var objectType = module.ImportReference(typeof(object));
            var editorGuiType = module.ImportReference(typeof(UnityEditor.EditorGUI));
            var recycledType = module.ImportReference(typeof(UnityEditor.EditorGUI).GetNestedType("RecycledTextEditor", BindingFlags.NonPublic));
            var legacyField = new FieldReference("s_RecycledEditor", recycledType, editorGuiType);

            var probeType = new TypeDefinition("", "LegacyFieldProbe",
                Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed | Mono.Cecil.TypeAttributes.BeforeFieldInit,
                objectType);
            module.Types.Add(probeType);

            var readMethod = new MethodDefinition("ReadRecycledEditor",
                Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static,
                objectType);
            var il = readMethod.Body.GetILProcessor();
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldsfld, legacyField);
            il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
            probeType.Methods.Add(readMethod);

            using var rawStream = new MemoryStream();
            asmDef.Write(rawStream);
            byte[] rawImage = rawStream.ToArray();

            // Control: player redirect leaves editor-only static field loads untouched.
            Assert.Same(rawImage, FrameworkShims.RedirectForPlayer(rawImage));

            // Editor redirect rewrites ldsfld -> call UnityEditor.EditorGUI::get_s_RecycledEditor
            // and adds IgnoresAccessChecksTo so calling the internal getter succeeds.
            byte[] redirected = FrameworkShims.Redirect(rawImage);
            Assert.NotSame(rawImage, redirected);

            CollectibleContexts.Use(nameof(LegacyStaticFieldToPropertyRedirect_RewritesRecycledEditorLdsfldToGetter), context =>
            {
                var loaded = context.LoadFromStream(new MemoryStream(redirected));
                var result = loaded.GetType("LegacyFieldProbe").GetMethod("ReadRecycledEditor").Invoke(null, null);
                Assert.NotNull(result);
                Assert.Same(UnityEditor.EditorGUI.s_RecycledEditor, result);
            });
        }

        [Fact]
        public void DragAndDrop_GenericData_ExposesHashtableFieldAndClearsOnPrepareStartDrag()
        {
            var field = typeof(UnityEditor.DragAndDrop).GetField("s_GenericData", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(field);
            Assert.Equal(typeof(System.Collections.Hashtable), field.FieldType);

            try
            {
                UnityEditor.DragAndDrop.PrepareStartDrag();
                UnityEditor.DragAndDrop.SetGenericData("probe-key", "probe-value");
                var table = Assert.IsType<System.Collections.Hashtable>(field.GetValue(null));
                Assert.Equal("probe-value", table["probe-key"]);
                Assert.Equal("probe-value", UnityEditor.DragAndDrop.GetGenericData("probe-key"));

                UnityEditor.DragAndDrop.PrepareStartDrag();
                Assert.Null(UnityEditor.DragAndDrop.GetGenericData("probe-key"));
                Assert.Empty(table);
            }
            finally
            {
                UnityEditor.DragAndDrop.PrepareStartDrag();
            }
        }

        sealed class CountingNestedPropertyDrawer : UnityEditor.PropertyDrawer
        {
            public int OnGuiCalls;
            public int GetHeightCalls;

            public override float GetPropertyHeight(UnityEditor.SerializedProperty property, GUIContent label)
            {
                GetHeightCalls++;
                return UnityEditor.EditorGUI.GetPropertyHeight(property, label, includeChildren: false) + 12f;
            }

            public override void OnGUI(Rect position, UnityEditor.SerializedProperty property, GUIContent label)
            {
                OnGuiCalls++;
                // Calling EditorGUI.PropertyField inside a PropertyDrawer must advance nesting rather
                // than re-entering the same drawer.
                UnityEditor.EditorGUI.PropertyField(position, property, label, includeChildren: false);
            }
        }

        sealed class PropertyHandlerProbeHolder : ScriptableObject
        {
            public int value = 7;
        }

        [Fact]
        public void PropertyHandler_ExposesPropertyDrawersFieldAndCacheForCustomDrawerNesting()
        {
            var handlerType = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.PropertyHandler");
            var cacheType = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.PropertyHandlerCache");
            var sauType = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.ScriptAttributeUtility");
            Assert.NotNull(handlerType);
            Assert.NotNull(cacheType);
            Assert.NotNull(sauType);

            var drawersField = handlerType.GetField("m_PropertyDrawers", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(drawersField);
            Assert.Equal(typeof(List<UnityEditor.PropertyDrawer>), drawersField.FieldType);

            var holder = ScriptableObject.CreateInstance<PropertyHandlerProbeHolder>();
            try
            {
                var so = new UnityEditor.SerializedObject(holder);
                var prop = so.FindProperty("value");
                Assert.NotNull(prop);

                var drawer = new CountingNestedPropertyDrawer();
                var handler = new UnityEditor.PropertyHandler();
                Assert.True(handler.empty);
                drawersField.SetValue(handler, new List<UnityEditor.PropertyDrawer> { drawer });
                Assert.True(handler.hasPropertyDrawer);
                Assert.False(handler.empty);
                Assert.Same(drawer, handler.propertyDrawer);

                var cache = UnityEditor.ScriptAttributeUtility.propertyHandlerCache;
                Assert.NotNull(cache);
                cache.SetHandler(prop, handler);
                Assert.Same(handler, cache.GetHandler(prop));
                Assert.Same(handler, UnityEditor.ScriptAttributeUtility.GetHandler(prop));

                float h = UnityEditor.EditorGUI.GetPropertyHeight(prop, new GUIContent("Value"), includeChildren: false);
                Assert.Equal(1, drawer.GetHeightCalls);
                Assert.Equal(UnityEditor.EditorGUIUtility.singleLineHeight + 12f, h);

                var prevEvent = Event.current;
                try
                {
                    Event.current = new Event { type = EventType.Repaint };
                    UnityEditor.EditorGUI.PropertyField(new Rect(0, 0, 200, h), prop, new GUIContent("Value"), includeChildren: false);
                    Assert.Equal(1, drawer.OnGuiCalls);
                }
                finally
                {
                    Event.current = prevEvent;
                }

                UnityEditor.ScriptAttributeUtility.ClearGlobalCache();
                Assert.Null(UnityEditor.ScriptAttributeUtility.propertyHandlerCache.GetHandler(prop));

                // Control: synchronizing nesting with DrawerNesting prevents re-entry even when
                // an outer DrawerNesting scope enters before a PropertyHandler is cached.
                var drawer2 = new CountingNestedPropertyDrawer();
                var handler2 = new UnityEditor.PropertyHandler();
                drawersField.SetValue(handler2, new List<UnityEditor.PropertyDrawer> { drawer2 });
                UnityEditor.ScriptAttributeUtility.propertyHandlerCache.SetHandler(prop, handler2);
                using (UnityEditor.DrawerNesting.Enter(prop, 0))
                {
                    var prevEvt = Event.current;
                    try
                    {
                        Event.current = new Event { type = EventType.Repaint };
                        UnityEditor.EditorGUI.PropertyField(new Rect(0, 0, 200, 18), prop, new GUIContent("Value"), includeChildren: false);
                        Assert.Equal(0, drawer2.OnGuiCalls);
                        Assert.Equal(UnityEditor.EditorGUIUtility.singleLineHeight,
                            UnityEditor.EditorGUI.GetPropertyHeight(prop, new GUIContent("Value"), includeChildren: false));
                        Assert.Equal(0, drawer2.GetHeightCalls);
                    }
                    finally
                    {
                        Event.current = prevEvt;
                    }
                }
            }
            finally
            {
                UnityEditor.ScriptAttributeUtility.ClearGlobalCache();
                Object.DestroyImmediate(holder);
            }
        }

        [Fact]
        public void CultureInfoGetCultures_ExcludesCustomPlaceholderLcids_AndSupportsRegionInfoByLcid()
        {
            const string probeSource = @"
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

public static class CultureProbe
{
    public static int CountSpecificWithRegionInfo(CultureTypes types)
    {
        var list = CultureInfo.GetCultures(types);
        int count = 0;
        foreach (var c in list)
        {
            if (Equals(c, CultureInfo.InvariantCulture) || c.IsNeutralCulture)
                continue;
            var region = new RegionInfo(c.LCID);
            if (!string.IsNullOrEmpty(region.ISOCurrencySymbol))
                count++;
        }
        return count;
    }

    public static bool HasCustomPlaceholderLcid(CultureTypes types)
    {
        return CultureInfo.GetCultures(types).Any(c => c.LCID == 0x1000 || c.LCID == 0x0C00 || c.LCID == 0x1400);
    }

    public static bool ViaDelegateHasCustomPlaceholderLcid(CultureTypes types)
    {
        Func<CultureTypes, CultureInfo[]> getter = CultureInfo.GetCultures;
        return getter(types).Any(c => c.LCID == 0x1000 || c.LCID == 0x0C00 || c.LCID == 0x1400);
    }

    public static bool ContainsName(CultureTypes types, string name)
    {
        return CultureInfo.GetCultures(types).Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public static RegionInfo DirectRegionInfo(int lcid) => new RegionInfo(lcid);
}
";
            byte[] raw = Compile(probeSource);

            // Control without FrameworkShims.Redirect: under CoreCLR ICU (non-invariant),
            // raw CultureInfo.GetCultures(SpecificCultures) includes LCID 0x1000 entries and
            // new RegionInfo(c.LCID) throws ArgumentException.
            bool hostHasCustomIcuCultures = System.Globalization.CultureInfo
                .GetCultures(System.Globalization.CultureTypes.SpecificCultures)
                .Any(c => c.LCID == 0x1000);
            Assert.True(hostHasCustomIcuCultures, "Expected non-invariant CoreCLR ICU host to expose LCID 4096 cultures");

            CollectibleContexts.Use("CultureProbeRaw", context =>
            {
                var loaded = context.LoadFromStream(new MemoryStream(raw));
                var t = loaded.GetType("CultureProbe");
                Assert.True((bool)t.GetMethod("HasCustomPlaceholderLcid").Invoke(null, new object[] { System.Globalization.CultureTypes.SpecificCultures }));
                var tie = Assert.Throws<TargetInvocationException>(() =>
                    t.GetMethod("CountSpecificWithRegionInfo").Invoke(null, new object[] { System.Globalization.CultureTypes.AllCultures }));
                Assert.IsType<ArgumentException>(tie.InnerException);
            });

            // Both Editor/Desktop (Redirect) and Mobile/Standalone (RedirectForPlayer) must redirect
            // CultureInfo.GetCultures (direct call and ldftn delegate) cleanly.
            foreach (var (label, image) in new[]
            {
                ("EditorRedirect", FrameworkShims.Redirect(raw)),
                ("PlayerRedirect", FrameworkShims.RedirectForPlayer(raw)),
            })
            {
                Assert.NotSame(raw, image);
                CollectibleContexts.Use("CultureProbe_" + label, context =>
                {
                    var loaded = context.LoadFromStream(new MemoryStream(image));
                    var t = loaded.GetType("CultureProbe");

                    foreach (var ct in new[]
                    {
                        System.Globalization.CultureTypes.AllCultures,
                        System.Globalization.CultureTypes.SpecificCultures,
                        System.Globalization.CultureTypes.NeutralCultures,
                    })
                    {
                        Assert.False((bool)t.GetMethod("HasCustomPlaceholderLcid").Invoke(null, new object[] { ct }));
                        Assert.False((bool)t.GetMethod("ViaDelegateHasCustomPlaceholderLcid").Invoke(null, new object[] { ct }));
                    }

                    int allCount = (int)t.GetMethod("CountSpecificWithRegionInfo").Invoke(null, new object[] { System.Globalization.CultureTypes.AllCultures });
                    int specCount = (int)t.GetMethod("CountSpecificWithRegionInfo").Invoke(null, new object[] { System.Globalization.CultureTypes.SpecificCultures });
                    Assert.True(allCount > 100, $"Expected >100 specific cultures with valid RegionInfo, got {allCount}");
                    Assert.Equal(allCount, specCount);

                    Assert.True((bool)t.GetMethod("ContainsName").Invoke(null, new object[] { System.Globalization.CultureTypes.SpecificCultures, "en-US" }));
                    Assert.True((bool)t.GetMethod("ContainsName").Invoke(null, new object[] { System.Globalization.CultureTypes.SpecificCultures, "en-IE" }));
                    Assert.True((bool)t.GetMethod("ContainsName").Invoke(null, new object[] { System.Globalization.CultureTypes.AllCultures, "" }));

                    // Direct new RegionInfo(lcid) still throws for invalid/neutral/custom LCIDs.
                    foreach (int badLcid in new[] { -1, 0, 9, 127, 4096 })
                    {
                        var tie = Assert.Throws<TargetInvocationException>(() =>
                            t.GetMethod("DirectRegionInfo").Invoke(null, new object[] { badLcid }));
                        Assert.IsAssignableFrom<ArgumentException>(tie.InnerException);
                    }
                    var us = (System.Globalization.RegionInfo)t.GetMethod("DirectRegionInfo").Invoke(null, new object[] { 1033 });
                    Assert.Equal("USD", us.ISOCurrencySymbol);
                });
            }

            // Invalid CultureTypes argument still throws ArgumentOutOfRangeException.
            Assert.Throws<ArgumentOutOfRangeException>(() => Unbound.MonoCultureInfo.GetCultures((System.Globalization.CultureTypes)(-1)));
        }
    }
}
