using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using FieldAttributes = Mono.Cecil.FieldAttributes;
using FieldDefinition = Mono.Cecil.FieldDefinition;
using FieldReference = Mono.Cecil.FieldReference;
using GenericParameter = Mono.Cecil.GenericParameter;
using GenericParameterAttributes = Mono.Cecil.GenericParameterAttributes;
using GenericParameterConstraint = Mono.Cecil.GenericParameterConstraint;
using InterfaceImplementation = Mono.Cecil.InterfaceImplementation;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using MethodBody = Mono.Cecil.Cil.MethodBody;
using MethodDefinition = Mono.Cecil.MethodDefinition;
using MethodImplAttributes = Mono.Cecil.MethodImplAttributes;
using MethodReference = Mono.Cecil.MethodReference;
using ModuleDefinition = Mono.Cecil.ModuleDefinition;
using ParameterDefinition = Mono.Cecil.ParameterDefinition;
using TypeAttributes = Mono.Cecil.TypeAttributes;
using TypeDefinition = Mono.Cecil.TypeDefinition;
using TypeReference = Mono.Cecil.TypeReference;
using TypeSpecification = Mono.Cecil.TypeSpecification;

namespace Unbound.Host;

/// <summary>
/// Breaks unbounded generic type-dictionary recursion cycles under .NET NativeAOT (<c>ilc</c>).
///
/// When a generic type <c>G&lt;T&gt;</c> contains a method whose body references an expanding
/// instantiation of a type on a cycle back to <c>G&lt;T&gt;</c> (for example
/// <c>Promise&lt;T&gt;.All</c> constructing <c>Promise&lt;IEnumerable&lt;T&gt;&gt;</c>, or a
/// mutual cycle <c>A&lt;T&gt; -&gt; B&lt;Wrapper&lt;T&gt;&gt; -&gt; A&lt;U&gt;</c>), NativeAOT's
/// runtime <c>TypeBuilder</c> eagerly materializes <c>G&lt;T&gt;</c>'s generic dictionary and
/// can recurse infinitely in <c>NoMetadataType.IsCanonicalSubtype</c> when <c>G&lt;SomeType&gt;</c>
/// is constructed dynamically (e.g. via reflection or a generic virtual method).
///
/// Moving each cycle-closing method's body into a generic virtual method on an internal
/// non-generic interface (<c>&lt;Unbound&gt;GenericCycleTrampoline</c>) implemented by a sealed
/// singleton class and replacing the original body with a <c>callvirt</c> forwarding stub turns
/// the eager type-dictionary dependency into a lazy generic-virtual-method dispatch cell,
/// eliminating both <c>IL3054</c> generic recursion and runtime infinite recursion while keeping
/// full AOT compatibility and identical runtime semantics.
/// </summary>
static class GenericRecursionCycleBreaker
{
    internal const string TrampolineInterfaceName = "<Unbound>GenericCycleTrampoline";
    internal const string TrampolineImplName = "<Unbound>GenericCycleTrampolineImpl";
    const string InstanceFieldName = "Instance";

    sealed class TypeEdge
    {
        public readonly TypeDefinition Target;
        public readonly bool IsExpanding;
        public readonly MethodDefinition? Method; // null => type-level edge (field/base/interface/.ctor)

        public TypeEdge(TypeDefinition target, bool isExpanding, MethodDefinition? method)
        {
            Target = target;
            IsExpanding = isExpanding;
            Method = method;
        }
    }

    internal static byte[] Repair(byte[] image)
    {
        if (!HasGenericTypes(image))
            return image;

        using var input = new MemoryStream(image);
        using var assembly = AccessChecks.Read(input);
        var module = assembly.MainModule;

        var genericTypes = new List<TypeDefinition>();
        var genericTypeSet = new HashSet<TypeDefinition>();
        CollectGenericTypes(module.Types, genericTypes, genericTypeSet);
        if (genericTypes.Count == 0)
            return image;

        // Build intra-module generic dependency graph. Because .NET assembly references form a DAG,
        // every generic type recursion cycle lives entirely within a single module.
        var edgesByType = new Dictionary<TypeDefinition, List<TypeEdge>>(genericTypes.Count);
        foreach (var td in genericTypes)
            edgesByType[td] = CollectTypeEdges(td, module, genericTypeSet);

        // Identify methods whose outgoing edges close an expanding generic cycle:
        // 1. Direct or mutual expanding edge A --(M, expanding)--> B where B can reach A (0+ hops).
        // 2. Non-expanding edge A --(M)--> B where B can reach A through a type-level (non-method)
        //    expanding edge (e.g. a compiler-generated closure class whose field holds G<Wrap<T>>).
        var candidates = new List<MethodDefinition>();
        var candidateSet = new HashSet<MethodDefinition>();
        var reachableCache = new Dictionary<TypeDefinition, HashSet<TypeDefinition>>();
        var typeLevelExpandingReachCache = new Dictionary<TypeDefinition, HashSet<TypeDefinition>>();

        foreach (var owner in genericTypes)
        {
            var edges = edgesByType[owner];
            foreach (var edge in edges)
            {
                if (edge.Method == null || candidateSet.Contains(edge.Method))
                    continue;

                bool closesCycle = false;
                if (edge.IsExpanding)
                {
                    var reachable = GetReachable(edge.Target, edgesByType, reachableCache);
                    closesCycle = reachable.Contains(owner);
                }
                else
                {
                    var typeLevelExpanded = GetTypeLevelExpandedReachable(edge.Target, edgesByType, typeLevelExpandingReachCache);
                    closesCycle = typeLevelExpanded.Contains(owner);
                }

                if (closesCycle && IsSafeToRelocate(edge.Method, module))
                {
                    candidateSet.Add(edge.Method);
                    candidates.Add(edge.Method);
                }
            }
        }

        if (candidates.Count == 0)
            return image;

        var (trampolineInterface, trampolineImpl, instanceField) = EnsureTrampolineTypes(module);
        int methodIndex = trampolineInterface.Methods.Count;
        var relocatedImplMethods = new List<MethodDefinition>(candidates.Count);
        var affectedOwnerTypes = new HashSet<TypeDefinition>();

        foreach (var origMethod in candidates)
        {
            for (var t = origMethod.DeclaringType; t != null; t = t.DeclaringType)
                affectedOwnerTypes.Add(t);

            var implMethod = RelocateMethodToTrampoline(
                origMethod,
                module,
                trampolineInterface,
                trampolineImpl,
                instanceField,
                methodIndex++);
            relocatedImplMethods.Add(implMethod);
        }

        // NativeAOT's `ILCompiler.Dataflow.CompilerGeneratedState.TypeCache` scans every
        // compiler-generated nested type (`<>c__DisplayClass...`, `<...>d__...`) of a type and
        // expects its constructing `newobj` to still live in a method of that enclosing type.
        // When a relocated method was the sole constructor of such nested closure/state-machine
        // types, strip `[CompilerGenerated]` and rename them out of the `<...>` pattern so
        // `ilc` treats them as ordinary helper types rather than orphaned compiler state.
        DemarkOrphanedCompilerGeneratedClosures(module, affectedOwnerTypes, candidateSet, relocatedImplMethods);

        using var output = new MemoryStream();
        AccessChecks.Write(assembly, output);
        return output.ToArray();
    }

    static bool HasGenericTypes(byte[] image)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            if (!pe.HasMetadata)
                return false;
            var reader = pe.GetMetadataReader();
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var td = reader.GetTypeDefinition(typeHandle);
                if (td.GetGenericParameters().Count > 0)
                    return true;
            }
        }
        catch (BadImageFormatException) { }
        return false;
    }

    static void CollectGenericTypes(
        IEnumerable<TypeDefinition> types,
        List<TypeDefinition> list,
        HashSet<TypeDefinition> set)
    {
        foreach (var type in types)
        {
            if (IsTrampolineType(type))
                continue;
            if (type.HasGenericParameters)
            {
                list.Add(type);
                set.Add(type);
            }
            if (type.HasNestedTypes)
                CollectGenericTypes(type.NestedTypes, list, set);
        }
    }

    static bool IsTrampolineType(TypeDefinition type) =>
        string.IsNullOrEmpty(type.Namespace)
        && (type.Name == TrampolineInterfaceName || type.Name == TrampolineImplName);

    static List<TypeEdge> CollectTypeEdges(
        TypeDefinition owner,
        ModuleDefinition module,
        HashSet<TypeDefinition> genericTypeSet)
    {
        var edges = new List<TypeEdge>();
        var seenTypeLevel = new HashSet<(TypeDefinition, bool)>();

        void RecordTypeLevel(TypeReference? tr) =>
            ScanTypeReferenceForEdges(tr, owner, module, genericTypeSet, null, edges, seenTypeLevel);

        RecordTypeLevel(owner.BaseType);
        if (owner.HasInterfaces)
        {
            foreach (var iface in owner.Interfaces)
                RecordTypeLevel(iface.InterfaceType);
        }
        if (owner.HasFields)
        {
            foreach (var field in owner.Fields)
                RecordTypeLevel(field.FieldType);
        }

        if (owner.HasMethods)
        {
            foreach (var method in owner.Methods)
            {
                if (!method.HasBody)
                    continue;

                // Constructors cannot be relocated; treat their edges as type-level.
                MethodDefinition? edgeMethod = method.IsConstructor ? null : method;
                var seenForMethod = edgeMethod == null ? seenTypeLevel : new HashSet<(TypeDefinition, bool)>();

                var body = method.Body;
                if (body.HasVariables)
                {
                    foreach (var v in body.Variables)
                        ScanTypeReferenceForEdges(v.VariableType, owner, module, genericTypeSet, edgeMethod, edges, seenForMethod);
                }
                if (body.HasExceptionHandlers)
                {
                    foreach (var eh in body.ExceptionHandlers)
                        ScanTypeReferenceForEdges(eh.CatchType, owner, module, genericTypeSet, edgeMethod, edges, seenForMethod);
                }
                foreach (var instr in body.Instructions)
                {
                    switch (instr.Operand)
                    {
                        case TypeReference tr:
                            ScanTypeReferenceForEdges(tr, owner, module, genericTypeSet, edgeMethod, edges, seenForMethod);
                            break;
                        case MethodReference mr:
                            ScanMethodReferenceForEdges(mr, owner, module, genericTypeSet, edgeMethod, edges, seenForMethod);
                            break;
                        case FieldReference fr:
                            ScanTypeReferenceForEdges(fr.DeclaringType, owner, module, genericTypeSet, edgeMethod, edges, seenForMethod);
                            break;
                        case CallSite cs:
                            ScanTypeReferenceForEdges(cs.ReturnType, owner, module, genericTypeSet, edgeMethod, edges, seenForMethod);
                            if (cs.HasParameters)
                            {
                                foreach (var p in cs.Parameters)
                                    ScanTypeReferenceForEdges(p.ParameterType, owner, module, genericTypeSet, edgeMethod, edges, seenForMethod);
                            }
                            break;
                    }
                }
            }
        }

        return edges;
    }

    static void ScanMethodReferenceForEdges(
        MethodReference mr,
        TypeDefinition owner,
        ModuleDefinition module,
        HashSet<TypeDefinition> genericTypeSet,
        MethodDefinition? edgeMethod,
        List<TypeEdge> edges,
        HashSet<(TypeDefinition, bool)> seen)
    {
        if (mr is GenericInstanceMethod gim)
        {
            foreach (var ga in gim.GenericArguments)
                ScanTypeReferenceForEdges(ga, owner, module, genericTypeSet, edgeMethod, edges, seen);
            ScanTypeReferenceForEdges(gim.ElementMethod.DeclaringType, owner, module, genericTypeSet, edgeMethod, edges, seen);
            return;
        }
        ScanTypeReferenceForEdges(mr.DeclaringType, owner, module, genericTypeSet, edgeMethod, edges, seen);
    }

    static void ScanTypeReferenceForEdges(
        TypeReference? tr,
        TypeDefinition owner,
        ModuleDefinition module,
        HashSet<TypeDefinition> genericTypeSet,
        MethodDefinition? edgeMethod,
        List<TypeEdge> edges,
        HashSet<(TypeDefinition, bool)> seen)
    {
        if (tr == null)
            return;

        switch (tr)
        {
            case GenericInstanceType git:
            {
                if (ResolveLocalGenericType(git.ElementType, module, genericTypeSet) is { } target)
                {
                    bool hasOwnerTypeParam = false;
                    bool isExpanding = false;
                    foreach (var arg in git.GenericArguments)
                    {
                        if (arg is GenericParameter gp)
                        {
                            if (gp.Type == GenericParameterType.Type)
                                hasOwnerTypeParam = true;
                        }
                        else if (ContainsOwnerTypeGenericParam(arg))
                        {
                            hasOwnerTypeParam = true;
                            isExpanding = true;
                        }
                    }

                    if (hasOwnerTypeParam && seen.Add((target, isExpanding)))
                        edges.Add(new TypeEdge(target, isExpanding, edgeMethod));
                }

                foreach (var arg in git.GenericArguments)
                    ScanTypeReferenceForEdges(arg, owner, module, genericTypeSet, edgeMethod, edges, seen);
                break;
            }
            case TypeSpecification spec:
                ScanTypeReferenceForEdges(spec.ElementType, owner, module, genericTypeSet, edgeMethod, edges, seen);
                if (spec is FunctionPointerType fpt)
                {
                    ScanTypeReferenceForEdges(fpt.ReturnType, owner, module, genericTypeSet, edgeMethod, edges, seen);
                    if (fpt.HasParameters)
                    {
                        foreach (var p in fpt.Parameters)
                            ScanTypeReferenceForEdges(p.ParameterType, owner, module, genericTypeSet, edgeMethod, edges, seen);
                    }
                }
                break;
        }
    }

    static bool ContainsOwnerTypeGenericParam(TypeReference? tr)
    {
        if (tr == null)
            return false;
        switch (tr)
        {
            case GenericParameter gp:
                return gp.Type == GenericParameterType.Type;
            case GenericInstanceType git:
                foreach (var arg in git.GenericArguments)
                    if (ContainsOwnerTypeGenericParam(arg))
                        return true;
                return false;
            case FunctionPointerType fpt:
                if (ContainsOwnerTypeGenericParam(fpt.ReturnType))
                    return true;
                if (fpt.HasParameters)
                {
                    foreach (var p in fpt.Parameters)
                        if (ContainsOwnerTypeGenericParam(p.ParameterType))
                            return true;
                }
                return false;
            case TypeSpecification spec:
                return ContainsOwnerTypeGenericParam(spec.ElementType);
            default:
                return false;
        }
    }

    static TypeDefinition? ResolveLocalGenericType(
        TypeReference? tr,
        ModuleDefinition module,
        HashSet<TypeDefinition> genericTypeSet)
    {
        if (tr == null)
            return null;
        if (tr is TypeDefinition td)
            return genericTypeSet.Contains(td) ? td : null;
        if (!ReferenceEquals(tr.Scope, module))
            return null;
        var resolved = tr.Resolve();
        return resolved != null && genericTypeSet.Contains(resolved) ? resolved : null;
    }

    static HashSet<TypeDefinition> GetReachable(
        TypeDefinition start,
        Dictionary<TypeDefinition, List<TypeEdge>> edgesByType,
        Dictionary<TypeDefinition, HashSet<TypeDefinition>> cache)
    {
        if (cache.TryGetValue(start, out var cached))
            return cached;

        var visited = new HashSet<TypeDefinition> { start };
        var stack = new Stack<TypeDefinition>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (!edgesByType.TryGetValue(cur, out var list))
                continue;
            foreach (var e in list)
            {
                if (visited.Add(e.Target))
                    stack.Push(e.Target);
            }
        }
        cache[start] = visited;
        return visited;
    }

    /// <summary>
    /// Computes all generic types reachable from <paramref name="start"/> via type-level edges
    /// (fields, base types, interfaces, constructors) where at least one edge along the path is
    /// expanding. This catches closure/helper types whose field holds <c>G&lt;Wrapper&lt;T&gt;&gt;</c>.
    /// </summary>
    static HashSet<TypeDefinition> GetTypeLevelExpandedReachable(
        TypeDefinition start,
        Dictionary<TypeDefinition, List<TypeEdge>> edgesByType,
        Dictionary<TypeDefinition, HashSet<TypeDefinition>> cache)
    {
        if (cache.TryGetValue(start, out var cached))
            return cached;

        var reachedPlain = new HashSet<TypeDefinition> { start };
        var reachedExpanded = new HashSet<TypeDefinition>();
        var queue = new Queue<(TypeDefinition Node, bool Expanded)>();
        queue.Enqueue((start, false));

        while (queue.Count > 0)
        {
            var (cur, expanded) = queue.Dequeue();
            if (!edgesByType.TryGetValue(cur, out var list))
                continue;
            foreach (var e in list)
            {
                if (e.Method != null)
                    continue;
                bool nextExpanded = expanded || e.IsExpanding;
                if (nextExpanded)
                {
                    if (reachedExpanded.Add(e.Target))
                        queue.Enqueue((e.Target, true));
                }
                else
                {
                    if (reachedPlain.Add(e.Target))
                        queue.Enqueue((e.Target, false));
                }
            }
        }

        cache[start] = reachedExpanded;
        return reachedExpanded;
    }

    static bool IsSafeToRelocate(MethodDefinition method, ModuleDefinition module)
    {
        if (method.IsConstructor || method.IsAbstract || !method.HasBody
            || method.IsPInvokeImpl || method.IsRuntime
            || method.CallingConvention == MethodCallingConvention.VarArg)
        {
            return false;
        }

        var declaringType = method.DeclaringType;
        if (declaringType == null || !declaringType.HasGenericParameters)
            return false;

        if (method.HasThis && IsByRefLike(declaringType))
            return false;

        if (ContainsUnsupportedSignatureType(method.ReturnType)
            || !IsTypeAccessibleOrLocal(method.ReturnType, module))
        {
            return false;
        }
        foreach (var p in method.Parameters)
        {
            if (ContainsUnsupportedSignatureType(p.ParameterType)
                || !IsTypeAccessibleOrLocal(p.ParameterType, module))
            {
                return false;
            }
        }
        foreach (var gp in declaringType.GenericParameters)
        {
            if (!gp.HasConstraints) continue;
            foreach (var c in gp.Constraints)
                if (!IsTypeAccessibleOrLocal(c.ConstraintType, module))
                    return false;
        }
        foreach (var gp in method.GenericParameters)
        {
            if (!gp.HasConstraints) continue;
            foreach (var c in gp.Constraints)
                if (!IsTypeAccessibleOrLocal(c.ConstraintType, module))
                    return false;
        }

        // Check body for constructs that cannot be relocated cleanly into a sibling top-level class:
        // - `jmp` instruction (must match exact caller/callee signature and target)
        // - writes to `initonly` fields
        // - non-virtual `call` to a virtual method on a base type (`base.VirtualMethod()`)
        // - references to inaccessible external (`protected` / `private`) types, fields, or methods
        var body = method.Body;
        if (body.HasVariables)
        {
            foreach (var v in body.Variables)
                if (!IsTypeAccessibleOrLocal(v.VariableType, module))
                    return false;
        }
        if (body.HasExceptionHandlers)
        {
            foreach (var eh in body.ExceptionHandlers)
                if (eh.CatchType != null && !IsTypeAccessibleOrLocal(eh.CatchType, module))
                    return false;
        }

        foreach (var instr in body.Instructions)
        {
            var code = instr.OpCode.Code;
            if (code == Code.Jmp)
                return false;

            switch (instr.Operand)
            {
                case TypeReference tr:
                    if (!IsTypeAccessibleOrLocal(tr, module))
                        return false;
                    break;
                case FieldReference fr:
                {
                    if (!IsTypeAccessibleOrLocal(fr.DeclaringType, module))
                        return false;
                    var resolvedField = TryResolveField(fr);
                    if (resolvedField == null)
                        return false;
                    if (!IsTypeAccessibleOrLocal(fr.FieldType, module))
                        return false;
                    if (resolvedField.IsInitOnly
                        && (code == Code.Stfld || code == Code.Stsfld || code == Code.Ldflda || code == Code.Ldsflda))
                    {
                        return false;
                    }
                    if (!ReferenceEquals(resolvedField.Module, module) && !IsExternalMemberAccessible(resolvedField))
                        return false;
                    break;
                }
                case MethodReference mr:
                {
                    if (!IsMethodReferenceAccessibleOrLocal(mr, module))
                        return false;
                    var resolvedMethod = TryResolveMethod(mr);
                    if (resolvedMethod == null)
                        return false;
                    if (code == Code.Call && resolvedMethod.HasThis && resolvedMethod.IsVirtual
                        && !resolvedMethod.DeclaringType.IsValueType
                        && !ReferenceEquals(resolvedMethod.DeclaringType, declaringType))
                    {
                        // Non-virtual call to a virtual base method (`base.Foo()`).
                        return false;
                    }
                    if (ReferenceEquals(resolvedMethod.Module, module))
                    {
                        // Do not widen a local `protected virtual` or `private protected virtual`
                        // method because same-assembly overrides would retain narrower visibility.
                        if (resolvedMethod.IsVirtual && (resolvedMethod.IsFamily || resolvedMethod.IsFamilyAndAssembly))
                            return false;
                    }
                    else if (!IsExternalMemberAccessible(resolvedMethod))
                    {
                        return false;
                    }
                    break;
                }
                case CallSite cs:
                    if (!IsTypeAccessibleOrLocal(cs.ReturnType, module))
                        return false;
                    foreach (var p in cs.Parameters)
                        if (!IsTypeAccessibleOrLocal(p.ParameterType, module))
                            return false;
                    break;
            }
        }

        return true;
    }

    static bool IsByRefLike(TypeDefinition td)
    {
        if (!td.IsValueType || !td.HasCustomAttributes)
            return false;
        foreach (var attr in td.CustomAttributes)
        {
            if (attr.AttributeType.FullName == "System.Runtime.CompilerServices.IsByRefLikeAttribute")
                return true;
        }
        return false;
    }

    static bool ContainsUnsupportedSignatureType(TypeReference? tr)
    {
        if (tr == null)
            return false;
        if (tr is PointerType || tr is FunctionPointerType)
            return true;
        if (tr.FullName == "System.TypedReference")
            return true;
        if (tr is GenericInstanceType git)
        {
            foreach (var ga in git.GenericArguments)
                if (ContainsUnsupportedSignatureType(ga))
                    return true;
            return ContainsUnsupportedSignatureType(git.ElementType);
        }
        if (tr is TypeSpecification spec)
            return ContainsUnsupportedSignatureType(spec.ElementType);
        return false;
    }

    static bool IsMethodReferenceAccessibleOrLocal(MethodReference mr, ModuleDefinition module)
    {
        if (mr is GenericInstanceMethod gim)
        {
            foreach (var ga in gim.GenericArguments)
                if (!IsTypeAccessibleOrLocal(ga, module))
                    return false;
            return IsMethodReferenceAccessibleOrLocal(gim.ElementMethod, module);
        }
        if (!IsTypeAccessibleOrLocal(mr.DeclaringType, module))
            return false;
        if (!IsTypeAccessibleOrLocal(mr.ReturnType, module))
            return false;
        if (mr.HasParameters)
        {
            foreach (var p in mr.Parameters)
                if (!IsTypeAccessibleOrLocal(p.ParameterType, module))
                    return false;
        }
        return true;
    }

    static bool IsTypeAccessibleOrLocal(TypeReference? tr, ModuleDefinition module)
    {
        if (tr == null)
            return true;
        if (tr is GenericParameter)
            return true;
        if (tr is GenericInstanceType git)
        {
            foreach (var ga in git.GenericArguments)
                if (!IsTypeAccessibleOrLocal(ga, module))
                    return false;
            return IsTypeAccessibleOrLocal(git.ElementType, module);
        }
        if (tr is IModifierType mod)
        {
            return IsTypeAccessibleOrLocal(mod.ModifierType, module)
                && IsTypeAccessibleOrLocal(mod.ElementType, module);
        }
        if (tr is FunctionPointerType fpt)
        {
            if (!IsTypeAccessibleOrLocal(fpt.ReturnType, module))
                return false;
            foreach (var p in fpt.Parameters)
                if (!IsTypeAccessibleOrLocal(p.ParameterType, module))
                    return false;
            return true;
        }
        if (tr is TypeSpecification spec)
            return IsTypeAccessibleOrLocal(spec.ElementType, module);

        if (ReferenceEquals(tr.Scope, module))
            return true;

        var resolved = TryResolveType(tr);
        if (resolved == null)
            return false;
        if (ReferenceEquals(resolved.Module, module))
            return true;

        for (var cur = resolved; cur != null; cur = cur.DeclaringType)
        {
            if (cur.IsNested)
            {
                if (cur.IsNestedPrivate || cur.IsNestedFamily
                    || cur.IsNestedFamilyAndAssembly || cur.IsNestedFamilyOrAssembly)
                    return false;
            }
        }
        return true;
    }

    static bool IsExternalMemberAccessible(MethodDefinition md) =>
        !(md.IsPrivate || md.IsFamily || md.IsFamilyAndAssembly || md.IsFamilyOrAssembly);

    static bool IsExternalMemberAccessible(FieldDefinition fd) =>
        !(fd.IsPrivate || fd.IsFamily || fd.IsFamilyAndAssembly || fd.IsFamilyOrAssembly);

    static TypeDefinition? TryResolveType(TypeReference tr)
    {
        try { return tr.Resolve(); }
        catch { return null; }
    }

    static MethodDefinition? TryResolveMethod(MethodReference mr)
    {
        try { return mr.Resolve(); }
        catch { return null; }
    }

    static FieldDefinition? TryResolveField(FieldReference fr)
    {
        try { return fr.Resolve(); }
        catch { return null; }
    }

    static (TypeDefinition Interface, TypeDefinition Impl, FieldDefinition InstanceField) EnsureTrampolineTypes(
        ModuleDefinition module)
    {
        var iface = module.GetType(TrampolineInterfaceName);
        var impl = module.GetType(TrampolineImplName);
        if (iface != null && impl != null)
        {
            foreach (var f in impl.Fields)
            {
                if (f.Name == InstanceFieldName)
                    return (iface, impl, f);
            }
        }

        iface = new TypeDefinition(
            "",
            TrampolineInterfaceName,
            TypeAttributes.NotPublic | TypeAttributes.Interface | TypeAttributes.Abstract);
        module.Types.Add(iface);

        impl = new TypeDefinition(
            "",
            TrampolineImplName,
            TypeAttributes.NotPublic | TypeAttributes.Class | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            module.TypeSystem.Object);
        impl.Interfaces.Add(new InterfaceImplementation(iface));
        module.Types.Add(impl);

        var objectCtor = new MethodReference(".ctor", module.TypeSystem.Void, module.TypeSystem.Object)
        {
            HasThis = true,
        };

        var ctor = new MethodDefinition(
            ".ctor",
            MethodAttributes.Private | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            module.TypeSystem.Void);
        var ctorIl = ctor.Body.GetILProcessor();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, objectCtor);
        ctorIl.Emit(OpCodes.Ret);
        impl.Methods.Add(ctor);

        var instanceField = new FieldDefinition(
            InstanceFieldName,
            FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.InitOnly,
            iface);
        impl.Fields.Add(instanceField);

        var cctor = new MethodDefinition(
            ".cctor",
            MethodAttributes.Private | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName | MethodAttributes.Static,
            module.TypeSystem.Void);
        var cctorIl = cctor.Body.GetILProcessor();
        cctorIl.Emit(OpCodes.Newobj, ctor);
        cctorIl.Emit(OpCodes.Stsfld, instanceField);
        cctorIl.Emit(OpCodes.Ret);
        impl.Methods.Add(cctor);

        return (iface, impl, instanceField);
    }

    static MethodDefinition RelocateMethodToTrampoline(
        MethodDefinition origMethod,
        ModuleDefinition module,
        TypeDefinition trampolineInterface,
        TypeDefinition trampolineImpl,
        FieldDefinition instanceField,
        int methodIndex)
    {
        var declaringType = origMethod.DeclaringType;
        int typeGenCount = declaringType.GenericParameters.Count;
        int methodGenCount = origMethod.GenericParameters.Count;
        string trampolineName = $"M_{methodIndex}";

        // 1. Create interface method and implementation method with combined generic parameters:
        //    [declaringType.GenericParameters..., origMethod.GenericParameters...]
        var ifaceMethod = new MethodDefinition(
            trampolineName,
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Abstract | MethodAttributes.Virtual,
            module.TypeSystem.Void)
        {
            HasThis = true,
        };
        var implMethod = new MethodDefinition(
            trampolineName,
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Virtual | MethodAttributes.Final,
            module.TypeSystem.Void)
        {
            HasThis = true,
            ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed | MethodImplAttributes.NoInlining,
        };

        AddCombinedGenericParameters(ifaceMethod, declaringType, origMethod);
        AddCombinedGenericParameters(implMethod, declaringType, origMethod);
        PopulateGenericParameterConstraints(ifaceMethod, declaringType, origMethod, typeGenCount);
        PopulateGenericParameterConstraints(implMethod, declaringType, origMethod, typeGenCount);

        ifaceMethod.ReturnType = RemapType(origMethod.ReturnType, ifaceMethod, typeGenCount);
        implMethod.ReturnType = RemapType(origMethod.ReturnType, implMethod, typeGenCount);

        // Build parameters: if `origMethod` is an instance method, prepend `@this` (`G<!!0...>` or
        // `ref G<!!0...>` for value types) as parameter 0.
        if (origMethod.HasThis)
        {
            var ifaceThisType = BuildThisType(declaringType, ifaceMethod, typeGenCount);
            var implThisType = BuildThisType(declaringType, implMethod, typeGenCount);
            ifaceMethod.Parameters.Add(new ParameterDefinition("__this", ParameterAttributes.None, ifaceThisType));
            implMethod.Parameters.Add(new ParameterDefinition("__this", ParameterAttributes.None, implThisType));
        }

        foreach (var p in origMethod.Parameters)
        {
            var pAttrs = p.Attributes & (ParameterAttributes.In | ParameterAttributes.Out);
            ifaceMethod.Parameters.Add(new ParameterDefinition(p.Name, pAttrs, RemapType(p.ParameterType, ifaceMethod, typeGenCount)));
            implMethod.Parameters.Add(new ParameterDefinition(p.Name, pAttrs, RemapType(p.ParameterType, implMethod, typeGenCount)));
        }

        trampolineInterface.Methods.Add(ifaceMethod);
        trampolineImpl.Methods.Add(implMethod);

        // 2. Move origMethod's body into implMethod, remapping generic parameters, parameter
        //    operands (+1 for implMethod's `this`), and widening short branches.
        var origBody = origMethod.Body;
        var implBody = implMethod.Body;
        implBody.InitLocals = origBody.InitLocals;
        implBody.MaxStackSize = Math.Max(8, origBody.MaxStackSize);

        // Map original ParameterDefinition -> new implMethod ParameterDefinition.
        var paramMap = new Dictionary<ParameterDefinition, ParameterDefinition>();
        if (origMethod.HasThis)
        {
            paramMap[origBody.ThisParameter] = implMethod.Parameters[0];
            for (int i = 0; i < origMethod.Parameters.Count; i++)
                paramMap[origMethod.Parameters[i]] = implMethod.Parameters[i + 1];
        }
        else
        {
            for (int i = 0; i < origMethod.Parameters.Count; i++)
                paramMap[origMethod.Parameters[i]] = implMethod.Parameters[i];
        }

        // Move variables.
        var origVars = new List<VariableDefinition>(origBody.Variables);
        origBody.Variables.Clear();
        foreach (var v in origVars)
        {
            v.VariableType = RemapType(v.VariableType, implMethod, typeGenCount);
            implBody.Variables.Add(v);
        }

        // Move instructions (mutating in-place so branch targets and EH bounds remain valid).
        var origInstrs = new List<Instruction>(origBody.Instructions);
        origBody.Instructions.Clear();
        foreach (var instr in origInstrs)
        {
            RemapInstruction(instr, declaringType, implMethod, typeGenCount, paramMap);
            implBody.Instructions.Add(instr);
        }

        // Move exception handlers.
        var origEhs = new List<ExceptionHandler>(origBody.ExceptionHandlers);
        origBody.ExceptionHandlers.Clear();
        foreach (var eh in origEhs)
        {
            if (eh.CatchType != null)
                eh.CatchType = RemapType(eh.CatchType, implMethod, typeGenCount);
            implBody.ExceptionHandlers.Add(eh);
        }

        WidenShortBranches(implBody);

        // 3. Promote accessibility of any intra-module private/protected types, fields, and
        //    methods referenced by `implMethod` (signature, constraints, variables, EH, body).
        PromoteLocalAccessibility(implMethod, module);
        PromoteLocalAccessibility(ifaceMethod, module);

        // 4. Replace origMethod's body with a forwarding stub calling `instanceField.M_k<!0..., !!0...>(...)`.
        origMethod.ImplAttributes &= ~MethodImplAttributes.AggressiveInlining;
        origBody.InitLocals = false;
        origBody.MaxStackSize = Math.Max(8, (origMethod.HasThis ? 2 : 1) + origMethod.Parameters.Count);
        if (origMethod.DebugInformation != null)
        {
            origMethod.DebugInformation.SequencePoints.Clear();
            origMethod.DebugInformation.Scope = null;
        }
        if (origMethod.HasCustomDebugInformations)
            origMethod.CustomDebugInformations.Clear();

        var callTarget = new GenericInstanceMethod(ifaceMethod);
        for (int i = 0; i < typeGenCount; i++)
            callTarget.GenericArguments.Add(declaringType.GenericParameters[i]);
        for (int j = 0; j < methodGenCount; j++)
            callTarget.GenericArguments.Add(origMethod.GenericParameters[j]);

        var il = origBody.GetILProcessor();
        il.Emit(OpCodes.Ldsfld, instanceField);
        if (origMethod.HasThis)
            il.Emit(OpCodes.Ldarg_0);
        for (int i = 0; i < origMethod.Parameters.Count; i++)
        {
            int ilIndex = origMethod.HasThis ? i + 1 : i;
            EmitLdarg(il, ilIndex, origMethod.Parameters[i]);
        }
        il.Emit(OpCodes.Callvirt, callTarget);
        il.Emit(OpCodes.Ret);
        return implMethod;
    }

    static void DemarkOrphanedCompilerGeneratedClosures(
        ModuleDefinition module,
        HashSet<TypeDefinition> affectedOwnerTypes,
        HashSet<MethodDefinition> relocatedOrigMethods,
        List<MethodDefinition> relocatedImplMethods)
    {
        // Collect all nested compiler-generated types under affected enclosing types.
        var candidateClosures = new HashSet<TypeDefinition>();
        foreach (var owner in affectedOwnerTypes)
            CollectCompilerGeneratedNestedTypes(owner, candidateClosures);
        if (candidateClosures.Count == 0)
            return;

        // 1. Find closures transitively reachable from relocated trampoline bodies.
        var reachableFromRelocated = new HashSet<TypeDefinition>();
        var queue = new Queue<TypeDefinition>();
        foreach (var implMethod in relocatedImplMethods)
            CollectReferencedLocalTypesInMethod(implMethod, module, candidateClosures, reachableFromRelocated, queue);
        while (queue.Count > 0)
        {
            var closure = queue.Dequeue();
            CollectReferencedLocalTypesInType(closure, module, candidateClosures, relocatedOrigMethods, reachableFromRelocated, queue);
        }

        if (reachableFromRelocated.Count == 0)
            return;

        // 2. Find closures still reachable from ANY non-relocated member of their enclosing type
        //    (e.g. shared `<>c` cached-delegate classes or closures belonging to other methods).
        var stillUsedByOwner = new HashSet<TypeDefinition>();
        var ownerQueue = new Queue<TypeDefinition>();
        foreach (var owner in affectedOwnerTypes)
        {
            if (candidateClosures.Contains(owner))
                continue;
            CollectReferencedLocalTypesInType(owner, module, candidateClosures, relocatedOrigMethods, stillUsedByOwner, ownerQueue);
        }
        while (ownerQueue.Count > 0)
        {
            var closure = ownerQueue.Dequeue();
            CollectReferencedLocalTypesInType(closure, module, candidateClosures, relocatedOrigMethods, stillUsedByOwner, ownerQueue);
        }

        // 3. De-mark every closure exclusively owned by relocated methods.
        int closureIndex = 0;
        foreach (var cgType in reachableFromRelocated)
        {
            if (stillUsedByOwner.Contains(cgType))
                continue;

            string suffix = "";
            int tick = cgType.Name.IndexOf('`');
            if (tick >= 0)
                suffix = cgType.Name.Substring(tick);
            cgType.Name = $"__UnboundCycleClosure_{closureIndex++}{suffix}";

            if (cgType.HasCustomAttributes)
            {
                for (int i = cgType.CustomAttributes.Count - 1; i >= 0; i--)
                {
                    if (cgType.CustomAttributes[i].AttributeType.FullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute")
                        cgType.CustomAttributes.RemoveAt(i);
                }
            }
        }
    }

    static void CollectCompilerGeneratedNestedTypes(TypeDefinition owner, HashSet<TypeDefinition> closures)
    {
        if (!owner.HasNestedTypes)
            return;
        foreach (var nt in owner.NestedTypes)
        {
            if (IsCompilerGeneratedNestedType(nt))
                closures.Add(nt);
            CollectCompilerGeneratedNestedTypes(nt, closures);
        }
    }

    static bool IsCompilerGeneratedNestedType(TypeDefinition td)
    {
        if (!td.IsNested)
            return false;
        if (td.Name.IndexOf('<') >= 0)
            return true;
        if (td.HasCustomAttributes)
        {
            foreach (var attr in td.CustomAttributes)
            {
                if (attr.AttributeType.FullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute")
                    return true;
            }
        }
        return false;
    }

    static void CollectReferencedLocalTypesInType(
        TypeDefinition td,
        ModuleDefinition module,
        HashSet<TypeDefinition> targetSet,
        HashSet<MethodDefinition> skipMethods,
        HashSet<TypeDefinition> visited,
        Queue<TypeDefinition> queue)
    {
        if (td.HasFields)
        {
            foreach (var f in td.Fields)
                CollectReferencedLocalTypes(f.FieldType, module, targetSet, visited, queue);
        }
        if (td.HasMethods)
        {
            foreach (var m in td.Methods)
            {
                if (skipMethods.Contains(m))
                    continue;
                CollectReferencedLocalTypesInMethod(m, module, targetSet, visited, queue);
            }
        }
        if (td.HasNestedTypes)
        {
            foreach (var nt in td.NestedTypes)
            {
                if (targetSet.Contains(nt))
                    continue;
                CollectReferencedLocalTypesInType(nt, module, targetSet, skipMethods, visited, queue);
            }
        }
    }

    static void CollectReferencedLocalTypesInMethod(
        MethodDefinition m,
        ModuleDefinition module,
        HashSet<TypeDefinition> targetSet,
        HashSet<TypeDefinition> visited,
        Queue<TypeDefinition> queue)
    {
        CollectReferencedLocalTypes(m.ReturnType, module, targetSet, visited, queue);
        if (m.HasParameters)
        {
            foreach (var p in m.Parameters)
                CollectReferencedLocalTypes(p.ParameterType, module, targetSet, visited, queue);
        }
        if (!m.HasBody)
            return;
        var body = m.Body;
        if (body.HasVariables)
        {
            foreach (var v in body.Variables)
                CollectReferencedLocalTypes(v.VariableType, module, targetSet, visited, queue);
        }
        if (body.HasExceptionHandlers)
        {
            foreach (var eh in body.ExceptionHandlers)
                CollectReferencedLocalTypes(eh.CatchType, module, targetSet, visited, queue);
        }
        foreach (var instr in body.Instructions)
        {
            switch (instr.Operand)
            {
                case TypeReference tr:
                    CollectReferencedLocalTypes(tr, module, targetSet, visited, queue);
                    break;
                case MethodReference mr:
                    if (mr is GenericInstanceMethod gim)
                    {
                        foreach (var ga in gim.GenericArguments)
                            CollectReferencedLocalTypes(ga, module, targetSet, visited, queue);
                        CollectReferencedLocalTypes(gim.ElementMethod.DeclaringType, module, targetSet, visited, queue);
                    }
                    else
                    {
                        CollectReferencedLocalTypes(mr.DeclaringType, module, targetSet, visited, queue);
                    }
                    break;
                case FieldReference fr:
                    CollectReferencedLocalTypes(fr.DeclaringType, module, targetSet, visited, queue);
                    break;
                case CallSite cs:
                    CollectReferencedLocalTypes(cs.ReturnType, module, targetSet, visited, queue);
                    if (cs.HasParameters)
                    {
                        foreach (var p in cs.Parameters)
                            CollectReferencedLocalTypes(p.ParameterType, module, targetSet, visited, queue);
                    }
                    break;
            }
        }
    }

    static void CollectReferencedLocalTypes(
        TypeReference? tr,
        ModuleDefinition module,
        HashSet<TypeDefinition> targetSet,
        HashSet<TypeDefinition> visited,
        Queue<TypeDefinition> queue)
    {
        if (tr == null)
            return;
        switch (tr)
        {
            case GenericInstanceType git:
                CollectReferencedLocalTypes(git.ElementType, module, targetSet, visited, queue);
                foreach (var ga in git.GenericArguments)
                    CollectReferencedLocalTypes(ga, module, targetSet, visited, queue);
                break;
            case FunctionPointerType fpt:
                CollectReferencedLocalTypes(fpt.ReturnType, module, targetSet, visited, queue);
                if (fpt.HasParameters)
                {
                    foreach (var p in fpt.Parameters)
                        CollectReferencedLocalTypes(p.ParameterType, module, targetSet, visited, queue);
                }
                break;
            case TypeSpecification spec:
                CollectReferencedLocalTypes(spec.ElementType, module, targetSet, visited, queue);
                break;
            default:
                if (ReferenceEquals(tr.Scope, module) && TryResolveType(tr) is { } td
                    && targetSet.Contains(td) && visited.Add(td))
                {
                    queue.Enqueue(td);
                }
                break;
        }
    }

    static void AddCombinedGenericParameters(
        MethodDefinition targetMethod,
        TypeDefinition declaringType,
        MethodDefinition origMethod)
    {
        for (int i = 0; i < declaringType.GenericParameters.Count; i++)
        {
            var src = declaringType.GenericParameters[i];
            var gp = new GenericParameter($"T_{i}", targetMethod)
            {
                Attributes = src.Attributes & ~GenericParameterAttributes.VarianceMask,
            };
            targetMethod.GenericParameters.Add(gp);
        }
        for (int j = 0; j < origMethod.GenericParameters.Count; j++)
        {
            var src = origMethod.GenericParameters[j];
            var gp = new GenericParameter($"M_{j}", targetMethod)
            {
                Attributes = src.Attributes & ~GenericParameterAttributes.VarianceMask,
            };
            targetMethod.GenericParameters.Add(gp);
        }
    }

    static void PopulateGenericParameterConstraints(
        MethodDefinition targetMethod,
        TypeDefinition declaringType,
        MethodDefinition origMethod,
        int typeGenCount)
    {
        for (int i = 0; i < declaringType.GenericParameters.Count; i++)
        {
            var src = declaringType.GenericParameters[i];
            var dst = targetMethod.GenericParameters[i];
            if (!src.HasConstraints)
                continue;
            foreach (var c in src.Constraints)
                dst.Constraints.Add(new GenericParameterConstraint(RemapType(c.ConstraintType, targetMethod, typeGenCount)));
        }
        for (int j = 0; j < origMethod.GenericParameters.Count; j++)
        {
            var src = origMethod.GenericParameters[j];
            var dst = targetMethod.GenericParameters[typeGenCount + j];
            if (!src.HasConstraints)
                continue;
            foreach (var c in src.Constraints)
                dst.Constraints.Add(new GenericParameterConstraint(RemapType(c.ConstraintType, targetMethod, typeGenCount)));
        }
    }

    static TypeReference BuildThisType(
        TypeDefinition declaringType,
        MethodDefinition targetMethod,
        int typeGenCount)
    {
        var git = new GenericInstanceType(declaringType);
        for (int i = 0; i < typeGenCount; i++)
            git.GenericArguments.Add(targetMethod.GenericParameters[i]);
        return declaringType.IsValueType ? new ByReferenceType(git) : git;
    }

    static void RemapInstruction(
        Instruction instr,
        TypeDefinition declaringType,
        MethodDefinition implMethod,
        int typeGenCount,
        Dictionary<ParameterDefinition, ParameterDefinition> paramMap)
    {
        // Shift argument loads/stores by +1 because `implMethod` is an instance method whose arg 0
        // is `<Unbound>GenericCycleTrampolineImpl`'s `this`.
        switch (instr.OpCode.Code)
        {
            case Code.Ldarg_0:
                instr.OpCode = OpCodes.Ldarg_1;
                return;
            case Code.Ldarg_1:
                instr.OpCode = OpCodes.Ldarg_2;
                return;
            case Code.Ldarg_2:
                instr.OpCode = OpCodes.Ldarg_3;
                return;
            case Code.Ldarg_3:
                // Original arg 3 -> new arg 4 == implMethod.Parameters[3].
                instr.OpCode = OpCodes.Ldarg_S;
                instr.Operand = implMethod.Parameters[3];
                return;
            case Code.Ldarg_S:
            case Code.Ldarg:
            case Code.Starg_S:
            case Code.Starg:
            case Code.Ldarga_S:
            case Code.Ldarga:
                if (instr.Operand is ParameterDefinition origParam && paramMap.TryGetValue(origParam, out var newParam))
                {
                    instr.Operand = newParam;
                    int newIlIndex = newParam.Index + 1;
                    if (newIlIndex > byte.MaxValue)
                    {
                        instr.OpCode = instr.OpCode.Code switch
                        {
                            Code.Ldarg_S => OpCodes.Ldarg,
                            Code.Starg_S => OpCodes.Starg,
                            Code.Ldarga_S => OpCodes.Ldarga,
                            _ => instr.OpCode,
                        };
                    }
                }
                return;
        }

        switch (instr.Operand)
        {
            case TypeReference tr:
                instr.Operand = RemapType(tr, implMethod, typeGenCount);
                break;
            case MethodReference mr:
                instr.Operand = RemapMethodReference(mr, declaringType, implMethod, typeGenCount);
                break;
            case FieldReference fr:
                instr.Operand = RemapFieldReference(fr, declaringType, implMethod, typeGenCount);
                break;
            case CallSite cs:
                cs.ReturnType = RemapType(cs.ReturnType, implMethod, typeGenCount);
                foreach (var p in cs.Parameters)
                    p.ParameterType = RemapType(p.ParameterType, implMethod, typeGenCount);
                break;
        }
    }

    static TypeReference RemapType(
        TypeReference tr,
        MethodDefinition targetMethod,
        int typeGenCount)
    {
        switch (tr)
        {
            case GenericParameter gp:
                return gp.Type == GenericParameterType.Type
                    ? targetMethod.GenericParameters[gp.Position]
                    : targetMethod.GenericParameters[typeGenCount + gp.Position];

            case GenericInstanceType git:
            {
                var newElem = RemapType(git.ElementType, targetMethod, typeGenCount);
                bool changed = !ReferenceEquals(newElem, git.ElementType);
                var newArgs = new TypeReference[git.GenericArguments.Count];
                for (int i = 0; i < newArgs.Length; i++)
                {
                    var origArg = git.GenericArguments[i];
                    var remappedArg = RemapType(origArg, targetMethod, typeGenCount);
                    newArgs[i] = remappedArg;
                    if (!ReferenceEquals(remappedArg, origArg))
                        changed = true;
                }
                if (!changed)
                    return git;
                var copy = new GenericInstanceType(newElem);
                foreach (var a in newArgs)
                    copy.GenericArguments.Add(a);
                return copy;
            }

            case ArrayType at:
            {
                var newElem = RemapType(at.ElementType, targetMethod, typeGenCount);
                if (ReferenceEquals(newElem, at.ElementType))
                    return at;
                if (at.IsVector)
                    return new ArrayType(newElem);
                var copy = new ArrayType(newElem, at.Rank);
                for (int i = 0; i < at.Dimensions.Count; i++)
                    copy.Dimensions[i] = at.Dimensions[i];
                return copy;
            }

            case ByReferenceType brt:
            {
                var newElem = RemapType(brt.ElementType, targetMethod, typeGenCount);
                return ReferenceEquals(newElem, brt.ElementType) ? brt : new ByReferenceType(newElem);
            }

            case PointerType pt:
            {
                var newElem = RemapType(pt.ElementType, targetMethod, typeGenCount);
                return ReferenceEquals(newElem, pt.ElementType) ? pt : new PointerType(newElem);
            }

            case PinnedType pin:
            {
                var newElem = RemapType(pin.ElementType, targetMethod, typeGenCount);
                return ReferenceEquals(newElem, pin.ElementType) ? pin : new PinnedType(newElem);
            }

            case SentinelType sent:
            {
                var newElem = RemapType(sent.ElementType, targetMethod, typeGenCount);
                return ReferenceEquals(newElem, sent.ElementType) ? sent : new SentinelType(newElem);
            }

            case RequiredModifierType req:
            {
                var newElem = RemapType(req.ElementType, targetMethod, typeGenCount);
                var newMod = RemapType(req.ModifierType, targetMethod, typeGenCount);
                return ReferenceEquals(newElem, req.ElementType) && ReferenceEquals(newMod, req.ModifierType)
                    ? req
                    : new RequiredModifierType(newMod, newElem);
            }

            case OptionalModifierType opt:
            {
                var newElem = RemapType(opt.ElementType, targetMethod, typeGenCount);
                var newMod = RemapType(opt.ModifierType, targetMethod, typeGenCount);
                return ReferenceEquals(newElem, opt.ElementType) && ReferenceEquals(newMod, opt.ModifierType)
                    ? opt
                    : new OptionalModifierType(newMod, newElem);
            }

            case FunctionPointerType fpt:
            {
                var newRet = RemapType(fpt.ReturnType, targetMethod, typeGenCount);
                bool changed = !ReferenceEquals(newRet, fpt.ReturnType);
                var newParams = new List<ParameterDefinition>(fpt.Parameters.Count);
                foreach (var p in fpt.Parameters)
                {
                    var np = RemapType(p.ParameterType, targetMethod, typeGenCount);
                    if (!ReferenceEquals(np, p.ParameterType))
                        changed = true;
                    newParams.Add(new ParameterDefinition(p.Name, p.Attributes, np));
                }
                if (!changed)
                    return fpt;
                var copy = new FunctionPointerType
                {
                    ReturnType = newRet,
                    HasThis = fpt.HasThis,
                    ExplicitThis = fpt.ExplicitThis,
                    CallingConvention = fpt.CallingConvention,
                };
                foreach (var p in newParams)
                    copy.Parameters.Add(p);
                return copy;
            }

            default:
                return tr;
        }
    }

    static MethodReference RemapMethodReference(
        MethodReference mr,
        TypeDefinition declaringType,
        MethodDefinition targetMethod,
        int typeGenCount)
    {
        if (mr is GenericInstanceMethod gim)
        {
            var newElem = RemapMethodDeclaringType(gim.ElementMethod, declaringType, targetMethod, typeGenCount);
            bool changed = !ReferenceEquals(newElem, gim.ElementMethod);
            var newArgs = new TypeReference[gim.GenericArguments.Count];
            for (int i = 0; i < newArgs.Length; i++)
            {
                var origArg = gim.GenericArguments[i];
                var remappedArg = RemapType(origArg, targetMethod, typeGenCount);
                newArgs[i] = remappedArg;
                if (!ReferenceEquals(remappedArg, origArg))
                    changed = true;
            }
            if (!changed)
                return gim;
            var copy = new GenericInstanceMethod(newElem);
            foreach (var a in newArgs)
                copy.GenericArguments.Add(a);
            return copy;
        }

        return RemapMethodDeclaringType(mr, declaringType, targetMethod, typeGenCount);
    }

    /// <summary>
    /// Remaps only <paramref name="mr"/>'s <see cref="MemberReference.DeclaringType"/> (which is in
    /// the caller's generic context), leaving <paramref name="mr"/>'s own signature (<c>ReturnType</c>
    /// and <c>Parameters</c>) in <paramref name="mr"/>'s own declaring-type/method generic context.
    /// </summary>
    static MethodReference RemapMethodDeclaringType(
        MethodReference mr,
        TypeDefinition declaringType,
        MethodDefinition targetMethod,
        int typeGenCount)
    {
        TypeReference? newDecl;
        if (mr is MethodDefinition md && ReferenceEquals(md.DeclaringType, declaringType))
        {
            var git = new GenericInstanceType(declaringType);
            for (int i = 0; i < typeGenCount; i++)
                git.GenericArguments.Add(targetMethod.GenericParameters[i]);
            newDecl = git;
        }
        else
        {
            newDecl = mr.DeclaringType != null ? RemapType(mr.DeclaringType, targetMethod, typeGenCount) : null;
            if (ReferenceEquals(newDecl, mr.DeclaringType))
                return mr;
        }

        var copy = new MethodReference(mr.Name, mr.ReturnType, newDecl)
        {
            HasThis = mr.HasThis,
            ExplicitThis = mr.ExplicitThis,
            CallingConvention = mr.CallingConvention,
        };
        if (mr.HasGenericParameters)
        {
            foreach (var gp in mr.GenericParameters)
                copy.GenericParameters.Add(new GenericParameter(gp.Name, copy));
            copy.ReturnType = RebindMethodOwnerGenericParams(mr.ReturnType, mr, copy);
            foreach (var p in mr.Parameters)
            {
                copy.Parameters.Add(new ParameterDefinition(
                    p.Name,
                    p.Attributes,
                    RebindMethodOwnerGenericParams(p.ParameterType, mr, copy)));
            }
        }
        else
        {
            foreach (var p in mr.Parameters)
                copy.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType));
        }
        return copy;
    }

    static TypeReference RebindMethodOwnerGenericParams(
        TypeReference tr,
        MethodReference oldOwner,
        MethodReference newOwner)
    {
        switch (tr)
        {
            case GenericParameter gp when gp.Type == GenericParameterType.Method && ReferenceEquals(gp.Owner, oldOwner):
                return newOwner.GenericParameters[gp.Position];
            case GenericInstanceType git:
            {
                var newElem = RebindMethodOwnerGenericParams(git.ElementType, oldOwner, newOwner);
                bool changed = !ReferenceEquals(newElem, git.ElementType);
                var newArgs = new TypeReference[git.GenericArguments.Count];
                for (int i = 0; i < newArgs.Length; i++)
                {
                    var orig = git.GenericArguments[i];
                    var rebound = RebindMethodOwnerGenericParams(orig, oldOwner, newOwner);
                    newArgs[i] = rebound;
                    if (!ReferenceEquals(rebound, orig))
                        changed = true;
                }
                if (!changed)
                    return git;
                var copy = new GenericInstanceType(newElem);
                foreach (var a in newArgs)
                    copy.GenericArguments.Add(a);
                return copy;
            }
            case ArrayType at:
            {
                var ne = RebindMethodOwnerGenericParams(at.ElementType, oldOwner, newOwner);
                if (ReferenceEquals(ne, at.ElementType))
                    return at;
                if (at.IsVector)
                    return new ArrayType(ne);
                var copy = new ArrayType(ne, at.Rank);
                for (int i = 0; i < at.Dimensions.Count; i++)
                    copy.Dimensions[i] = at.Dimensions[i];
                return copy;
            }
            case ByReferenceType brt:
            {
                var ne = RebindMethodOwnerGenericParams(brt.ElementType, oldOwner, newOwner);
                return ReferenceEquals(ne, brt.ElementType) ? brt : new ByReferenceType(ne);
            }
            case PointerType pt:
            {
                var ne = RebindMethodOwnerGenericParams(pt.ElementType, oldOwner, newOwner);
                return ReferenceEquals(ne, pt.ElementType) ? pt : new PointerType(ne);
            }
            case PinnedType pin:
            {
                var ne = RebindMethodOwnerGenericParams(pin.ElementType, oldOwner, newOwner);
                return ReferenceEquals(ne, pin.ElementType) ? pin : new PinnedType(ne);
            }
            case SentinelType sent:
            {
                var ne = RebindMethodOwnerGenericParams(sent.ElementType, oldOwner, newOwner);
                return ReferenceEquals(ne, sent.ElementType) ? sent : new SentinelType(ne);
            }
            case FunctionPointerType fpt:
            {
                var newRet = RebindMethodOwnerGenericParams(fpt.ReturnType, oldOwner, newOwner);
                bool changed = !ReferenceEquals(newRet, fpt.ReturnType);
                var newParams = new List<ParameterDefinition>(fpt.Parameters.Count);
                foreach (var p in fpt.Parameters)
                {
                    var np = RebindMethodOwnerGenericParams(p.ParameterType, oldOwner, newOwner);
                    if (!ReferenceEquals(np, p.ParameterType))
                        changed = true;
                    newParams.Add(new ParameterDefinition(p.Name, p.Attributes, np));
                }
                if (!changed)
                    return fpt;
                var copy = new FunctionPointerType
                {
                    ReturnType = newRet,
                    HasThis = fpt.HasThis,
                    ExplicitThis = fpt.ExplicitThis,
                    CallingConvention = fpt.CallingConvention,
                };
                foreach (var p in newParams)
                    copy.Parameters.Add(p);
                return copy;
            }
            case RequiredModifierType req:
            {
                var ne = RebindMethodOwnerGenericParams(req.ElementType, oldOwner, newOwner);
                var nm = RebindMethodOwnerGenericParams(req.ModifierType, oldOwner, newOwner);
                return ReferenceEquals(ne, req.ElementType) && ReferenceEquals(nm, req.ModifierType)
                    ? req
                    : new RequiredModifierType(nm, ne);
            }
            case OptionalModifierType opt:
            {
                var ne = RebindMethodOwnerGenericParams(opt.ElementType, oldOwner, newOwner);
                var nm = RebindMethodOwnerGenericParams(opt.ModifierType, oldOwner, newOwner);
                return ReferenceEquals(ne, opt.ElementType) && ReferenceEquals(nm, opt.ModifierType)
                    ? opt
                    : new OptionalModifierType(nm, ne);
            }
            default:
                return tr;
        }
    }

    static FieldReference RemapFieldReference(
        FieldReference fr,
        TypeDefinition declaringType,
        MethodDefinition targetMethod,
        int typeGenCount)
    {
        TypeReference? newDecl;
        if (fr is FieldDefinition fd && ReferenceEquals(fd.DeclaringType, declaringType))
        {
            var git = new GenericInstanceType(declaringType);
            for (int i = 0; i < typeGenCount; i++)
                git.GenericArguments.Add(targetMethod.GenericParameters[i]);
            newDecl = git;
        }
        else
        {
            newDecl = fr.DeclaringType != null ? RemapType(fr.DeclaringType, targetMethod, typeGenCount) : null;
            if (ReferenceEquals(newDecl, fr.DeclaringType))
                return fr;
        }

        // Preserve `fr.FieldType` as-is (it is in `fr.DeclaringType`'s generic context).
        return new FieldReference(fr.Name, fr.FieldType, newDecl);
    }

    static void PromoteLocalAccessibility(MethodDefinition method, ModuleDefinition module)
    {
        PromoteTypeReference(method.ReturnType, module);
        foreach (var p in method.Parameters)
            PromoteTypeReference(p.ParameterType, module);
        foreach (var gp in method.GenericParameters)
        {
            foreach (var c in gp.Constraints)
                PromoteTypeReference(c.ConstraintType, module);
        }

        if (!method.HasBody)
            return;

        var body = method.Body;
        foreach (var v in body.Variables)
            PromoteTypeReference(v.VariableType, module);
        foreach (var eh in body.ExceptionHandlers)
            PromoteTypeReference(eh.CatchType, module);

        foreach (var instr in body.Instructions)
        {
            switch (instr.Operand)
            {
                case TypeReference tr:
                    PromoteTypeReference(tr, module);
                    break;
                case MethodReference mr:
                    PromoteMethodReference(mr, module);
                    break;
                case FieldReference fr:
                    PromoteFieldReference(fr, module);
                    break;
                case CallSite cs:
                    PromoteTypeReference(cs.ReturnType, module);
                    foreach (var p in cs.Parameters)
                        PromoteTypeReference(p.ParameterType, module);
                    break;
            }
        }
    }

    static void PromoteTypeReference(TypeReference? tr, ModuleDefinition module)
    {
        if (tr == null || tr is GenericParameter)
            return;

        if (tr is GenericInstanceType git)
        {
            foreach (var ga in git.GenericArguments)
                PromoteTypeReference(ga, module);
            PromoteTypeReference(git.ElementType, module);
            return;
        }
        if (tr is IModifierType mod)
        {
            PromoteTypeReference(mod.ModifierType, module);
            PromoteTypeReference(mod.ElementType, module);
            return;
        }
        if (tr is FunctionPointerType fpt)
        {
            PromoteTypeReference(fpt.ReturnType, module);
            foreach (var p in fpt.Parameters)
                PromoteTypeReference(p.ParameterType, module);
            return;
        }
        if (tr is TypeSpecification spec)
        {
            PromoteTypeReference(spec.ElementType, module);
            return;
        }

        if (!ReferenceEquals(tr.Scope, module))
            return;

        var td = TryResolveType(tr);
        if (td != null && ReferenceEquals(td.Module, module))
            PromoteTypeDefinitionChain(td);
    }

    static void PromoteTypeDefinitionChain(TypeDefinition? td)
    {
        for (var cur = td; cur != null; cur = cur.DeclaringType)
        {
            if (!cur.IsNested)
                continue;
            var vis = cur.Attributes & TypeAttributes.VisibilityMask;
            if (vis == TypeAttributes.NestedPrivate || vis == TypeAttributes.NestedFamANDAssem)
            {
                cur.Attributes = (cur.Attributes & ~TypeAttributes.VisibilityMask)
                    | TypeAttributes.NestedAssembly;
            }
            else if (vis == TypeAttributes.NestedFamily)
            {
                cur.Attributes = (cur.Attributes & ~TypeAttributes.VisibilityMask)
                    | TypeAttributes.NestedFamORAssem;
            }
        }
    }

    static void PromoteMethodReference(MethodReference mr, ModuleDefinition module)
    {
        if (mr is GenericInstanceMethod gim)
        {
            foreach (var ga in gim.GenericArguments)
                PromoteTypeReference(ga, module);
            PromoteMethodReference(gim.ElementMethod, module);
            return;
        }

        PromoteTypeReference(mr.DeclaringType, module);
        PromoteTypeReference(mr.ReturnType, module);
        if (mr.HasParameters)
        {
            foreach (var p in mr.Parameters)
                PromoteTypeReference(p.ParameterType, module);
        }
        var elemDecl = mr.DeclaringType?.GetElementType();
        if (elemDecl == null || !ReferenceEquals(elemDecl.Scope, module))
            return;

        var md = TryResolveMethod(mr);
        if (md == null || !ReferenceEquals(md.Module, module))
            return;

        PromoteTypeDefinitionChain(md.DeclaringType);
        var access = md.Attributes & MethodAttributes.MemberAccessMask;
        if (access == MethodAttributes.Private || (!md.IsVirtual && access == MethodAttributes.FamANDAssem))
        {
            md.Attributes = (md.Attributes & ~MethodAttributes.MemberAccessMask)
                | MethodAttributes.Assembly;
        }
        else if (!md.IsVirtual && access == MethodAttributes.Family)
        {
            md.Attributes = (md.Attributes & ~MethodAttributes.MemberAccessMask)
                | MethodAttributes.FamORAssem;
        }
    }

    static void PromoteFieldReference(FieldReference fr, ModuleDefinition module)
    {
        PromoteTypeReference(fr.DeclaringType, module);
        PromoteTypeReference(fr.FieldType, module);
        var elemDecl = fr.DeclaringType?.GetElementType();
        if (elemDecl == null || !ReferenceEquals(elemDecl.Scope, module))
            return;

        var fd = TryResolveField(fr);
        if (fd == null || !ReferenceEquals(fd.Module, module))
            return;

        PromoteTypeDefinitionChain(fd.DeclaringType);
        var access = fd.Attributes & FieldAttributes.FieldAccessMask;
        if (access == FieldAttributes.Private || access == FieldAttributes.FamANDAssem)
        {
            fd.Attributes = (fd.Attributes & ~FieldAttributes.FieldAccessMask)
                | FieldAttributes.Assembly;
        }
        else if (access == FieldAttributes.Family)
        {
            fd.Attributes = (fd.Attributes & ~FieldAttributes.FieldAccessMask)
                | FieldAttributes.FamORAssem;
        }
    }

    static void EmitLdarg(ILProcessor il, int ilIndex, ParameterDefinition param)
    {
        switch (ilIndex)
        {
            case 0: il.Emit(OpCodes.Ldarg_0); break;
            case 1: il.Emit(OpCodes.Ldarg_1); break;
            case 2: il.Emit(OpCodes.Ldarg_2); break;
            case 3: il.Emit(OpCodes.Ldarg_3); break;
            default:
                il.Emit(ilIndex <= byte.MaxValue ? OpCodes.Ldarg_S : OpCodes.Ldarg, param);
                break;
        }
    }

    static void WidenShortBranches(MethodBody body)
    {
        foreach (var instr in body.Instructions)
        {
            instr.OpCode = instr.OpCode.Code switch
            {
                Code.Br_S => OpCodes.Br,
                Code.Brfalse_S => OpCodes.Brfalse,
                Code.Brtrue_S => OpCodes.Brtrue,
                Code.Beq_S => OpCodes.Beq,
                Code.Bge_S => OpCodes.Bge,
                Code.Bge_Un_S => OpCodes.Bge_Un,
                Code.Bgt_S => OpCodes.Bgt,
                Code.Bgt_Un_S => OpCodes.Bgt_Un,
                Code.Ble_S => OpCodes.Ble,
                Code.Ble_Un_S => OpCodes.Ble_Un,
                Code.Blt_S => OpCodes.Blt,
                Code.Blt_Un_S => OpCodes.Blt_Un,
                Code.Bne_Un_S => OpCodes.Bne_Un,
                Code.Leave_S => OpCodes.Leave,
                _ => instr.OpCode,
            };
        }
    }
}
