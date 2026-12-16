using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Unbound.Host;

/// <summary>
/// Redirects calls to .NET Framework / Mono members that .NET lacks (Odin emits its formatters
/// with <c>AppDomain.DefineDynamicAssembly</c> and <c>DefineDynamicModule(string, bool)</c>) to
/// <see cref="Unbound.FrameworkCompat"/>, which takes the instance as its first parameter, and
/// members .NET has with other answers than the Editor's Mono (<see cref="Unbound.EditorProcess"/>,
/// <see cref="Unbound.MonoStopwatch"/>).
/// </summary>
static class FrameworkShims
{
    /// <summary>Member names worth a closer look: an assembly referencing none is left alone.</summary>
    static readonly HashSet<string> s_Names;
    static readonly System.Reflection.MethodInfo[] s_Shims;

    static FrameworkShims()
    {
        s_Shims = typeof(Unbound.FrameworkCompat).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        s_Names = new HashSet<string>(s_Shims.Select(m => m.Name), StringComparer.Ordinal);
        foreach (var replaced in s_Replaced.Keys) s_Names.Add(replaced.Name);
        foreach (var replaced in s_ReplacedFields.Keys) s_Names.Add(replaced.Name);
        foreach (var replaced in s_FieldToGetter.Keys) s_Names.Add(replaced.Name);
        foreach (var replaced in s_ReplacedWithArguments.Keys) s_Names.Add(replaced.Name);
        s_Names.Add("get_Shared");
    }

    /// <summary>Members .NET has that must answer as in the Editor's process instead: the
    /// command line is Unity's (the Test Framework reads -runTests from it), Stopwatch counts
    /// Mono's 100 ns ticks, types and assemblies have Mono's names, and a game assembly names the file
    /// the game sees. Parameterless members only; an instance member's replacement takes
    /// the instance.</summary>
    static readonly Dictionary<(string Type, string Name), System.Reflection.MethodInfo> s_Replaced = new()
    {
        [("System.Environment", "GetCommandLineArgs")] = typeof(Unbound.EditorProcess).GetMethod(nameof(Unbound.EditorProcess.GetCommandLineArgs))!,
        [("System.Environment", "get_CommandLine")] = typeof(Unbound.EditorProcess).GetMethod(nameof(Unbound.EditorProcess.get_CommandLine))!,
        [("System.Diagnostics.Stopwatch", "GetTimestamp")] = typeof(Unbound.MonoStopwatch).GetMethod(nameof(Unbound.MonoStopwatch.GetTimestamp))!,
        [("System.Diagnostics.Stopwatch", "get_ElapsedTicks")] = typeof(Unbound.MonoStopwatch).GetMethod(nameof(Unbound.MonoStopwatch.get_ElapsedTicks))!,
        // Type and assembly names as the Editor's Mono gives them (tests/projects/typenames).
        [("System.Type", "get_AssemblyQualifiedName")] = typeof(Unbound.MonoTypeNames).GetMethod(nameof(Unbound.MonoTypeNames.get_AssemblyQualifiedName))!,
        [("System.Type", "get_FullName")] = typeof(Unbound.MonoTypeNames).GetMethod(nameof(Unbound.MonoTypeNames.get_FullName), new[] { typeof(Type) })!,
        [("System.Reflection.Assembly", "get_FullName")] = typeof(Unbound.MonoTypeNames).GetMethod(nameof(Unbound.MonoTypeNames.get_FullName), new[] { typeof(System.Reflection.Assembly) })!,
        [("System.Reflection.Assembly", "GetName")] = typeof(Unbound.MonoTypeNames).GetMethod(nameof(Unbound.MonoTypeNames.GetName))!,
        // NativeAOT throws PlatformNotSupportedException from Assembly.GetReferencedAssemblies().
        [("System.Reflection.Assembly", "GetReferencedAssemblies")] = typeof(Unbound.MonoTypeNames).GetMethod(nameof(Unbound.MonoTypeNames.GetReferencedAssemblies))!,
        // The file a game assembly names as its own (tests/projects/compilesetup location.*).
        [("System.Reflection.Assembly", "get_Location")] = typeof(Unbound.AssemblyFiles).GetMethod(nameof(Unbound.AssemblyFiles.get_Location))!,
        [("System.Reflection.Assembly", "get_CodeBase")] = typeof(Unbound.AssemblyFiles).GetMethod(nameof(Unbound.AssemblyFiles.get_CodeBase))!,
        [("System.Reflection.Assembly", "get_EscapedCodeBase")] = typeof(Unbound.AssemblyFiles).GetMethod(nameof(Unbound.AssemblyFiles.get_EscapedCodeBase))!,
        [("System.Reflection.Module", "get_FullyQualifiedName")] = typeof(Unbound.AssemblyFiles).GetMethod(nameof(Unbound.AssemblyFiles.get_FullyQualifiedName))!,
        [("System.Reflection.Module", "get_Name")] = typeof(Unbound.AssemblyFiles).GetMethod(nameof(Unbound.AssemblyFiles.get_Name))!,
        [("System.Runtime.InteropServices.GCHandle", "Free")] = typeof(Unbound.MonoGCHandle).GetMethod(nameof(Unbound.MonoGCHandle.Free))!,
        // Deterministic 32-bit Mono/IL2CPP string hashing for Unity Addressables binary catalogs and
        // assets that persist string.GetHashCode() across processes.
        [("System.String", "GetHashCode")] = typeof(Unbound.MonoString).GetMethod(nameof(Unbound.MonoString.GetHashCode), new[] { typeof(string) })!,
        [("System.Object", "GetHashCode")] = typeof(Unbound.MonoString).GetMethod(nameof(Unbound.MonoString.GetHashCodeObject), new[] { typeof(object) })!,
        // NativeAOT strips ECMA-335 metadata tokens; URP VolumeComponent / PostProcessEffectSettings
        // sort fields by MemberInfo.MetadataToken.
        [("System.Reflection.MemberInfo", "get_MetadataToken")] = typeof(Unbound.FrameworkCompat).GetMethod(nameof(Unbound.FrameworkCompat.get_MetadataToken))!,
        // Keep the pure type-forwarding UnityEngine facade discoverable in AppDomain.GetAssemblies()
        // under NativeAOT, and hide Unbound's temporary/unloading collectible contexts (ILPP, stale
        // domain reloads, and their tracked dynamic assemblies) so reflection scans never hit 0x80131509.
        [("System.AppDomain", "GetAssemblies")] = typeof(Unbound.MonoAppDomain).GetMethod(nameof(Unbound.MonoAppDomain.GetAssemblies))!,
        // Mono on Unix parses single-quoted tokens in ProcessStartInfo.Arguments (e.g. `/bin/bash -c '...'`).
        [("System.Diagnostics.Process", "Start")] = typeof(Unbound.MonoProcess).GetMethod(nameof(Unbound.MonoProcess.Start), new[] { typeof(System.Diagnostics.Process) })!,
        // Restore phantom cross-generic-parameter constraints relaxed by GenericConstraints for CoreCLR MakeGenericType parity.
        [("System.Type", "GetGenericParameterConstraints")] = typeof(Unbound.MonoGenericConstraints).GetMethod(nameof(Unbound.MonoGenericConstraints.GetGenericParameterConstraints), new[] { typeof(Type) })!,
    };

    /// <summary>Virtual members of <see cref="s_Replaced"/>: only their virtual calls are redirected; a
    /// non-virtual call (a subclass's <c>base.FullName</c>) and a delegate of the member stay.</summary>
    static readonly HashSet<(string Type, string Name)> s_VirtualOnly = new()
    {
        ("System.Type", "get_AssemblyQualifiedName"), ("System.Type", "get_FullName"),
        ("System.Type", "GetGenericParameterConstraints"),
        ("System.Reflection.Assembly", "get_FullName"), ("System.Reflection.Assembly", "GetName"),
        ("System.Reflection.Assembly", "GetReferencedAssemblies"),
        ("System.Reflection.Assembly", "get_Location"), ("System.Reflection.Assembly", "get_CodeBase"),
        ("System.Reflection.Assembly", "get_EscapedCodeBase"),
        ("System.Reflection.Module", "get_FullyQualifiedName"), ("System.Reflection.Module", "get_Name"),
        ("System.Reflection.MemberInfo", "get_MetadataToken"),
        ("System.Object", "GetHashCode"),
        ("System.Reflection.Emit.ILGenerator", "Emit"),
        ("System.Reflection.Emit.ILGenerator", "EmitCall"),
    };

    static readonly System.Reflection.MethodInfo s_MonoStringGetHashCodeGeneric =
        typeof(Unbound.MonoString).GetMethod(nameof(Unbound.MonoString.GetHashCodeGeneric))!;

    static readonly System.Reflection.MethodInfo s_MonoArrayPoolGetShared =
        typeof(Unbound.MonoArrayPool).GetMethod(nameof(Unbound.MonoArrayPool.GetShared))!;

    /// <summary>Members .NET has, with parameters, that must answer as the Editor's Mono does: the
    /// replacement takes the same parameters (an instance member's takes the instance first, and a
    /// generic method's takes the same type arguments).</summary>
    static readonly Dictionary<(string Type, string Name), System.Reflection.MethodInfo[]> s_ReplacedWithArguments = new()
    {
        [("System.Runtime.InteropServices.Marshal", "GetFunctionPointerForDelegate")] =
            typeof(Unbound.MonoMarshal).GetMethods().Where(m => m.Name == nameof(Unbound.MonoMarshal.GetFunctionPointerForDelegate)).ToArray(),
        [("System.Runtime.InteropServices.GCHandle", "Alloc")] =
            typeof(Unbound.MonoGCHandle).GetMethods().Where(m => m.Name == nameof(Unbound.MonoGCHandle.Alloc)).ToArray(),
        [("System.AppDomain", "add_AssemblyResolve")] =
            new[] { typeof(Unbound.MonoAppDomain).GetMethod(nameof(Unbound.MonoAppDomain.add_AssemblyResolve))! },
        [("System.AppDomain", "remove_AssemblyResolve")] =
            new[] { typeof(Unbound.MonoAppDomain).GetMethod(nameof(Unbound.MonoAppDomain.remove_AssemblyResolve))! },
        [("System.Reflection.Emit.ILGenerator", "Emit")] =
            typeof(Unbound.MonoILGenerator).GetMethods().Where(m => m.Name == nameof(Unbound.MonoILGenerator.Emit)).ToArray(),
        [("System.Reflection.Emit.ILGenerator", "EmitCall")] =
            typeof(Unbound.MonoILGenerator).GetMethods().Where(m => m.Name == nameof(Unbound.MonoILGenerator.EmitCall)).ToArray(),
        [("System.Type", "GetType")] =
            typeof(Unbound.MonoType).GetMethods().Where(m => m.Name == nameof(Unbound.MonoType.GetType)).ToArray(),
        [("System.Reflection.Emit.AssemblyBuilder", "DefineDynamicAssembly")] =
            typeof(Unbound.MonoAssemblyBuilder).GetMethods().Where(m => m.Name == nameof(Unbound.MonoAssemblyBuilder.DefineDynamicAssembly)).ToArray(),
        [("System.Diagnostics.Process", "Start")] =
            typeof(Unbound.MonoProcess).GetMethods().Where(m => m.Name == nameof(Unbound.MonoProcess.Start) && m.GetParameters().Length > 0 && m.GetParameters()[0].ParameterType != typeof(System.Diagnostics.Process)).ToArray(),
        [("System.Reflection.Assembly", "LoadFile")] =
            new[] { typeof(Unbound.AssemblyFiles).GetMethod(nameof(Unbound.AssemblyFiles.LoadFile), new[] { typeof(string) })! },
        [("System.Reflection.Assembly", "LoadFrom")] =
            new[] { typeof(Unbound.AssemblyFiles).GetMethod(nameof(Unbound.AssemblyFiles.LoadFrom), new[] { typeof(string) })! },
        [("System.Runtime.Serialization.Formatters.Binary.BinaryFormatter", "Deserialize")] =
            typeof(Unbound.MonoBinaryFormatter).GetMethods().Where(m => m.Name == nameof(Unbound.MonoBinaryFormatter.Deserialize)).ToArray(),
        [("System.Runtime.Serialization.IFormatter", "Deserialize")] =
            typeof(Unbound.MonoBinaryFormatter).GetMethods().Where(m => m.Name == nameof(Unbound.MonoBinaryFormatter.Deserialize)).ToArray(),
        [("System.Runtime.Serialization.Formatters.Binary.BinaryFormatter", "Serialize")] =
            typeof(Unbound.MonoBinaryFormatter).GetMethods().Where(m => m.Name == nameof(Unbound.MonoBinaryFormatter.Serialize)).ToArray(),
        [("System.Runtime.Serialization.IFormatter", "Serialize")] =
            typeof(Unbound.MonoBinaryFormatter).GetMethods().Where(m => m.Name == nameof(Unbound.MonoBinaryFormatter.Serialize)).ToArray(),
        // Unity Mono's CultureInfo.GetCultures excludes custom-placeholder LCIDs (0x1000/0x0C00/0x1400)
        // that throw ArgumentException in new RegionInfo(culture.LCID) under .NET Core ICU.
        [("System.Globalization.CultureInfo", "GetCultures")] =
            new[] { typeof(Unbound.MonoCultureInfo).GetMethod(nameof(Unbound.MonoCultureInfo.GetCultures), new[] { typeof(System.Globalization.CultureTypes) })! },
    };

    /// <summary>Keep field loads and escaping readonly references on stable shared storage.</summary>
    static readonly Dictionary<(string Type, string Name), System.Reflection.FieldInfo> s_ReplacedFields = new()
    {
        [("System.Diagnostics.Stopwatch", "Frequency")] = typeof(Unbound.MonoStopwatch).GetField(nameof(Unbound.MonoStopwatch.Frequency))!,
    };

    /// <summary>Static Unity fields that became static properties in Unity 6000.0: precompiled
    /// plugins built against older Unity releases emit <c>ldsfld</c>, which Unity's AssemblyUpdater
    /// rewrites to the matching property getter on import.</summary>
    static readonly Dictionary<(string Type, string Name), System.Reflection.MethodInfo> s_FieldToGetter = new()
    {
        [("UnityEditor.EditorGUI", "s_RecycledEditor")] =
            typeof(UnityEditor.EditorGUI).GetMethod("get_s_RecycledEditor",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!,
        [("UnityEngine.GUIUtility", "s_EditorScreenPointOffset")] =
            typeof(UnityEngine.GUIUtility).GetMethod("get_s_EditorScreenPointOffset",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!,
    };

    /// <summary>Entries in <see cref="s_Replaced"/> that only apply inside the Editor host (not
    /// standalone mobile/player builds).</summary>
    static readonly HashSet<(string Type, string Name)> s_EditorOnlyReplaced = new()
    {
        ("System.Environment", "GetCommandLineArgs"),
        ("System.Environment", "get_CommandLine"),
        ("System.Reflection.Assembly", "get_Location"),
        ("System.Reflection.Assembly", "get_CodeBase"),
        ("System.Reflection.Assembly", "get_EscapedCodeBase"),
        ("System.Reflection.Assembly", "LoadFile"),
        ("System.Reflection.Assembly", "LoadFrom"),
        ("System.Reflection.Module", "get_FullyQualifiedName"),
        ("System.Reflection.Module", "get_Name"),
        ("System.Diagnostics.Process", "Start"),
    };

    internal static byte[] Redirect(byte[] image) => Redirect(image, playerOnly: false);

    internal static byte[] RedirectForPlayer(byte[] image) => Redirect(image, playerOnly: true);

    static byte[] Redirect(byte[] image, bool playerOnly)
    {
        if (!ReferencesShimmedNames(image)) return image;
        using var input = new MemoryStream(image);
        using var assembly = AccessChecks.Read(input);
        var module = assembly.MainModule;
        bool changed = false;
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (var instruction in method.Body.Instructions)
                {
                    if ((instruction.OpCode == OpCodes.Ldsfld || instruction.OpCode == OpCodes.Ldsflda)
                        && instruction.Operand is FieldReference field
                        && s_ReplacedFields.TryGetValue((field.DeclaringType.FullName, field.Name), out var replacementField))
                    {
                        instruction.Operand = module.ImportReference(replacementField);
                        changed = true;
                        continue;
                    }
                    if (!playerOnly
                        && instruction.OpCode == OpCodes.Ldsfld
                        && instruction.Operand is FieldReference getterField
                        && s_FieldToGetter.TryGetValue((getterField.DeclaringType.FullName, getterField.Name), out var getterMethod))
                    {
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = module.ImportReference(getterMethod);
                        if (!getterMethod.IsPublic && getterMethod.DeclaringType?.Assembly.GetName().Name is string targetAsm)
                            AccessChecks.IgnoreChecksTo(module, targetAsm);
                        changed = true;
                        continue;
                    }
                    if (instruction.OpCode == OpCodes.Ldftn && instruction.Operand is MethodReference pointed
                        && pointed.Parameters.Count == 0 && !s_VirtualOnly.Contains((pointed.DeclaringType.FullName, pointed.Name))
                        && !(playerOnly && s_EditorOnlyReplaced.Contains((pointed.DeclaringType.FullName, pointed.Name)))
                        && s_Replaced.TryGetValue((pointed.DeclaringType.FullName, pointed.Name), out var pointedReplacement)
                        && !pointedReplacement.GetParameters().Any(p => p.ParameterType.IsByRef))
                    {
                        // A delegate made of the member (`Func<string[]> f = Environment.GetCommandLineArgs`).
                        instruction.Operand = module.ImportReference(pointedReplacement);
                        changed = true;
                        continue;
                    }
                    if (instruction.OpCode == OpCodes.Ldftn && instruction.Operand is MethodReference arrayPoolPointed
                        && !playerOnly
                        && ReplacedArrayPoolShared(module, arrayPoolPointed) is MethodReference arrayPoolPointedReplacement)
                    {
                        instruction.Operand = arrayPoolPointedReplacement;
                        changed = true;
                        continue;
                    }
                    if (instruction.OpCode == OpCodes.Ldftn && instruction.Operand is MethodReference group
                        && !group.HasThis
                        && !(playerOnly && s_EditorOnlyReplaced.Contains((group.DeclaringType.FullName, group.Name)))
                        && ReplacedWithArguments(module, group) is MethodReference groupReplacement)
                    {
                        // A delegate made of a member with parameters
                        // (`Func<Delegate, IntPtr> f = Marshal.GetFunctionPointerForDelegate`).
                        instruction.Operand = groupReplacement;
                        changed = true;
                        continue;
                    }
                    if ((instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt) || instruction.Operand is not MethodReference target)
                        continue;
                    if (!s_Names.Contains(target.Name)) continue;
                    if (!playerOnly
                        && instruction.Previous?.OpCode != OpCodes.Constrained
                        && ReplacedArrayPoolShared(module, target) is MethodReference arrayPoolReplacement)
                    {
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = arrayPoolReplacement;
                        changed = true;
                        continue;
                    }
                    if (target.Parameters.Count == 0
                        && instruction.OpCode == OpCodes.Callvirt
                        && instruction.Previous is { OpCode.Code: Code.Constrained, Operand: Mono.Cecil.TypeReference constrainedType }
                        && target.DeclaringType.FullName == "System.Object"
                        && target.Name == "GetHashCode")
                    {
                        // Redirect `constrained. T; callvirt Object::GetHashCode()` to
                        // `nop; call MonoString::GetHashCodeGeneric<T>(ref T)`.
                        instruction.Previous.OpCode = OpCodes.Nop;
                        instruction.Previous.Operand = null;
                        var generic = new GenericInstanceMethod(module.ImportReference(s_MonoStringGetHashCodeGeneric));
                        generic.GenericArguments.Add(constrainedType);
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = generic;
                        changed = true;
                        continue;
                    }
                    if (target.Parameters.Count == 0
                        && !(playerOnly && s_EditorOnlyReplaced.Contains((target.DeclaringType.FullName, target.Name)))
                        && s_Replaced.TryGetValue((target.DeclaringType.FullName, target.Name), out var replacement)
                        && !(instruction.OpCode == OpCodes.Call && s_VirtualOnly.Contains((target.DeclaringType.FullName, target.Name)))
                        && instruction.Previous?.OpCode != OpCodes.Constrained)
                    {
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = module.ImportReference(replacement);
                        changed = true;
                        continue;
                    }
                    if (!(instruction.OpCode == OpCodes.Call && s_VirtualOnly.Contains((target.DeclaringType.FullName, target.Name)))
                        && !(playerOnly && s_EditorOnlyReplaced.Contains((target.DeclaringType.FullName, target.Name)))
                        && instruction.Previous?.OpCode != OpCodes.Constrained
                        && ReplacedWithArguments(module, target) is MethodReference withArguments)
                    {
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = withArguments;
                        changed = true;
                        continue;
                    }
                    var shim = FindShim(target);
                    if (shim == null || Exists(shim)) continue;
                    instruction.OpCode = OpCodes.Call;
                    instruction.Operand = module.ImportReference(shim);
                    changed = true;
                }
            }
        }
        if (!changed) return image;
        using var output = new MemoryStream();
        AccessChecks.Write(assembly, output);
        return output.ToArray();
    }

    /// <summary>Redirects <c>System.Buffers.ArrayPool&lt;T&gt;.get_Shared()</c> to
    /// <see cref="Unbound.MonoArrayPool.GetShared{T}"/> so collectible element types never register
    /// an immortal <c>Gen2GcCallback</c> on .NET's <c>SharedArrayPool&lt;T&gt;</c>.</summary>
    static MethodReference? ReplacedArrayPoolShared(Mono.Cecil.ModuleDefinition module, MethodReference target)
    {
        if (target.HasThis || target.Parameters.Count != 0 || target.Name != "get_Shared")
            return null;
        if (target.DeclaringType is not Mono.Cecil.GenericInstanceType git
            || git.GenericArguments.Count != 1
            || git.ElementType.FullName != "System.Buffers.ArrayPool`1")
            return null;
        var generic = new GenericInstanceMethod(module.ImportReference(s_MonoArrayPoolGetShared));
        generic.GenericArguments.Add(git.GenericArguments[0]);
        return generic;
    }

    /// <summary>The replacement of a call to a member in <see cref="s_ReplacedWithArguments"/>: the
    /// shim of the same generic arity and parameter signature (including the receiver for instance
    /// methods), made generic with the call's type arguments; null for other members.</summary>
    static MethodReference? ReplacedWithArguments(Mono.Cecil.ModuleDefinition module, MethodReference target)
    {
        var element = target is GenericInstanceMethod instance ? instance.ElementMethod : target;
        if (!s_ReplacedWithArguments.TryGetValue((element.DeclaringType.FullName, element.Name), out var shims)) return null;
        int arity = target is GenericInstanceMethod generic ? generic.GenericArguments.Count : 0;
        var shim = shims.FirstOrDefault(m => m.GetGenericArguments().Length == arity && MatchesParameters(m, element));
        if (shim == null) return null;
        var imported = module.ImportReference(shim);
        if (target is not GenericInstanceMethod call) return imported;
        var replacement = new GenericInstanceMethod(imported);
        foreach (var argument in call.GenericArguments) replacement.GenericArguments.Add(argument);
        return replacement;
    }

    static bool MatchesParameters(System.Reflection.MethodInfo shim, MethodReference element)
    {
        int offset = element.HasThis ? 1 : 0;
        var parameters = shim.GetParameters();
        if (parameters.Length != element.Parameters.Count + offset) return false;
        if (element.HasThis && parameters[0].ParameterType.FullName != element.DeclaringType.FullName) return false;
        for (int i = 0; i < element.Parameters.Count; i++)
        {
            if (!MatchesType(parameters[i + offset].ParameterType, element.Parameters[i].ParameterType))
                return false;
        }
        return true;
    }

    static bool MatchesType(Type shimType, Mono.Cecil.TypeReference targetType)
    {
        if (shimType.IsGenericMethodParameter)
        {
            return targetType is Mono.Cecil.GenericParameter gp
                && gp.Type == Mono.Cecil.GenericParameterType.Method
                && gp.Position == shimType.GenericParameterPosition;
        }
        if (shimType.IsByRef)
            return targetType is Mono.Cecil.ByReferenceType br && MatchesType(shimType.GetElementType()!, br.ElementType);
        if (shimType.IsPointer)
            return targetType is Mono.Cecil.PointerType ptr && MatchesType(shimType.GetElementType()!, ptr.ElementType);
        if (shimType.IsArray)
        {
            return targetType is Mono.Cecil.ArrayType arr
                && arr.Rank == shimType.GetArrayRank()
                && MatchesType(shimType.GetElementType()!, arr.ElementType);
        }
        if (shimType.IsGenericType && !shimType.IsGenericTypeDefinition)
        {
            if (targetType is not Mono.Cecil.GenericInstanceType git) return false;
            var shimArgs = shimType.GetGenericArguments();
            if (git.GenericArguments.Count != shimArgs.Length) return false;
            if (shimType.GetGenericTypeDefinition().FullName != git.ElementType.FullName) return false;
            for (int i = 0; i < shimArgs.Length; i++)
                if (!MatchesType(shimArgs[i], git.GenericArguments[i])) return false;
            return true;
        }
        return shimType.FullName == targetType.FullName;
    }

    static bool ReferencesShimmedNames(byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image));
        if (!pe.HasMetadata) return false;
        var reader = pe.GetMetadataReader();
        foreach (var handle in reader.MemberReferences)
            if (s_Names.Contains(reader.GetString(reader.GetMemberReference(handle).Name))) return true;
        return false;
    }

    /// <summary>Check the known framework receiver from the shim's signature. Cecil's names
    /// for arbitrary declaring types cannot be passed to the reflection type-name parser.</summary>
    static bool Exists(System.Reflection.MethodInfo shim)
    {
        var parameters = shim.GetParameters();
        var receiver = parameters[0].ParameterType;
        return receiver.GetMethod(shim.Name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
            parameters.Skip(1).Select(p => p.ParameterType).ToArray()) != null;
    }

    static System.Reflection.MethodInfo? FindShim(MethodReference target)
    {
        if (!target.HasThis) return null;
        return s_Shims.FirstOrDefault(m => m.Name == target.Name && MatchesParameters(m, target));
    }
}
