using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Unbound.Compiler;

/// <summary>
/// Sound two-level define-sensitivity cache for multi-assembly target switches (e.g. Standalone
/// &lt;-&gt; Android). An assembly's compiled output depends only on preprocessor defines that are
/// either evaluated in its <c>#if</c>/<c>#elif</c> directives (including generated trees) or named
/// in <see cref="System.Diagnostics.ConditionalAttribute"/> declarations in the assembly or any of
/// its references. When none of those sensitive defines change truth value across targets and all
/// other inputs (sources, references, options, analyzers) are identical, the previously emitted
/// artifacts are reused directly without invoking Roslyn.
/// </summary>
internal static class DefineSensitivityCache
{
    const int MaxEntriesPerBaseKey = 16;

    static readonly HashSet<string> s_KnownDefineIndependentAnalyzers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Unity.SourceGenerators.dll",
        "Unity.Properties.SourceGenerator.dll",
        "Unity.UIToolkit.SourceGenerator.dll",
    };

    internal sealed class Entry
    {
        public string Key { get; set; } = "";
        public string ActiveHash { get; set; } = "";
        public string[] SensitiveSymbols { get; set; } = Array.Empty<string>();
    }

    internal sealed class IndexFile
    {
        public int Version { get; set; } = 1;
        public List<Entry> Entries { get; set; } = new();
    }

    /// <summary>Returns whether <paramref name="spec"/> is eligible for define-sensitivity cache
    /// lookup/recording. Assemblies with custom/unknown Roslyn source generators fall back to exact
    /// full-define keys so a generator that inspects <c>ParseOptions.PreprocessorSymbolNames</c>
    /// can never receive a stale hit.</summary>
    internal static bool IsEligible(AssemblySpec spec, CompileRequest request) =>
        spec.Analyzers.Count == 0 && AreRequestAnalyzersEligible(request.Analyzers);

    internal static bool AreRequestAnalyzersEligible(IReadOnlyList<string> analyzers)
    {
        for (int i = 0; i < analyzers.Count; i++)
        {
            var fileName = Path.GetFileName(analyzers[i]);
            if (!s_KnownDefineIndependentAnalyzers.Contains(fileName))
                return false;
        }
        return true;
    }

    internal static string IndexPath(string assemblyCacheDir, string baseKey) =>
        Path.Combine(assemblyCacheDir, baseKey + ".define-index.json");

    /// <summary>Computes a deterministic hash over the sorted intersection of
    /// <paramref name="sensitiveSymbols"/> and <paramref name="activeDefines"/>.</summary>
    internal static string HashActiveSubset(string[] sensitiveSymbols, HashSet<string> activeDefines)
    {
        if (sensitiveSymbols.Length == 0 || activeDefines.Count == 0)
            return "";
        StringBuilder? sb = null;
        for (int i = 0; i < sensitiveSymbols.Length; i++)
        {
            var sym = sensitiveSymbols[i];
            if (activeDefines.Contains(sym))
            {
                sb ??= new StringBuilder();
                sb.Append(sym).Append(';');
            }
        }
        if (sb == null) return "";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).Substring(0, 32);
    }

    /// <summary>Looks up a matching cached full build key in <paramref name="indexPath"/> whose
    /// recorded sensitive defines evaluate identically under <paramref name="activeDefines"/>.</summary>
    internal static string? TryLookup(string indexPath, HashSet<string> activeDefines)
    {
        if (!File.Exists(indexPath))
            return null;
        IndexFile? index;
        try
        {
            index = JsonSerializer.Deserialize<IndexFile>(File.ReadAllBytes(indexPath));
        }
        catch (Exception e) when (e is JsonException || e is IOException || e is UnauthorizedAccessException)
        {
            return null;
        }
        if (index == null || index.Version != 1 || index.Entries.Count == 0)
            return null;
        foreach (var entry in index.Entries)
        {
            if (string.IsNullOrEmpty(entry.Key)) continue;
            var actual = HashActiveSubset(entry.SensitiveSymbols ?? Array.Empty<string>(), activeDefines);
            if (string.Equals(actual, entry.ActiveHash, StringComparison.Ordinal))
                return entry.Key;
        }
        return null;
    }

    /// <summary>Atomically records or updates the entry for <paramref name="key"/> in
    /// <paramref name="indexPath"/>.</summary>
    internal static void Record(string indexPath, string key, string[] sensitiveSymbols, HashSet<string> activeDefines)
    {
        var activeHash = HashActiveSubset(sensitiveSymbols, activeDefines);
        IndexFile index;
        try
        {
            index = File.Exists(indexPath)
                ? JsonSerializer.Deserialize<IndexFile>(File.ReadAllBytes(indexPath)) ?? new IndexFile()
                : new IndexFile();
            if (index.Version != 1)
                index = new IndexFile();
        }
        catch (Exception e) when (e is JsonException || e is IOException || e is UnauthorizedAccessException)
        {
            index = new IndexFile();
        }

        // Deduplicate by (ActiveHash, SensitiveSymbols) so repeated writes for the same branch
        // configuration replace the previous key without growing unboundedly.
        int existingIdx = -1;
        for (int i = 0; i < index.Entries.Count; i++)
        {
            var e = index.Entries[i];
            if (string.Equals(e.Key, key, StringComparison.Ordinal)
                || (string.Equals(e.ActiveHash, activeHash, StringComparison.Ordinal)
                    && e.SensitiveSymbols.AsSpan().SequenceEqual(sensitiveSymbols)))
            {
                existingIdx = i;
                break;
            }
        }
        var updated = new Entry
        {
            Key = key,
            ActiveHash = activeHash,
            SensitiveSymbols = sensitiveSymbols,
        };
        if (existingIdx >= 0)
            index.Entries[existingIdx] = updated;
        else
        {
            if (index.Entries.Count >= MaxEntriesPerBaseKey)
                index.Entries.RemoveAt(0);
            index.Entries.Add(updated);
        }

        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(index);
            var temp = indexPath + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, indexPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Extracts every preprocessor identifier evaluated by an active <c>#if</c> or
    /// <c>#elif</c> directive across all syntax trees of <paramref name="compilation"/>.</summary>
    internal static void CollectPreprocessorSymbols(CSharpCompilation compilation, HashSet<string> sink)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            var root = tree.GetRoot();
            if (!root.ContainsDirectives)
                continue;
            foreach (var trivia in root.DescendantTrivia(descendIntoChildren: static n => n.ContainsDirectives, descendIntoTrivia: false))
            {
                if (!trivia.IsDirective)
                    continue;
                ExpressionSyntax? condition = trivia.GetStructure() switch
                {
                    IfDirectiveTriviaSyntax ifDir when ifDir.IsActive => ifDir.Condition,
                    ElifDirectiveTriviaSyntax elifDir when elifDir.IsActive => elifDir.Condition,
                    _ => null,
                };
                if (condition == null)
                    continue;
                CollectIdentifiers(condition, sink);
            }
        }
    }

    static void CollectIdentifiers(ExpressionSyntax expression, HashSet<string> sink)
    {
        switch (expression)
        {
            case IdentifierNameSyntax id:
                var text = id.Identifier.ValueText;
                if (!string.IsNullOrEmpty(text))
                    sink.Add(text);
                break;
            case PrefixUnaryExpressionSyntax unary:
                CollectIdentifiers(unary.Operand, sink);
                break;
            case BinaryExpressionSyntax binary:
                CollectIdentifiers(binary.Left, sink);
                CollectIdentifiers(binary.Right, sink);
                break;
            case ParenthesizedExpressionSyntax paren:
                CollectIdentifiers(paren.Expression, sink);
                break;
            default:
                foreach (var node in expression.DescendantNodesAndSelf())
                {
                    if (node is IdentifierNameSyntax nested && !string.IsNullOrEmpty(nested.Identifier.ValueText))
                        sink.Add(nested.Identifier.ValueText);
                }
                break;
        }
    }

    internal readonly record struct PeMetadataHints(
        ImmutableArray<string> ConditionalSymbols,
        bool DefinesDerivedPropertyBagAttribute,
        bool DefinesDerivedUxmlAttribute);

    /// <summary>Scans a PE file on disk for <see cref="System.Diagnostics.ConditionalAttribute"/>
    /// define strings and any custom attribute types deriving from built-in Unity source-generator
    /// attributes without loading the assembly into any ALC.</summary>
    internal static PeMetadataHints ScanMetadataHintsFromFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var peReader = new PEReader(stream);
            return ScanMetadataHints(peReader);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is BadImageFormatException)
        {
            return new PeMetadataHints(ImmutableArray<string>.Empty, false, false);
        }
    }

    /// <summary>Scans a PE file on disk for every <see cref="System.Diagnostics.ConditionalAttribute"/>
    /// define string declared inside it without loading the assembly into any ALC.</summary>
    internal static ImmutableArray<string> ScanConditionalSymbolsFromFile(string path) =>
        ScanMetadataHintsFromFile(path).ConditionalSymbols;

    /// <summary>Scans an in-memory PE stream (leaving it open) for <see cref="System.Diagnostics.ConditionalAttribute"/>
    /// define names and derived Unity source-generator attributes.</summary>
    internal static PeMetadataHints ScanMetadataHintsFromStream(Stream peStream)
    {
        try
        {
            peStream.Position = 0;
            using var peReader = new PEReader(peStream, PEStreamOptions.LeaveOpen);
            return ScanMetadataHints(peReader);
        }
        catch (BadImageFormatException)
        {
            return new PeMetadataHints(ImmutableArray<string>.Empty, false, false);
        }
    }

    /// <summary>Scans an in-memory PE stream (leaving it open) for every
    /// <see cref="System.Diagnostics.ConditionalAttribute"/> define string declared inside it.</summary>
    internal static ImmutableArray<string> ScanConditionalSymbolsFromStream(Stream peStream)
    {
        try
        {
            peStream.Position = 0;
            using var peReader = new PEReader(peStream, PEStreamOptions.LeaveOpen);
            return ScanConditionalSymbols(peReader);
        }
        catch (BadImageFormatException)
        {
            return ImmutableArray<string>.Empty;
        }
    }

    static PeMetadataHints ScanMetadataHints(PEReader peReader)
    {
        if (!peReader.HasMetadata)
            return new PeMetadataHints(ImmutableArray<string>.Empty, false, false);
        var reader = peReader.GetMetadataReader();
        var conditionals = ScanConditionalSymbols(reader);
        bool derivedPropBag = false;
        bool derivedUxml = false;
        foreach (var handle in reader.TypeDefinitions)
        {
            var typeDef = reader.GetTypeDefinition(handle);
            var baseType = typeDef.BaseType;
            if (baseType.IsNil) continue;
            StringHandle baseNameHandle;
            StringHandle baseNsHandle;
            if (baseType.Kind == HandleKind.TypeReference)
            {
                var tr = reader.GetTypeReference((TypeReferenceHandle)baseType);
                baseNameHandle = tr.Name;
                baseNsHandle = tr.Namespace;
            }
            else if (baseType.Kind == HandleKind.TypeDefinition)
            {
                var td = reader.GetTypeDefinition((TypeDefinitionHandle)baseType);
                baseNameHandle = td.Name;
                baseNsHandle = td.Namespace;
            }
            else
            {
                continue;
            }
            if (!derivedPropBag && reader.StringComparer.Equals(baseNsHandle, "Unity.Properties"))
            {
                var baseName = reader.GetString(baseNameHandle);
                if (baseName.StartsWith("GeneratePropertyBag", StringComparison.Ordinal))
                    derivedPropBag = true;
            }
            else if (!derivedUxml && reader.StringComparer.Equals(baseNsHandle, "UnityEngine.UIElements"))
            {
                var baseName = reader.GetString(baseNameHandle);
                if (baseName.StartsWith("Uxml", StringComparison.Ordinal)
                    && baseName.EndsWith("Attribute", StringComparison.Ordinal))
                    derivedUxml = true;
            }
            if (derivedPropBag && derivedUxml) break;
        }
        return new PeMetadataHints(conditionals, derivedPropBag, derivedUxml);
    }

    static ImmutableArray<string> ScanConditionalSymbols(PEReader peReader)
    {
        if (!peReader.HasMetadata)
            return ImmutableArray<string>.Empty;
        return ScanConditionalSymbols(peReader.GetMetadataReader());
    }

    static ImmutableArray<string> ScanConditionalSymbols(MetadataReader reader)
    {
        HashSet<string>? defines = null;
        foreach (var handle in reader.CustomAttributes)
        {
            var attr = reader.GetCustomAttribute(handle);
            if (!IsConditionalAttributeCtor(reader, attr.Constructor))
                continue;
            try
            {
                var blob = reader.GetBlobReader(attr.Value);
                if (blob.RemainingBytes < 2 || blob.ReadUInt16() != 0x0001)
                    continue;
                var define = blob.ReadSerializedString();
                if (!string.IsNullOrEmpty(define))
                {
                    defines ??= new HashSet<string>(StringComparer.Ordinal);
                    defines.Add(define);
                }
            }
            catch (BadImageFormatException)
            {
            }
        }
        if (defines == null || defines.Count == 0)
            return ImmutableArray<string>.Empty;
        var arr = defines.ToArray();
        Array.Sort(arr, StringComparer.Ordinal);
        return ImmutableArray.Create(arr);
    }

    static bool IsConditionalAttributeCtor(MetadataReader reader, EntityHandle ctorHandle)
    {
        switch (ctorHandle.Kind)
        {
            case HandleKind.MemberReference:
            {
                var memberRef = reader.GetMemberReference((MemberReferenceHandle)ctorHandle);
                if (memberRef.Parent.Kind == HandleKind.TypeReference)
                {
                    var typeRef = reader.GetTypeReference((TypeReferenceHandle)memberRef.Parent);
                    return reader.StringComparer.Equals(typeRef.Name, "ConditionalAttribute")
                        && reader.StringComparer.Equals(typeRef.Namespace, "System.Diagnostics");
                }
                if (memberRef.Parent.Kind == HandleKind.TypeDefinition)
                {
                    var typeDef = reader.GetTypeDefinition((TypeDefinitionHandle)memberRef.Parent);
                    return reader.StringComparer.Equals(typeDef.Name, "ConditionalAttribute")
                        && reader.StringComparer.Equals(typeDef.Namespace, "System.Diagnostics");
                }
                return false;
            }
            case HandleKind.MethodDefinition:
            {
                var methodDef = reader.GetMethodDefinition((MethodDefinitionHandle)ctorHandle);
                var typeDef = reader.GetTypeDefinition(methodDef.GetDeclaringType());
                return reader.StringComparer.Equals(typeDef.Name, "ConditionalAttribute")
                    && reader.StringComparer.Equals(typeDef.Namespace, "System.Diagnostics");
            }
            default:
                return false;
        }
    }
}
