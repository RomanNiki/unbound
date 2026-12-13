using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Unbound.Compiler;

/// <summary>
/// Single-pass vectorized hints scanned from raw source bytes so compilation can skip expensive
/// allocations and inapplicable built-in source generators without re-reading files.
/// </summary>
[Flags]
internal enum SourceScanHints : byte
{
    None = 0,
    /// <summary>The source bytes contain <c>~</c> (or UTF-16 encoding), so a finalizer may be present.</summary>
    MayContainTilde = 1 << 0,
    /// <summary>The source bytes mention <c>GeneratePropertyBag</c> (or unicode escape / UTF-16), so
    /// <c>Unity.Properties.SourceGenerator</c> may apply.</summary>
    MayUsePropertyBagGenerator = 1 << 1,
    /// <summary>The source bytes mention <c>Uxml</c> (or unicode escape / UTF-16), so
    /// <c>Unity.UIToolkit.SourceGenerator</c> may apply.</summary>
    MayUseUxmlGenerator = 1 << 2,
    All = MayContainTilde | MayUsePropertyBagGenerator | MayUseUxmlGenerator,
}

/// <summary>
/// An exception escaping a finalizer ends a .NET process; Unity 6000.0.71f1's Mono finalizer
/// thread swallows escaping exceptions silently (without terminating or logging to
/// <c>Debug.LogException</c> or <c>Application.logMessageReceivedThreaded</c>), and third-party
/// packages whose finalizers re-enter <c>AtomicSafetyHandle.CheckDeallocateAndThrow</c> rely on
/// that. Finalizer bodies get a try/catch with no line breaks so line numbers (debugging, hot
/// reload) stay as written.
/// </summary>
static class FinalizerGuard
{
    static ReadOnlySpan<byte> PropertyBagPrefix => "GeneratePropertyBag"u8;
    static ReadOnlySpan<byte> UxmlPrefix => "Uxml"u8;
    static ReadOnlySpan<byte> UnicodeEscapeLower => "\\u"u8;
    static ReadOnlySpan<byte> UnicodeEscapeUpper => "\\U"u8;

    /// <summary>Scans raw source bytes once using SIMD <see cref="MemoryExtensions.IndexOf{T}(ReadOnlySpan{T}, T)"/>.
    /// UTF-16 files (by BOM) or files containing unicode identifier escapes (<c>\u</c>/<c>\U</c>)
    /// conservatively enable the generator hints so identifier escaping can never bypass a generator.</summary>
    internal static SourceScanHints ScanSourceBytes(ReadOnlySpan<byte> bytes)
    {
        if ((bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            || (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF))
            return SourceScanHints.All;

        SourceScanHints hints = SourceScanHints.None;
        if (bytes.IndexOf((byte)'~') >= 0)
            hints |= SourceScanHints.MayContainTilde;

        // If any unicode escape exists, conservatively keep both built-in generators enabled so an
        // escaped attribute identifier (e.g. [U\u0078mlElement]) is never skipped.
        if (bytes.IndexOf(UnicodeEscapeLower) >= 0 || bytes.IndexOf(UnicodeEscapeUpper) >= 0)
        {
            hints |= SourceScanHints.MayUsePropertyBagGenerator | SourceScanHints.MayUseUxmlGenerator;
            return hints;
        }

        if (bytes.IndexOf(PropertyBagPrefix) >= 0)
            hints |= SourceScanHints.MayUsePropertyBagGenerator;
        if (bytes.IndexOf(UxmlPrefix) >= 0)
            hints |= SourceScanHints.MayUseUxmlGenerator;
        return hints;
    }

    /// <summary>Verifies on already-parsed syntax trees (walking only declaration headers, skipping
    /// method/property/initializer bodies) whether any attribute or using-alias actually names a
    /// built-in Unity source-generator attribute. Roslyn's lexer has already decoded <c>\uXXXX</c>
    /// escapes into <see cref="SyntaxToken.ValueText"/>, eliminating false positives from unicode
    /// escapes inside string literals or comments while remaining sound for escaped identifiers and
    /// <c>using</c> aliases.</summary>
    internal static (bool HasPropertyBagAttr, bool HasUxmlAttr) ScanParsedTreesForGeneratorAttributes(
        IEnumerable<SyntaxTree> trees,
        bool checkPropertyBag,
        bool checkUxml)
    {
        bool foundPropBag = false;
        bool foundUxml = false;
        if (!checkPropertyBag && !checkUxml) return (false, false);

        foreach (var tree in trees)
        {
            var root = tree.GetRoot();
            foreach (var node in root.DescendantNodes(descendIntoChildren: static n =>
                n is not BlockSyntax
                && n is not ArrowExpressionClauseSyntax
                && n is not EqualsValueClauseSyntax))
            {
                if (node is AttributeSyntax attr)
                {
                    if (NameContains(attr.Name, checkPropertyBag && !foundPropBag, checkUxml && !foundUxml, ref foundPropBag, ref foundUxml))
                        return (true, true);
                }
                else if (node is UsingDirectiveSyntax { Alias: not null, Name: { } usingName })
                {
                    if (NameContains(usingName, checkPropertyBag && !foundPropBag, checkUxml && !foundUxml, ref foundPropBag, ref foundUxml))
                        return (true, true);
                }
                else if (node is BaseTypeSyntax { Type: NameSyntax baseName })
                {
                    if (NameContains(baseName, checkPropertyBag && !foundPropBag, checkUxml && !foundUxml, ref foundPropBag, ref foundUxml))
                        return (true, true);
                }
                if ((!checkPropertyBag || foundPropBag) && (!checkUxml || foundUxml))
                    return (foundPropBag, foundUxml);
            }
        }
        return (foundPropBag, foundUxml);
    }

    static bool NameContains(NameSyntax name, bool checkPropBag, bool checkUxml, ref bool foundPropBag, ref bool foundUxml)
    {
        foreach (var token in name.DescendantTokens())
        {
            if (token.IsKind(SyntaxKind.IdentifierToken))
            {
                var value = token.ValueText;
                if (checkPropBag && !foundPropBag && value.Contains("GeneratePropertyBag", StringComparison.Ordinal))
                    foundPropBag = true;
                if (checkUxml && !foundUxml && value.Contains("Uxml", StringComparison.Ordinal))
                    foundUxml = true;
                if ((!checkPropBag || foundPropBag) && (!checkUxml || foundUxml))
                    return foundPropBag && foundUxml;
            }
        }
        return false;
    }

    internal static SyntaxTree Parse(SourceText text, CSharpParseOptions options, string path, bool? mayContainTilde = null)
    {
        var tree = CSharpSyntaxTree.ParseText(text, options, path);
        if (mayContainTilde == false) return tree;
        if (mayContainTilde == null && !ContainsChar(text, '~')) return tree;
        var finalizers = tree.GetRoot().DescendantNodes().OfType<DestructorDeclarationSyntax>().ToList();
        if (finalizers.Count == 0) return tree;
        var changes = new List<TextChange>();
        foreach (var finalizer in finalizers)
        {
            if (finalizer.Body is { } body)
            {
                changes.Add(new TextChange(new TextSpan(body.OpenBraceToken.Span.End, 0), "try{"));
                changes.Add(new TextChange(new TextSpan(body.CloseBraceToken.SpanStart, 0),
                    "}catch(global::System.Exception){}"));
            }
            else if (finalizer.ExpressionBody is { } arrow)
            {
                // `~C() => expr;` becomes `~C() {try{ expr; }catch(global::System.Exception){}}` on the same line.
                changes.Add(new TextChange(new TextSpan(arrow.ArrowToken.Span.Start, arrow.ArrowToken.Span.Length), "{try{"));
                changes.Add(new TextChange(new TextSpan(finalizer.SemicolonToken.Span.End, 0),
                    "}catch(global::System.Exception){}}"));
            }
        }
        return CSharpSyntaxTree.ParseText(text.WithChanges(changes), options, path);
    }

    static bool ContainsChar(SourceText text, char value)
    {
        int length = text.Length;
        if (length == 0) return false;
        const int ChunkSize = 4096;
        int bufLen = Math.Min(length, ChunkSize);
        char[] pooled = ArrayPool<char>.Shared.Rent(bufLen);
        try
        {
            int pos = 0;
            while (pos < length)
            {
                int count = Math.Min(bufLen, length - pos);
                text.CopyTo(pos, pooled, 0, count);
                if (pooled.AsSpan(0, count).IndexOf(value) >= 0) return true;
                pos += count;
            }
            return false;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(pooled);
        }
    }
}
