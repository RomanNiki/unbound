using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MethodDefinition = Mono.Cecil.MethodDefinition;
using ModuleDefinition = Mono.Cecil.ModuleDefinition;
using TypeDefinition = Mono.Cecil.TypeDefinition;

namespace Unbound.Host;

/// <summary>
/// Works around a .NET 10 NativeAOT (<c>ilc</c>) codegen bug where creating an instance delegate
/// via <c>ldftn</c> to a <c>private</c> (non-virtual) default interface method on a generic
/// interface (for example <c>actor.OnBlueprintLoaded += OnLoaded</c> inside
/// <c>interface IFoo&lt;T&gt;</c>) loses the shared generic instantiation context at invocation time
/// and throws <see cref="NullReferenceException"/>.
///
/// Promoting each <c>ldftn</c>-targeted non-virtual instance method on a generic interface to a
/// <c>protected virtual newslot</c> default interface method and rewriting its <c>ldftn</c>
/// delegate-creation sites to <c>dup; ldvirtftn</c> (and direct <c>call</c> sites to
/// <c>callvirt</c>) emits the exact same IL that Roslyn generates for <c>protected</c> default
/// interface methods, preserving delegate equality for <c>+=</c>/<c>-=</c> while executing cleanly
/// under both NativeAOT and CoreCLR.
/// </summary>
static class GenericInterfaceDelegates
{
    internal static byte[] Repair(byte[] image)
    {
        if (!HasCandidateGenericInterfaceMethods(image))
            return image;

        using var input = new MemoryStream(image);
        using var assembly = AccessChecks.Read(input);
        var module = assembly.MainModule;

        var candidates = new HashSet<MethodDefinition>();
        CollectCandidates(module.Types, candidates);
        if (candidates.Count == 0)
            return image;

        // First pass: find which candidate methods are actually bound via instance `ldftn`.
        var targeted = new HashSet<MethodDefinition>();
        var allMethods = new List<MethodDefinition>();
        CollectAllBodies(module.Types, allMethods);

        foreach (var bodyMethod in allMethods)
        {
            var instructions = bodyMethod.Body.Instructions;
            for (int i = 0; i < instructions.Count; i++)
            {
                var instr = instructions[i];
                if (instr.OpCode.Code != Code.Ldftn)
                    continue;
                // Skip open/static delegates whose preceding push is explicit `ldnull`.
                if (i > 0 && instructions[i - 1].OpCode.Code == Code.Ldnull)
                    continue;
                if (ResolveLocalCandidate(instr.Operand as MethodReference, module, candidates) is { } target)
                    targeted.Add(target);
            }
        }

        if (targeted.Count == 0)
            return image;

        // Promote targeted private generic-interface methods to `protected virtual newslot`
        // (matching ECMA-335 rules for virtual default interface methods).
        foreach (var method in targeted)
        {
            if (method.IsPrivate || method.IsFamilyAndAssembly)
            {
                method.Attributes = (method.Attributes & ~Mono.Cecil.MethodAttributes.MemberAccessMask)
                    | Mono.Cecil.MethodAttributes.Family;
            }
            method.Attributes |= Mono.Cecil.MethodAttributes.Virtual
                | Mono.Cecil.MethodAttributes.NewSlot
                | Mono.Cecil.MethodAttributes.HideBySig;
        }

        // Second pass: rewrite `ldftn <target>` -> `dup; ldvirtftn <target>` and direct
        // `call <target>` -> `callvirt <target>` across the module.
        foreach (var bodyMethod in allMethods)
        {
            var body = bodyMethod.Body;
            var instructions = body.Instructions;
            bool bodyModified = false;

            for (int i = 0; i < instructions.Count; i++)
            {
                var instr = instructions[i];
                if (instr.OpCode.Code == Code.Ldftn)
                {
                    if (i > 0 && instructions[i - 1].OpCode.Code == Code.Ldnull)
                        continue;
                    if (instr.Operand is MethodReference mr
                        && ResolveLocalCandidate(mr, module, targeted) != null)
                    {
                        // Mutate `ldftn` in place to `dup` and insert `ldvirtftn` right after so
                        // all branch targets and exception-handler bounds pointing at `instr`
                        // remain pointing at `dup`.
                        instr.OpCode = OpCodes.Dup;
                        instr.Operand = null;
                        instructions.Insert(i + 1, Instruction.Create(OpCodes.Ldvirtftn, mr));
                        i++;
                        bodyModified = true;
                    }
                }
                else if (instr.OpCode.Code == Code.Call
                    && instr.Operand is MethodReference callRef
                    && ResolveLocalCandidate(callRef, module, targeted) != null)
                {
                    instr.OpCode = OpCodes.Callvirt;
                    bodyModified = true;
                }
            }

            if (bodyModified)
                WidenShortBranches(body);
        }

        using var output = new MemoryStream();
        AccessChecks.Write(assembly, output);
        return output.ToArray();
    }

    static bool HasCandidateGenericInterfaceMethods(byte[] image)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(image));
            if (!pe.HasMetadata) return false;
            var reader = pe.GetMetadataReader();
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var td = reader.GetTypeDefinition(typeHandle);
                if ((td.Attributes & System.Reflection.TypeAttributes.Interface) == 0)
                    continue;
                if (td.GetGenericParameters().Count == 0)
                    continue;
                foreach (var methodHandle in td.GetMethods())
                {
                    var md = reader.GetMethodDefinition(methodHandle);
                    var attrs = md.Attributes;
                    if ((attrs & (System.Reflection.MethodAttributes.Static
                        | System.Reflection.MethodAttributes.Virtual
                        | System.Reflection.MethodAttributes.Abstract)) == 0
                        && md.RelativeVirtualAddress != 0)
                    {
                        return true;
                    }
                }
            }
        }
        catch (BadImageFormatException) { }
        return false;
    }

    static void CollectCandidates(IEnumerable<Mono.Cecil.TypeDefinition> types, HashSet<MethodDefinition> candidates)
    {
        foreach (var type in types)
        {
            if (type.IsInterface && type.HasGenericParameters)
            {
                foreach (var method in type.Methods)
                {
                    if (method.HasThis && !method.IsStatic && !method.IsVirtual && !method.IsAbstract && method.HasBody)
                        candidates.Add(method);
                }
            }
            if (type.HasNestedTypes)
                CollectCandidates(type.NestedTypes, candidates);
        }
    }

    static void CollectAllBodies(IEnumerable<Mono.Cecil.TypeDefinition> types, List<MethodDefinition> methods)
    {
        foreach (var type in types)
        {
            foreach (var method in type.Methods)
            {
                if (method.HasBody)
                    methods.Add(method);
            }
            if (type.HasNestedTypes)
                CollectAllBodies(type.NestedTypes, methods);
        }
    }

    static MethodDefinition? ResolveLocalCandidate(
        MethodReference? mr,
        ModuleDefinition module,
        HashSet<MethodDefinition> candidates)
    {
        if (mr == null)
            return null;
        if (mr is GenericInstanceMethod gim)
            mr = gim.ElementMethod;
        var declaring = mr.DeclaringType?.GetElementType();
        if (declaring == null || !ReferenceEquals(declaring.Scope, module))
            return null;
        var resolved = mr.Resolve();
        return resolved != null && candidates.Contains(resolved) ? resolved : null;
    }

    static void WidenShortBranches(Mono.Cecil.Cil.MethodBody body)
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
