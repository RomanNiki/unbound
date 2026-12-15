using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using CustomAttribute = Mono.Cecil.CustomAttribute;
using GenericParameter = Mono.Cecil.GenericParameter;
using GenericParameterConstraint = Mono.Cecil.GenericParameterConstraint;
using MethodReference = Mono.Cecil.MethodReference;
using TypeDefinition = Mono.Cecil.TypeDefinition;
using TypeReference = Mono.Cecil.TypeReference;
using TypeSpecification = Mono.Cecil.TypeSpecification;

namespace Unbound.Host;

/// <summary>
/// Relaxes phantom cross-generic-parameter constraints (<c>where T : U</c> where <c>U</c> is
/// another generic parameter of the same declaring type and is not referenced as a member/type
/// target in the declaring type's inheritance, fields, or method signatures/bodies).
///
/// Under Mono (Unity's scripting runtime), partially-open instantiations such as
/// <c>typeof(Wrapper&lt;,,&gt;).MakeGenericType(concreteA, concreteB, openT)</c> succeed even when
/// <c>openT</c> is constrained by <c>U</c>. CoreCLR rejects those instantiations with
/// <see cref="TypeLoadException"/> because the open parameter <c>openT</c> does not statically
/// satisfy the substituted concrete type <c>concreteB</c>.
///
/// Removing the cross-parameter constraint from metadata (while propagating any concrete
/// constraints of <c>U</c> onto <c>T</c> so base-class constraints remain satisfied) and recording
/// <see cref="Unbound.RelaxedGenericConstraintAttribute"/> on the declaring type lets CoreCLR
/// build the partially-open type while <see cref="Unbound.MonoGenericConstraints.GetGenericParameterConstraints"/>
/// restores the original constraint for reflection callers.
/// </summary>
static class GenericConstraints
{
    static readonly System.Reflection.ConstructorInfo s_AttrCtor =
        typeof(Unbound.RelaxedGenericConstraintAttribute).GetConstructor(new[] { typeof(int), typeof(int), typeof(Type[]) })!;

    internal static byte[] Relax(byte[] image)
    {
        if (!HasTypeSpecGenericConstraint(image)) return image;
        try
        {
            using var input = new MemoryStream(image);
            using var assembly = AccessChecks.Read(input);
            var module = assembly.MainModule;
            bool changed = false;
            MethodReference? attrCtor = null;
            TypeReference? intType = null;
            TypeReference? typeType = null;
            TypeReference? typeArrayType = null;

            // Track relaxed (type, gpPos, otherPos) so nested types inheriting an unrelaxed
            // enclosing generic parameter do not relax it independently.
            var relaxedOnType = new Dictionary<TypeDefinition, HashSet<(int, int)>>();

            foreach (var type in module.GetTypes())
            {
                if (!type.HasGenericParameters || type.GenericParameters.Count < 2) continue;

                int inheritedCount = type.IsNested && type.DeclaringType != null
                    ? type.DeclaringType.GenericParameters.Count
                    : 0;

                for (int gpIdx = 0; gpIdx < type.GenericParameters.Count; gpIdx++)
                {
                    var gp = type.GenericParameters[gpIdx];
                    if (!gp.HasConstraints) continue;

                    List<(GenericParameterConstraint Constraint, GenericParameter Other)>? toRelax = null;
                    for (int cIdx = 0; cIdx < gp.Constraints.Count; cIdx++)
                    {
                        var constraint = gp.Constraints[cIdx];
                        if (constraint.ConstraintType is GenericParameter other
                            && ReferenceEquals(other.Owner, type)
                            && other.Position != gp.Position)
                        {
                            // For a generic parameter inherited from an enclosing type, relax only if
                            // the enclosing type itself relaxed the exact same constraint pair.
                            if (gp.Position < inheritedCount || other.Position < inheritedCount)
                            {
                                var parent = type.DeclaringType;
                                if (parent == null
                                    || !relaxedOnType.TryGetValue(parent, out var parentRelaxed)
                                    || !parentRelaxed.Contains((gp.Position, other.Position)))
                                    continue;
                            }
                            if (CanSafelyRelax(type, other))
                                (toRelax ??= new List<(GenericParameterConstraint, GenericParameter)>()).Add((constraint, other));
                        }
                    }

                    if (toRelax == null) continue;

                    foreach (var (constraint, other) in toRelax)
                    {
                        // Propagate concrete constraints from `other` onto `gp` so base-type or
                        // interface constraints satisfied transitively through `other` remain valid.
                        var propagated = new List<TypeReference>();
                        if (other.HasConstraints)
                        {
                            foreach (var oc in other.Constraints)
                            {
                                if (oc.ConstraintType is GenericParameter) continue;
                                if (!gp.Constraints.Any(existing => existing.ConstraintType.FullName == oc.ConstraintType.FullName))
                                {
                                    gp.Constraints.Add(new GenericParameterConstraint(oc.ConstraintType));
                                    propagated.Add(oc.ConstraintType);
                                }
                            }
                        }

                        // Note: `where U : new() where T : U` does NOT require `T : new()` in C#/ECMA-335
                        // unless `U : struct` (non-nullable value types implicitly have a default ctor).
                        if (other.HasReferenceTypeConstraint) gp.HasReferenceTypeConstraint = true;
                        if (other.HasNotNullableValueTypeConstraint)
                        {
                            gp.HasNotNullableValueTypeConstraint = true;
                            gp.HasDefaultConstructorConstraint = true;
                        }

                        gp.Constraints.Remove(constraint);

                        if (!relaxedOnType.TryGetValue(type, out var set))
                        {
                            set = new HashSet<(int, int)>();
                            relaxedOnType[type] = set;
                        }
                        set.Add((gp.Position, other.Position));

                        attrCtor ??= module.ImportReference(s_AttrCtor);
                        intType ??= module.TypeSystem.Int32;
                        typeType ??= module.ImportReference(typeof(Type));
                        typeArrayType ??= module.ImportReference(typeof(Type[]));

                        var attr = new CustomAttribute(attrCtor);
                        attr.ConstructorArguments.Add(new CustomAttributeArgument(intType, gp.Position));
                        attr.ConstructorArguments.Add(new CustomAttributeArgument(intType, other.Position));
                        var propArgs = new CustomAttributeArgument[propagated.Count];
                        for (int p = 0; p < propagated.Count; p++)
                            propArgs[p] = new CustomAttributeArgument(typeType, propagated[p]);
                        attr.ConstructorArguments.Add(new CustomAttributeArgument(typeArrayType, propArgs));
                        type.CustomAttributes.Add(attr);
                        changed = true;
                    }
                }
            }

            if (!changed) return image;
            using var output = new MemoryStream();
            AccessChecks.Write(assembly, output);
            return output.ToArray();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[Unbound] cannot relax cross-parameter generic constraints ({e.GetType().Name}: {e.Message})");
            return image;
        }
    }

    /// <summary>Fast metadata-table pre-check: in ECMA-335 a generic parameter constrained by
    /// another generic parameter is encoded as a <see cref="HandleKind.TypeSpecification"/>
    /// constraint whose signature begins with <c>ELEMENT_TYPE_VAR (0x13)</c>. Assemblies without
    /// any such constraint skip Cecil completely.</summary>
    static bool HasTypeSpecGenericConstraint(byte[] image)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            if (!pe.HasMetadata) return false;
            var reader = pe.GetMetadataReader();
            foreach (var th in reader.TypeDefinitions)
            {
                var td = reader.GetTypeDefinition(th);
                var gps = td.GetGenericParameters();
                if (gps.Count < 2) continue;
                foreach (var gph in gps)
                {
                    var gp = reader.GetGenericParameter(gph);
                    foreach (var ch in gp.GetConstraints())
                    {
                        var c = reader.GetGenericParameterConstraint(ch);
                        if (c.Type.Kind != HandleKind.TypeSpecification) continue;
                        var ts = reader.GetTypeSpecification((TypeSpecificationHandle)c.Type);
                        var blob = reader.GetBlobReader(ts.Signature);
                        if (blob.Length > 0 && blob.ReadByte() == 0x13) // ELEMENT_TYPE_VAR
                            return true;
                    }
                }
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    /// <summary>Only relaxes <c>gp : other</c> when <c>other</c> is a phantom constraint parameter:
    /// it has no cross-parameter constraints of its own and is never referenced as a base/interface
    /// type argument, field type, method signature type, or IL value/receiver type inside
    /// <paramref name="type"/> (references to <paramref name="type"/>'s own open generic instance
    /// such as <c>ldfld Foo&lt;A,U,T&gt;::bar</c> or <c>ldtoken</c> are ignored).</summary>
    static bool CanSafelyRelax(TypeDefinition type, GenericParameter other)
    {
        if (other.HasConstraints)
        {
            foreach (var oc in other.Constraints)
            {
                if (oc.ConstraintType is IModifierType)
                    return false;
                if (ReferencesGenericParam(oc.ConstraintType, other.Owner))
                    return false;
            }
        }

        if (type.BaseType != null && ReferencesTargetParam(type.BaseType, other)) return false;
        if (type.HasInterfaces)
        {
            foreach (var iface in type.Interfaces)
                if (ReferencesTargetParam(iface.InterfaceType, other)) return false;
        }
        if (type.HasFields)
        {
            foreach (var field in type.Fields)
                if (ReferencesTargetParam(field.FieldType, other)) return false;
        }
        if (type.HasMethods)
        {
            foreach (var method in type.Methods)
            {
                if (method.HasGenericParameters)
                {
                    foreach (var mgp in method.GenericParameters)
                    {
                        if (!mgp.HasConstraints) continue;
                        foreach (var mc in mgp.Constraints)
                            if (ReferencesTargetParam(mc.ConstraintType, other)) return false;
                    }
                }
                if (ReferencesTargetParam(method.ReturnType, other)) return false;
                if (method.HasParameters)
                {
                    foreach (var p in method.Parameters)
                        if (ReferencesTargetParam(p.ParameterType, other)) return false;
                }
                if (method.HasBody)
                {
                    if (method.Body.HasVariables)
                    {
                        foreach (var v in method.Body.Variables)
                            if (ReferencesTargetParam(v.VariableType, other)) return false;
                    }
                    if (method.Body.HasExceptionHandlers)
                    {
                        foreach (var eh in method.Body.ExceptionHandlers)
                            if (eh.CatchType != null && ReferencesTargetParam(eh.CatchType, other))
                                return false;
                    }
                    foreach (var ins in method.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Ldtoken) continue;
                        if (ins.Operand is TypeReference tr && ReferencesTargetParam(tr, other))
                            return false;
                        if (ins.Operand is MethodReference mr)
                        {
                            if (mr is GenericInstanceMethod gim)
                            {
                                foreach (var ga in gim.GenericArguments)
                                    if (ReferencesTargetParam(ga, other)) return false;
                            }
                            // Ignore member accesses on the identity open generic instantiation of
                            // the declaring type (`Foo<A,U,T>::...`), but check non-identity ones (`Foo<A,U,U>::...`).
                            if (IsIdentitySelfDeclaring(mr.DeclaringType, type)) continue;
                            if (ReferencesTargetParam(mr.DeclaringType, other)) return false;
                        }
                        if (ins.Operand is FieldReference fr)
                        {
                            if (IsIdentitySelfDeclaring(fr.DeclaringType, type)) continue;
                            if (ReferencesTargetParam(fr.DeclaringType, other)) return false;
                        }
                    }
                }
            }
        }
        return true;
    }

    static bool IsIdentitySelfDeclaring(TypeReference tr, TypeDefinition self)
    {
        if (tr is GenericInstanceType git)
        {
            if (git.ElementType.FullName != self.FullName) return false;
            if (git.GenericArguments.Count != self.GenericParameters.Count) return false;
            for (int i = 0; i < git.GenericArguments.Count; i++)
            {
                if (git.GenericArguments[i] is not GenericParameter gp
                    || !ReferenceEquals(gp.Owner, self)
                    || gp.Position != i)
                    return false;
            }
            return true;
        }
        return !self.HasGenericParameters && tr.FullName == self.FullName;
    }

    static bool ReferencesTargetParam(TypeReference? tr, GenericParameter target)
    {
        if (tr == null) return false;
        if (tr is GenericParameter gp)
            return ReferenceEquals(gp.Owner, target.Owner) && gp.Position == target.Position;
        if (tr is TypeSpecification spec)
        {
            if (spec is GenericInstanceType git)
            {
                foreach (var arg in git.GenericArguments)
                    if (ReferencesTargetParam(arg, target)) return true;
            }
            return ReferencesTargetParam(spec.ElementType, target);
        }
        return false;
    }

    static bool ReferencesGenericParam(TypeReference? tr, IGenericParameterProvider owner)
    {
        if (tr == null) return false;
        if (tr is GenericParameter gp) return ReferenceEquals(gp.Owner, owner);
        if (tr is TypeSpecification spec)
        {
            if (spec is GenericInstanceType git)
            {
                foreach (var arg in git.GenericArguments)
                    if (ReferencesGenericParam(arg, owner)) return true;
            }
            return ReferencesGenericParam(spec.ElementType, owner);
        }
        return false;
    }
}
