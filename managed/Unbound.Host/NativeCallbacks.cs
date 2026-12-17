using System;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Unbound.Host;

/// <summary>
/// Under Mono a native callback made from a delegate to a static method stays valid after the
/// delegate is collected (the thunk belongs to the method), and plugins rely on it: Firebase passes
/// <c>SetLogFunction(LogMessageFromCallback)</c> a temporary delegate. .NET frees the thunk with the
/// delegate, so every P/Invoke taking a delegate gets a managed wrapper that roots the delegates
/// it passes before calling the native entry point (kept as <c>&lt;name&gt;__native</c>).
/// Mono also marshals a delegate of a generic type (<c>Action&lt;string, int&gt;</c>), which .NET
/// refuses (tests/projects/pluginbundle `callback.pinvoke`): such a parameter reaches the native
/// entry point as the callback pointer
/// <see cref="Unbound.MonoMarshal.ToNative"/> makes of it.
/// </summary>
static class NativeCallbacks
{
    internal static byte[] KeepAlive(byte[] image)
    {
        if (!HasPInvokes(image)) return image;
        using var input = new MemoryStream(image);
        using var assembly = AccessChecks.Read(input);
        var module = assembly.MainModule;
        MethodReference? keep = null, toNative = null;
        bool changed = false;
        foreach (var type in module.GetTypes().ToList())
        {
            foreach (var method in type.Methods.ToList())
            {
                if (!method.IsPInvokeImpl || !method.Parameters.Any(p => IsDelegate(p.ParameterType))) continue;
                keep ??= module.ImportReference(typeof(Unbound.NativeCallbackRoots).GetMethod(nameof(Unbound.NativeCallbackRoots.KeepCanonical))!);
                toNative ??= module.ImportReference(typeof(Unbound.MonoMarshal).GetMethod(nameof(Unbound.MonoMarshal.ToNative))!);
                Wrap(type, method, keep, toNative);
                changed = true;
            }
        }
        if (!changed) return image;
        var rewritten = AccessChecks.WriteOrOriginal(assembly, image);
        if (!ReferenceEquals(rewritten, image))
        {
            var dump = Environment.GetEnvironmentVariable("UNBOUND_DUMP_REWRITTEN");
            if (!string.IsNullOrEmpty(dump)) File.WriteAllBytes(Path.Combine(dump, assembly.Name.Name + ".dll"), rewritten);
        }
        return rewritten;
    }

    static bool HasPInvokes(byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image));
        if (!pe.HasMetadata) return false;
        return pe.GetMetadataReader().GetTableRowCount(TableIndex.ImplMap) > 0;
    }

    static bool IsDelegate(Mono.Cecil.TypeReference type)
    {
        if (type.IsByReference || type.IsArray || type.IsPointer || type.IsPinned) return false;
        try
        {
            var definition = type.Resolve();
            return definition?.BaseType?.FullName == "System.MulticastDelegate";
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>A parameter of a generic delegate type passed by value.</summary>
    static bool IsGenericDelegate(Mono.Cecil.TypeReference type) => type is GenericInstanceType && IsDelegate(type);

    /// <summary>Moves the P/Invoke to a new method and makes the original a managed wrapper.</summary>
    static void Wrap(Mono.Cecil.TypeDefinition type, Mono.Cecil.MethodDefinition method, MethodReference keep, MethodReference toNative)
    {
        var native = new Mono.Cecil.MethodDefinition(method.Name + "__native", method.Attributes, method.ReturnType)
        {
            ImplAttributes = method.ImplAttributes,
            PInvokeInfo = method.PInvokeInfo,
            IsPInvokeImpl = true,
        };
        native.MethodReturnType.MarshalInfo = method.MethodReturnType.MarshalInfo;
        foreach (var p in method.Parameters)
        {
            bool generic = IsGenericDelegate(p.ParameterType);
            var copy = new ParameterDefinition(p.Name, generic ? p.Attributes & ~ParameterAttributes.HasFieldMarshal : p.Attributes,
                generic ? type.Module.TypeSystem.IntPtr : p.ParameterType);
            if (p.HasMarshalInfo && !generic) copy.MarshalInfo = p.MarshalInfo;
            native.Parameters.Add(copy);
        }
        native.IsPrivate = true;
        type.Methods.Add(native);

        // Cecil's PInvokeInfo setter sets the flag again: clear the info first.
        method.PInvokeInfo = null;
        method.IsPInvokeImpl = false;
        method.ImplAttributes = Mono.Cecil.MethodImplAttributes.IL | Mono.Cecil.MethodImplAttributes.Managed;
        method.MethodReturnType.MarshalInfo = null;
        foreach (var p in method.Parameters)
        {
            p.MarshalInfo = null;
            p.HasFieldMarshal = false;
        }
        method.Body = new Mono.Cecil.Cil.MethodBody(method);
        var il = method.Body.GetILProcessor();
        foreach (var p in method.Parameters)
        {
            il.Emit(OpCodes.Ldarg, p);
            if (IsGenericDelegate(p.ParameterType))
            {
                // ToNative roots the delegate it makes the pointer of.
                il.Emit(OpCodes.Call, toNative);
            }
            else if (IsDelegate(p.ParameterType))
            {
                il.Emit(OpCodes.Call, keep);
                il.Emit(OpCodes.Castclass, p.ParameterType);
            }
        }
        il.Emit(OpCodes.Call, native);
        il.Emit(OpCodes.Ret);
    }
}
