using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Mono.Cecil;

namespace Unbound.Host;

/// <summary>
/// Obfuscated precompiled Unity plugins (e.g., Dotfuscator/Confuser output) may nest helper types
/// directly under the special <c>&lt;Module&gt;</c> TypeDef (row 1). Unity's Mono runtime loads
/// such assemblies, whereas CoreCLR rejects them with <see cref="BadImageFormatException"/>
/// ("Enclosing type(s) not found"). Hoisting <c>&lt;Module&gt;</c>-nested types to top-level types
/// preserves their nested children and internal metadata tokens while making the assembly valid
/// for CoreCLR.
/// </summary>
static class ModuleNestedTypes
{
    internal static byte[] Repair(byte[] image)
    {
        if (!HasTypesNestedInModule(image)) return image;
        using var input = new MemoryStream(image);
        using var assembly = AccessChecks.Read(input);
        var module = assembly.MainModule;
        if (module.Types.Count == 0 || module.Types[0].NestedTypes.Count == 0)
            return image;

        var existingTopLevel = new HashSet<(string Namespace, string Name)>();
        for (int i = 1; i < module.Types.Count; i++)
        {
            var top = module.Types[i];
            existingTopLevel.Add((top.Namespace ?? "", top.Name ?? ""));
        }

        var moduleType = module.Types[0];
        var toHoist = new List<Mono.Cecil.TypeDefinition>(moduleType.NestedTypes);
        int suffix = 0;
        foreach (var nested in toHoist)
        {
            moduleType.NestedTypes.Remove(nested);
            nested.Attributes = ToTopLevelVisibility(nested.Attributes);
            string ns = nested.Namespace ?? "";
            string name = nested.Name ?? "";
            if (!existingTopLevel.Add((ns, name)))
            {
                string candidate;
                do
                {
                    candidate = name + "$unbound_" + suffix++;
                }
                while (!existingTopLevel.Add((ns, candidate)));
                nested.Name = candidate;
            }
            module.Types.Add(nested);
        }

        return AccessChecks.WriteOrOriginal(assembly, image);
    }

    static bool HasTypesNestedInModule(byte[] image)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(image));
            if (!pe.HasMetadata) return false;
            var reader = pe.GetMetadataReader();
            foreach (var handle in reader.TypeDefinitions)
            {
                if (MetadataTokens.GetRowNumber(handle) == 1) continue;
                var declaring = reader.GetTypeDefinition(handle).GetDeclaringType();
                if (!declaring.IsNil && MetadataTokens.GetRowNumber(declaring) == 1)
                    return true;
            }
        }
        catch (BadImageFormatException) { }
        return false;
    }

    static TypeAttributes ToTopLevelVisibility(TypeAttributes attributes)
    {
        var vis = attributes & TypeAttributes.VisibilityMask;
        attributes &= ~TypeAttributes.VisibilityMask;
        return attributes | (vis == TypeAttributes.NestedPublic ? TypeAttributes.Public : TypeAttributes.NotPublic);
    }
}
