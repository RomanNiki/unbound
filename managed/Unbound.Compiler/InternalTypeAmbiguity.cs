using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Unbound.Compiler;

/// <summary>
/// Resolves <c>CS0104</c> ambiguities when an unqualified type name matches both a unique public
/// type and one or more non-public (<c>internal</c>) types from referenced Unity engine assemblies
/// (<c>UnityEngine*</c> / <c>UnityEditor*</c>).
///
/// Unbound ships one merged engine assembly per Unity minor family (with the union of that
/// family's <c>InternalsVisibleTo</c> attributes). Packages authored against an earlier patch
/// release in the same family can therefore see an <c>internal</c> engine type that was not
/// visible when the package was compiled against its original patch. Rewriting only those
/// ambiguous references in memory to the unique public candidate keeps authored files untouched
/// while leaving all real public-vs-public, self-assembly, and user-assembly ambiguities failing
/// as usual.
/// </summary>
static class InternalTypeAmbiguity
{
    static bool IsAmbiguousTypeError(Diagnostic d) =>
        d.Severity == DiagnosticSeverity.Error && d.Id == "CS0104" && d.Location.IsInSource;

    static bool IsEngineAssembly(IAssemblySymbol? assembly)
    {
        if (assembly == null) return false;
        var name = assembly.Name;
        return name is "UnityEngine" or "UnityEditor"
            || name.StartsWith("UnityEngine.", StringComparison.Ordinal)
            || name.StartsWith("UnityEditor.", StringComparison.Ordinal);
    }

    static bool IsEffectivelyPublic(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? cur = type; cur != null; cur = cur.ContainingType)
            if (cur.DeclaredAccessibility != Accessibility.Public)
                return false;
        return true;
    }

    static bool IsNonPublicReferencedEngineType(INamedTypeSymbol type, IAssemblySymbol currentAssembly) =>
        !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, currentAssembly)
        && !IsEffectivelyPublic(type)
        && IsEngineAssembly(type.ContainingAssembly);

    /// <summary>Returns a rewritten compilation with unambiguous public types qualified where
    /// <c>CS0104</c> was caused solely by non-public referenced engine types, or <c>null</c> if no
    /// such ambiguity applies.</summary>
    public static CSharpCompilation? Resolve(CSharpCompilation compilation, IEnumerable<Diagnostic> diagnostics)
    {
        var errors = diagnostics.Where(IsAmbiguousTypeError).ToList();
        if (errors.Count == 0) return null;

        var currentAssembly = compilation.Assembly;
        var updated = compilation;
        foreach (var file in errors.GroupBy(e => e.Location.SourceTree!))
        {
            var tree = file.Key;
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();
            var replacements = new Dictionary<SyntaxNode, INamedTypeSymbol>();

            foreach (var error in file)
            {
                if (root.FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true) is not SimpleNameSyntax name)
                    continue;
                if (name.Parent is QualifiedNameSyntax q && q.Right == name) continue;
                if (name.Parent is MemberAccessExpressionSyntax m && m.Name == name) continue;
                if (name.Parent is AliasQualifiedNameSyntax a && a.Name == name) continue;

                var info = model.GetSymbolInfo(name);
                if (info.CandidateReason != CandidateReason.Ambiguous || info.CandidateSymbols.Length < 2)
                    continue;

                INamedTypeSymbol? uniquePublic = null;
                bool sawNonPublicEngine = false;
                bool valid = true;

                foreach (var candidate in info.CandidateSymbols)
                {
                    if (candidate is not INamedTypeSymbol type)
                    {
                        valid = false;
                        break;
                    }
                    if (IsNonPublicReferencedEngineType(type, currentAssembly))
                    {
                        sawNonPublicEngine = true;
                        continue;
                    }
                    if (!IsEffectivelyPublic(type) || uniquePublic != null)
                    {
                        valid = false;
                        break;
                    }
                    uniquePublic = type;
                }

                if (!valid || !sawNonPublicEngine || uniquePublic == null)
                    continue;

                replacements[name] = uniquePublic;
            }

            if (replacements.Count == 0) continue;
            // Use Roslyn's bottom-up `current` node so nested ambiguous type arguments (e.g.
            // `Wrapper<RecordInfo>`) retain their inner rewrites when the outer name is qualified.
            var rewritten = root.ReplaceNodes(
                replacements.Keys,
                (original, current) => BuildQualifiedName(replacements[original], (SimpleNameSyntax)current).WithTriviaFrom(current));
            updated = updated.ReplaceSyntaxTree(tree, tree.WithRootAndOptions(rewritten, tree.Options));
        }

        return ReferenceEquals(updated, compilation) ? null : updated;
    }

    static NameSyntax BuildQualifiedName(INamedTypeSymbol type, SimpleNameSyntax current)
    {
        SimpleNameSyntax leaf = current is GenericNameSyntax generic
            ? SyntaxFactory.GenericName(SyntaxFactory.Identifier(type.Name), generic.TypeArgumentList)
            : SyntaxFactory.IdentifierName(type.Name);

        if (type.ContainingType != null)
        {
            var container = SyntaxFactory.ParseName(type.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            return SyntaxFactory.QualifiedName(container, leaf);
        }

        if (type.ContainingNamespace == null || type.ContainingNamespace.IsGlobalNamespace)
        {
            return SyntaxFactory.AliasQualifiedName(
                SyntaxFactory.IdentifierName(SyntaxFactory.Token(SyntaxKind.GlobalKeyword)),
                leaf);
        }

        var ns = SyntaxFactory.ParseName(type.ContainingNamespace.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        return SyntaxFactory.QualifiedName(ns, leaf);
    }
}
