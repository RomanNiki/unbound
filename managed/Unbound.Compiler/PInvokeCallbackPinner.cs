using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Unbound.Compiler;

/// <summary>
/// NativeAOT iOS compatibility rewriter applied to managed assemblies when
/// <see cref="CompileRequest.PinPinvokeCallbacks"/> is enabled:
/// 1. Pins managed delegate arguments passed to <c>[DllImport]</c> /
///    <c>Marshal.GetFunctionPointerForDelegate</c> so NativeAOT GC never frees reverse-P/Invoke
///    thunks still retained by native iOS SDKs.
/// 2. Rewrites closed generic delegate parameters (<c>Action&lt;...&gt;</c> / <c>Func&lt;...&gt;</c>)
///    in <c>[DllImport]</c> extern methods and <c>Marshal.GetFunctionPointerForDelegate</c> calls
///    through synthesized non-generic <c>[UnmanagedFunctionPointer(CallingConvention.Cdecl)]</c>
///    delegates (avoiding CoreCLR/NativeAOT's generic-delegate marshalling restriction).
/// 3. Preserves NativeAOT struct marshalling metadata for concrete structs referenced via
///    <c>typeof(S)</c> alongside <c>[DllImport]</c> / <c>Marshal.SizeOf</c>.
/// 4. Redirects <c>string.GetHashCode()</c> to deterministic inline <c>__UnboundIos.__Pin.StringHash</c>
///    so Unity packages that persist 32-bit string hashes (e.g. Addressables binary catalogs)
///    match Mono/IL2CPP under .NET 10 NativeAOT.
/// </summary>
internal static class PInvokeCallbackPinner
{
    static readonly SymbolDisplayFormat s_FullTypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    internal static CSharpCompilation Apply(CSharpCompilation compilation, CSharpParseOptions parseOptions)
    {
        var synth = new DelegateSynthesizer();
        List<(SyntaxTree OldTree, SyntaxTree NewTree)>? replacements = null;

        foreach (var tree in compilation.SyntaxTrees)
        {
            var root = tree.GetRoot();
            bool hasInvocations = root.DescendantNodes().OfType<InvocationExpressionSyntax>().Any();
            bool hasExterns = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Any(m => m.Modifiers.Any(SyntaxKind.ExternKeyword));
            if (!hasInvocations && !hasExterns)
                continue;

            bool hasInteropContext = hasExterns
                || root.DescendantNodes().OfType<IdentifierNameSyntax>()
                    .Any(id => id.Identifier.ValueText == "SizeOf" || id.Identifier.ValueText == "DllImport");

            var model = compilation.GetSemanticModel(tree, ignoreAccessibility: false);
            var rewriter = new Rewriter(model, synth, hasInteropContext);
            var rewritten = rewriter.Visit(root);
            if (rewriter.Changed && !ReferenceEquals(rewritten, root))
            {
                replacements ??= new List<(SyntaxTree, SyntaxTree)>();
                replacements.Add((tree, tree.WithRootAndOptions(rewritten, tree.Options)));
            }
        }

        if (replacements == null || replacements.Count == 0)
            return compilation;

        var updated = compilation;
        foreach (var (oldTree, newTree) in replacements)
            updated = updated.ReplaceSyntaxTree(oldTree, newTree);

        var helperTree = CSharpSyntaxTree.ParseText(
            synth.EmitHelperSource(),
            parseOptions,
            path: "__UnboundIosPin.g.cs",
            encoding: Encoding.UTF8);
        updated = updated.AddSyntaxTrees(helperTree);

        // Safety fallback: validate only the helper tree and modified trees so we avoid full-compilation
        // diagnostic scans while guaranteeing the rewrite never introduces compile errors.
        Diagnostic? firstNewError = updated.GetSemanticModel(helperTree).GetDiagnostics()
            .FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        if (firstNewError == null)
        {
            foreach (var (oldTree, newTree) in replacements)
            {
                var err = updated.GetSemanticModel(newTree).GetDiagnostics()
                    .FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
                if (err != null && !compilation.GetSemanticModel(oldTree).GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                {
                    firstNewError = err;
                    break;
                }
            }
        }
        if (firstNewError != null)
        {
            Console.Error.WriteLine($"[Unbound.Compiler] Warning: iOS P/Invoke rewriter rolled back for '{compilation.AssemblyName}': {firstNewError}");
            return compilation;
        }
        return updated;
    }

    sealed class DelegateSynthesizer
    {
        readonly Dictionary<string, (string DelName, string Decl)> _delegates = new(StringComparer.Ordinal);
        readonly Dictionary<string, (string WrapName, string Decl)> _wrappers = new(StringComparer.Ordinal);
        int _nextDelId;
        int _nextWrapId;
        int _nextExternId;

        internal int NextExternId() => _nextExternId++;

        internal bool TryGetOrCreateWrapper(INamedTypeSymbol genericDelegate, out string delTypeFullName, out string wrapMethodName)
        {
            delTypeFullName = "";
            wrapMethodName = "";
            var invoke = genericDelegate.DelegateInvokeMethod;
            if (invoke == null) return false;
            if (!IsAccessibleFromAssemblyRoot(genericDelegate)) return false;

            string retType = invoke.ReturnsVoid ? "void" : invoke.ReturnType.ToDisplayString(s_FullTypeFormat);
            if (!invoke.ReturnsVoid && (invoke.ReturnType is IErrorTypeSymbol || !IsAccessibleFromAssemblyRoot(invoke.ReturnType)))
                return false;

            var paramDecls = new List<string>(invoke.Parameters.Length);
            var lambdaParams = new List<string>(invoke.Parameters.Length);
            var callArgs = new List<string>(invoke.Parameters.Length);
            var sigKey = new StringBuilder();
            sigKey.Append(retType).Append('(');

            for (int i = 0; i < invoke.Parameters.Length; i++)
            {
                var p = invoke.Parameters[i];
                if (p.Type is IErrorTypeSymbol || !IsAccessibleFromAssemblyRoot(p.Type))
                    return false;
                string refPrefix = p.RefKind switch
                {
                    RefKind.Ref => "ref ",
                    RefKind.Out => "out ",
                    RefKind.In => "in ",
                    _ => "",
                };
                string pType = p.Type.ToDisplayString(s_FullTypeFormat);
                if (i > 0) sigKey.Append(',');
                sigKey.Append(refPrefix).Append(pType);
                paramDecls.Add($"{refPrefix}{pType} a{i}");
                lambdaParams.Add($"{refPrefix}{pType} a{i}");
                callArgs.Add($"{refPrefix}a{i}");
            }
            sigKey.Append(')');

            bool hasPtr = (!invoke.ReturnsVoid && invoke.ReturnType is IPointerTypeSymbol)
                || invoke.Parameters.Any(p => p.Type is IPointerTypeSymbol);
            string key = sigKey.ToString();
            if (!_delegates.TryGetValue(key, out var delEntry))
            {
                string delName = $"__Del_{_nextDelId++}";
                string unsafeKw = hasPtr ? "unsafe " : "";
                string decl = $"        [global::System.Runtime.InteropServices.UnmanagedFunctionPointer(global::System.Runtime.InteropServices.CallingConvention.Cdecl)]\n" +
                              $"        internal {unsafeKw}delegate {retType} {delName}({string.Join(", ", paramDecls)});";
                delEntry = (delName, decl);
                _delegates[key] = delEntry;
            }

            delTypeFullName = $"global::__UnboundIos.{delEntry.DelName}";
            string origType = genericDelegate.ToDisplayString(s_FullTypeFormat);
            string wrapKey = $"{origType}=>{delEntry.DelName}";
            if (!_wrappers.TryGetValue(wrapKey, out var wrapEntry))
            {
                string wName = $"__Wrap_{_nextWrapId++}";
                string bodyCall = invoke.ReturnsVoid
                    ? $"({string.Join(", ", lambdaParams)}) => {{ cb({string.Join(", ", callArgs)}); }}"
                    : $"({string.Join(", ", lambdaParams)}) => cb({string.Join(", ", callArgs)})";
                string decl =
                    $"            internal {(hasPtr ? "unsafe " : "")}static {delTypeFullName} {wName}({origType} cb)\n" +
                    $"            {{\n" +
                    $"                if (cb == null) return null;\n" +
                    $"                lock (s_Pinned)\n" +
                    $"                {{\n" +
                    $"                    var key = new WrapKey(cb, typeof({delTypeFullName}));\n" +
                    $"                    if (s_Wrapped.TryGetValue(key, out var existing)) return ({delTypeFullName})existing;\n" +
                    $"                    {delTypeFullName} wrapped = {bodyCall};\n" +
                    $"                    s_Wrapped[key] = wrapped;\n" +
                    $"                    s_Pinned[wrapped] = wrapped;\n" +
                    $"                    return wrapped;\n" +
                    $"                }}\n" +
                    $"            }}";
                wrapEntry = (wName, decl);
                _wrappers[wrapKey] = wrapEntry;
            }
            wrapMethodName = wrapEntry.WrapName;
            return true;
        }

        internal string EmitHelperSource()
        {
            var sb = new StringBuilder(1024);
            sb.AppendLine("namespace __UnboundIos");
            sb.AppendLine("{");
            foreach (var entry in _delegates.Values)
                sb.AppendLine(entry.Decl);
            sb.AppendLine("    internal static class __Pin");
            sb.AppendLine("    {");
            sb.AppendLine("        private readonly struct WrapKey : global::System.IEquatable<WrapKey>");
            sb.AppendLine("        {");
            sb.AppendLine("            private readonly global::System.Delegate _cb;");
            sb.AppendLine("            private readonly global::System.Type _delType;");
            sb.AppendLine("            internal WrapKey(global::System.Delegate cb, global::System.Type delType) { _cb = cb; _delType = delType; }");
            sb.AppendLine("            public bool Equals(WrapKey other) => object.Equals(_cb, other._cb) && _delType == other._delType;");
            sb.AppendLine("            public override bool Equals(object obj) => obj is WrapKey other && Equals(other);");
            sb.AppendLine("            public override int GetHashCode() => (_cb != null ? _cb.GetHashCode() : 0) * 397 ^ (_delType != null ? _delType.GetHashCode() : 0);");
            sb.AppendLine("        }");
            sb.AppendLine("        private sealed class RefEq : global::System.Collections.Generic.IEqualityComparer<global::System.Delegate>");
            sb.AppendLine("        {");
            sb.AppendLine("            internal static readonly RefEq Instance = new RefEq();");
            sb.AppendLine("            public bool Equals(global::System.Delegate x, global::System.Delegate y) => object.ReferenceEquals(x, y);");
            sb.AppendLine("            public int GetHashCode(global::System.Delegate obj) => global::System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);");
            sb.AppendLine("        }");
            sb.AppendLine("        private static readonly global::System.Collections.Generic.Dictionary<global::System.Delegate, global::System.Delegate> s_Pinned =");
            sb.AppendLine("            new global::System.Collections.Generic.Dictionary<global::System.Delegate, global::System.Delegate>();");
            sb.AppendLine("        private static readonly global::System.Collections.Generic.HashSet<global::System.Delegate> s_PinnedByRef =");
            sb.AppendLine("            new global::System.Collections.Generic.HashSet<global::System.Delegate>(RefEq.Instance);");
            sb.AppendLine("        private static readonly global::System.Collections.Generic.Dictionary<WrapKey, global::System.Delegate> s_Wrapped =");
            sb.AppendLine("            new global::System.Collections.Generic.Dictionary<WrapKey, global::System.Delegate>();");
            sb.AppendLine("        internal static volatile bool Never;");
            sb.AppendLine();
            sb.AppendLine("        internal static T Keep<T>(T callback) where T : global::System.Delegate");
            sb.AppendLine("        {");
            sb.AppendLine("            if (callback != null)");
            sb.AppendLine("            {");
            sb.AppendLine("                lock (s_Pinned)");
            sb.AppendLine("                {");
            sb.AppendLine("                    if (s_Pinned.TryGetValue(callback, out var existing))");
            sb.AppendLine("                    {");
            sb.AppendLine("                        if (existing is T typedExisting) return typedExisting;");
            sb.AppendLine("                        s_PinnedByRef.Add(callback);");
            sb.AppendLine("                    }");
            sb.AppendLine("                    else");
            sb.AppendLine("                    {");
            sb.AppendLine("                        s_Pinned[callback] = callback;");
            sb.AppendLine("                    }");
            sb.AppendLine("                }");
            sb.AppendLine("            }");
            sb.AppendLine("            return callback;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        internal static global::System.Type StructType<T>() where T : struct");
            sb.AppendLine("        {");
            sb.AppendLine("            if (Never) global::System.Runtime.InteropServices.Marshal.SizeOf<T>();");
            sb.AppendLine("            return typeof(T);");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        internal static int StringHash(string value)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (value == null) throw new global::System.NullReferenceException();");
            sb.AppendLine("            unchecked");
            sb.AppendLine("            {");
            sb.AppendLine("                int hash1 = 5381;");
            sb.AppendLine("                int hash2 = hash1;");
            sb.AppendLine("                int len = value.Length;");
            sb.AppendLine("                for (int i = 0; i < len; i += 2)");
            sb.AppendLine("                {");
            sb.AppendLine("                    hash1 = ((hash1 << 5) + hash1) ^ value[i];");
            sb.AppendLine("                    if (i + 1 < len)");
            sb.AppendLine("                        hash2 = ((hash2 << 5) + hash2) ^ value[i + 1];");
            sb.AppendLine("                }");
            sb.AppendLine("                return hash1 + (hash2 * 1566083941);");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        internal static int? StringHashNullable(string value) => value == null ? (int?)null : StringHash(value);");
            sb.AppendLine();
            sb.AppendLine("        internal static global::System.Reflection.Assembly LoadAssembly(string assemblyName)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                return global::System.Reflection.Assembly.Load(assemblyName);");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.IO.FileNotFoundException)");
            sb.AppendLine("            {");
            sb.AppendLine("                if (assemblyName != null)");
            sb.AppendLine("                {");
            sb.AppendLine("                    if (assemblyName.StartsWith(\"mscorlib\", global::System.StringComparison.OrdinalIgnoreCase)");
            sb.AppendLine("                        || assemblyName.StartsWith(\"netstandard\", global::System.StringComparison.OrdinalIgnoreCase))");
            sb.AppendLine("                        return typeof(string).Assembly;");
            sb.AppendLine("                    if (assemblyName.StartsWith(\"UnityEngine\", global::System.StringComparison.OrdinalIgnoreCase))");
            sb.AppendLine("                    {");
            sb.AppendLine("                        try { return global::System.Reflection.Assembly.Load(\"UnityEngine.CoreModule\"); }");
            sb.AppendLine("                        catch { }");
            sb.AppendLine("                    }");
            sb.AppendLine("                }");
            sb.AppendLine("                throw;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            foreach (var entry in _wrappers.Values)
            {
                sb.AppendLine();
                sb.AppendLine(entry.Decl);
            }
            sb.AppendLine("    }");
            sb.AppendLine("}");
            return sb.ToString();
        }
    }

    sealed class Rewriter : CSharpSyntaxRewriter
    {
        readonly SemanticModel _model;
        readonly DelegateSynthesizer _synth;
        readonly bool _hasInteropContext;
        internal bool Changed { get; private set; }

        internal Rewriter(SemanticModel model, DelegateSynthesizer synth, bool hasInteropContext)
        {
            _model = model;
            _synth = synth;
            _hasInteropContext = hasInteropContext;
        }

        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            var visited = (ClassDeclarationSyntax)base.VisitClassDeclaration(node)!;
            return RewriteTypeMembers(node, visited, (t, members) => t.WithMembers(members));
        }

        public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax node)
        {
            var visited = (StructDeclarationSyntax)base.VisitStructDeclaration(node)!;
            return RewriteTypeMembers(node, visited, (t, members) => t.WithMembers(members));
        }

        TType RewriteTypeMembers<TType>(
            TType originalNode,
            TType visitedNode,
            Func<TType, SyntaxList<MemberDeclarationSyntax>, TType> withMembers)
            where TType : TypeDeclarationSyntax
        {
            var origMembers = originalNode.Members;
            var visitedMembers = visitedNode.Members;
            if (origMembers.Count != visitedMembers.Count)
                return visitedNode;

            List<MemberDeclarationSyntax>? updated = null;
            for (int i = 0; i < origMembers.Count; i++)
            {
                if (origMembers[i] is MethodDeclarationSyntax origMethod
                    && TryRewriteGenericDllImport(origMethod, out var wrapperMethod, out var renamedExtern))
                {
                    updated ??= visitedMembers.Take(i).ToList();
                    updated.Add(renamedExtern!);
                    updated.Add(wrapperMethod!);
                    Changed = true;
                }
                else if (updated != null)
                {
                    updated.Add(visitedMembers[i]);
                }
            }
            return updated != null ? withMembers(visitedNode, SyntaxFactory.List(updated)) : visitedNode;
        }

        bool TryRewriteGenericDllImport(
            MethodDeclarationSyntax methodDecl,
            out MethodDeclarationSyntax? wrapperMethod,
            out MethodDeclarationSyntax? renamedExtern)
        {
            wrapperMethod = null;
            renamedExtern = null;
            if (!methodDecl.Modifiers.Any(SyntaxKind.ExternKeyword))
                return false;
            var methodSym = _model.GetDeclaredSymbol(methodDecl);
            if (methodSym == null || !IsDllImport(methodSym) || methodSym.IsGenericMethod || methodSym.Parameters.Length == 0)
                return false;

            bool hasGenericDel = false;
            var paramWraps = new (bool IsGenericDel, string DelType, string WrapName)[methodSym.Parameters.Length];
            for (int i = 0; i < methodSym.Parameters.Length; i++)
            {
                var p = methodSym.Parameters[i];
                if (p.RefKind == RefKind.None && !p.IsParams && IsClosedGenericDelegate(p.Type, out var namedDel))
                {
                    if (!_synth.TryGetOrCreateWrapper(namedDel!, out string delType, out string wrapName))
                        return false;
                    paramWraps[i] = (true, delType, wrapName);
                    hasGenericDel = true;
                }
            }
            if (!hasGenericDel)
                return false;

            string origName = methodDecl.Identifier.ValueText;
            string externName = $"__UnboundExtern_{origName}_{_synth.NextExternId()}";

            // Build rewritten extern method with non-generic delegate types and explicit EntryPoint.
            var newExternParams = new List<ParameterSyntax>(methodDecl.ParameterList.Parameters.Count);
            var forwardArgs = new List<ArgumentSyntax>(methodDecl.ParameterList.Parameters.Count);
            for (int i = 0; i < methodDecl.ParameterList.Parameters.Count; i++)
            {
                var ps = methodDecl.ParameterList.Parameters[i];
                var pSym = methodSym.Parameters[i];
                string pName = ps.Identifier.Text;
                if (paramWraps[i].IsGenericDel)
                {
                    var newType = SyntaxFactory.ParseTypeName(paramWraps[i].DelType).WithTriviaFrom(ps.Type!);
                    newExternParams.Add(ps.WithType(newType));
                    forwardArgs.Add(SyntaxFactory.Argument(
                        SyntaxFactory.ParseExpression($"global::__UnboundIos.__Pin.{paramWraps[i].WrapName}({pName})")));
                }
                else
                {
                    newExternParams.Add(ps);
                    ExpressionSyntax argExpr = SyntaxFactory.IdentifierName(pName);
                    if (pSym.RefKind == RefKind.None && !pSym.IsParams && pSym.Type.TypeKind == TypeKind.Delegate && !ContainsTypeParameter(pSym.Type))
                    {
                        string dt = pSym.Type.ToDisplayString(s_FullTypeFormat);
                        argExpr = SyntaxFactory.ParseExpression($"global::__UnboundIos.__Pin.Keep<{dt}>({pName})");
                    }
                    var arg = SyntaxFactory.Argument(argExpr);
                    if (pSym.RefKind == RefKind.Ref)
                        arg = arg.WithRefKindKeyword(SyntaxFactory.Token(SyntaxKind.RefKeyword));
                    else if (pSym.RefKind == RefKind.Out)
                        arg = arg.WithRefKindKeyword(SyntaxFactory.Token(SyntaxKind.OutKeyword));
                    else if (pSym.RefKind == RefKind.In)
                        arg = arg.WithRefKindKeyword(SyntaxFactory.Token(SyntaxKind.InKeyword));
                    forwardArgs.Add(arg);
                }
            }

            var externAttrs = EnsureDllImportEntryPoint(methodDecl.AttributeLists, origName);
            var externModList = new List<SyntaxToken>
            {
                SyntaxFactory.Token(SyntaxKind.PrivateKeyword).WithTrailingTrivia(SyntaxFactory.Space),
                SyntaxFactory.Token(SyntaxKind.StaticKeyword).WithTrailingTrivia(SyntaxFactory.Space),
            };
            if (methodDecl.Modifiers.Any(SyntaxKind.UnsafeKeyword))
                externModList.Add(SyntaxFactory.Token(SyntaxKind.UnsafeKeyword).WithTrailingTrivia(SyntaxFactory.Space));
            externModList.Add(SyntaxFactory.Token(SyntaxKind.ExternKeyword).WithTrailingTrivia(SyntaxFactory.Space));
            var externModifiers = SyntaxFactory.TokenList(externModList);

            renamedExtern = methodDecl
                .WithAttributeLists(externAttrs)
                .WithModifiers(externModifiers)
                .WithIdentifier(SyntaxFactory.Identifier(externName).WithTriviaFrom(methodDecl.Identifier))
                .WithParameterList(methodDecl.ParameterList.WithParameters(SyntaxFactory.SeparatedList(newExternParams)));

            // Build forwarding wrapper keeping the exact original signature & accessibility.
            var wrapperAttrs = RemoveDllImportAttributes(methodDecl.AttributeLists);
            var wrapperModifiers = SyntaxFactory.TokenList(
                methodDecl.Modifiers.Where(m => !m.IsKind(SyntaxKind.ExternKeyword)));
            var callExpr = SyntaxFactory.InvocationExpression(
                SyntaxFactory.IdentifierName(externName),
                SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(forwardArgs)));
            StatementSyntax bodyStmt = methodSym.ReturnsVoid
                ? SyntaxFactory.ExpressionStatement(callExpr)
                : SyntaxFactory.ReturnStatement(callExpr);
            var body = SyntaxFactory.Block(bodyStmt);

            wrapperMethod = methodDecl
                .WithAttributeLists(wrapperAttrs)
                .WithModifiers(wrapperModifiers)
                .WithSemicolonToken(default)
                .WithBody(body);
            return true;
        }

        static SyntaxList<AttributeListSyntax> EnsureDllImportEntryPoint(
            SyntaxList<AttributeListSyntax> lists,
            string originalEntryPoint)
        {
            var newLists = new List<AttributeListSyntax>(lists.Count);
            foreach (var list in lists)
            {
                var newAttrs = new List<AttributeSyntax>(list.Attributes.Count);
                foreach (var attr in list.Attributes)
                {
                    string attrName = attr.Name.ToString();
                    if (attrName.EndsWith("DllImport", StringComparison.Ordinal)
                        || attrName.EndsWith("DllImportAttribute", StringComparison.Ordinal))
                    {
                        bool hasEntryPoint = attr.ArgumentList != null
                            && attr.ArgumentList.Arguments.Any(a => a.NameEquals?.Name.Identifier.ValueText == "EntryPoint");
                        if (!hasEntryPoint && attr.ArgumentList != null)
                        {
                            var epArg = SyntaxFactory.AttributeArgument(
                                SyntaxFactory.NameEquals(SyntaxFactory.IdentifierName("EntryPoint")),
                                null,
                                SyntaxFactory.LiteralExpression(
                                    SyntaxKind.StringLiteralExpression,
                                    SyntaxFactory.Literal(originalEntryPoint)));
                            var updatedArgs = attr.ArgumentList.Arguments.Add(epArg);
                            newAttrs.Add(attr.WithArgumentList(attr.ArgumentList.WithArguments(updatedArgs)));
                            continue;
                        }
                    }
                    newAttrs.Add(attr);
                }
                newLists.Add(list.WithAttributes(SyntaxFactory.SeparatedList(newAttrs)));
            }
            return SyntaxFactory.List(newLists);
        }

        static SyntaxList<AttributeListSyntax> RemoveDllImportAttributes(SyntaxList<AttributeListSyntax> lists)
        {
            var newLists = new List<AttributeListSyntax>(lists.Count);
            foreach (var list in lists)
            {
                var kept = list.Attributes
                    .Where(a =>
                    {
                        string n = a.Name.ToString();
                        return !n.EndsWith("DllImport", StringComparison.Ordinal)
                            && !n.EndsWith("DllImportAttribute", StringComparison.Ordinal);
                    })
                    .ToList();
                if (kept.Count > 0)
                    newLists.Add(list.WithAttributes(SyntaxFactory.SeparatedList(kept)));
            }
            return SyntaxFactory.List(newLists);
        }

        public override SyntaxNode? VisitTypeOfExpression(TypeOfExpressionSyntax node)
        {
            if (!_hasInteropContext)
                return base.VisitTypeOfExpression(node);
            if (node.Ancestors().OfType<AttributeSyntax>().Any())
                return base.VisitTypeOfExpression(node);

            var typeInfo = _model.GetTypeInfo(node.Type);
            if (typeInfo.Type is INamedTypeSymbol named
                && named.TypeKind == TypeKind.Struct
                && !named.IsRefLikeType
                && named.SpecialType == SpecialType.None
                && !named.IsGenericType
                && named.OriginalDefinition.SpecialType == SpecialType.None
                && !ContainsTypeParameter(named)
                && IsAccessibleFromAssemblyRoot(named))
            {
                string fullName = named.ToDisplayString(s_FullTypeFormat);
                Changed = true;
                return SyntaxFactory.ParseExpression($"global::__UnboundIos.__Pin.StructType<{fullName}>()")
                    .WithTriviaFrom(node);
            }
            return base.VisitTypeOfExpression(node);
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var targetMethod = (_model.GetOperation(node) as IInvocationOperation)?.TargetMethod;

            // Redirect `Assembly.Load(string)` through a NativeAOT-safe facade fallback so
            // Unity packages deserializing Mono/facade assembly names (e.g. `mscorlib`,
            // `UnityEngine.AudioModule`) still resolve types under TrimMode=full.
            if (targetMethod != null
                && targetMethod.Name == "Load"
                && targetMethod.IsStatic
                && targetMethod.Parameters.Length == 1
                && targetMethod.Parameters[0].Type.SpecialType == SpecialType.System_String
                && targetMethod.ContainingType?.Name == "Assembly"
                && targetMethod.ContainingNamespace?.ToDisplayString() == "System.Reflection"
                && node.ArgumentList.Arguments.Count == 1
                && node.ArgumentList.Arguments[0].RefKindKeyword.RawKind == 0)
            {
                var visitedArg = (ExpressionSyntax)Visit(node.ArgumentList.Arguments[0].Expression)!;
                Changed = true;
                return SyntaxFactory.ParseExpression(
                        $"global::__UnboundIos.__Pin.LoadAssembly({visitedArg.WithoutTrivia().ToFullString()})")
                    .WithTriviaFrom(node);
            }

            // Redirect `string.GetHashCode()` to deterministic 32-bit Mono/IL2CPP hash.
            if (targetMethod != null
                && targetMethod.Name == "GetHashCode"
                && targetMethod.Parameters.Length == 0
                && targetMethod.ContainingType?.SpecialType == SpecialType.System_String
                && node.Expression is MemberAccessExpressionSyntax ma
                && node.ArgumentList.Arguments.Count == 0)
            {
                var visitedReceiver = (ExpressionSyntax)Visit(ma.Expression)!;
                Changed = true;
                return SyntaxFactory.ParseExpression(
                        $"global::__UnboundIos.__Pin.StringHash({visitedReceiver.WithoutTrivia().ToFullString()})")
                    .WithTriviaFrom(node);
            }

            // Rewrite `Marshal.GetFunctionPointerForDelegate(genericDelegate)` through non-generic delegate.
            if (targetMethod != null
                && IsGetFunctionPointerForDelegate(targetMethod)
                && node.ArgumentList.Arguments.Count == 1)
            {
                var arg0 = node.ArgumentList.Arguments[0];
                if (ShouldPinArgument(targetMethod, arg0, 0, out var delType)
                    && IsClosedGenericDelegate(delType!, out var namedGenDel)
                    && _synth.TryGetOrCreateWrapper(namedGenDel!, out _, out string wrapName))
                {
                    var visitedExpr = (ExpressionSyntax)Visit(arg0.Expression)!;
                    Changed = true;
                    return SyntaxFactory.ParseExpression(
                            $"global::System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(global::__UnboundIos.__Pin.{wrapName}({visitedExpr.WithoutTrivia().ToFullString()}))")
                        .WithTriviaFrom(node);
                }
            }

            bool isPInvoke = targetMethod != null && (IsDllImport(targetMethod) || IsGetFunctionPointerForDelegate(targetMethod));
            if (!isPInvoke || targetMethod == null || node.ArgumentList.Arguments.Count == 0)
                return base.VisitInvocationExpression(node);

            var args = node.ArgumentList.Arguments;
            List<ArgumentSyntax>? newArgs = null;

            for (int i = 0; i < args.Count; i++)
            {
                var arg = args[i];
                var visitedExpr = (ExpressionSyntax)Visit(arg.Expression)!;
                var visitedArg = arg.WithExpression(visitedExpr);

                if (ShouldPinArgument(targetMethod, arg, i, out var delegateType))
                {
                    var typeName = delegateType!.ToMinimalDisplayString(_model, arg.Expression.SpanStart);
                    var wrapped = SyntaxFactory.ParseExpression(
                            $"global::__UnboundIos.__Pin.Keep<{typeName}>({visitedExpr.WithoutTrivia().ToFullString()})")
                        .WithTriviaFrom(visitedExpr);
                    visitedArg = visitedArg.WithExpression(wrapped);
                    Changed = true;
                    newArgs ??= args.Take(i).ToList();
                    newArgs.Add(visitedArg);
                }
                else if (newArgs != null)
                {
                    newArgs.Add(visitedArg);
                }
                else if (!ReferenceEquals(visitedArg, arg))
                {
                    newArgs = args.Take(i).ToList();
                    newArgs.Add(visitedArg);
                }
            }

            var visitedTarget = (ExpressionSyntax)Visit(node.Expression)!;
            if (newArgs != null)
            {
                var updatedList = node.ArgumentList.WithArguments(SyntaxFactory.SeparatedList(newArgs));
                return node.WithExpression(visitedTarget).WithArgumentList(updatedList);
            }
            return ReferenceEquals(visitedTarget, node.Expression) ? node : node.WithExpression(visitedTarget);
        }

        bool ShouldPinArgument(IMethodSymbol method, ArgumentSyntax arg, int index, out ITypeSymbol? delegateType)
        {
            delegateType = null;
            if (arg.RefKindKeyword.RawKind != 0)
                return false;
            if (arg.Expression is LiteralExpressionSyntax)
                return false;

            IParameterSymbol? param = null;
            if (arg.NameColon != null)
            {
                string name = arg.NameColon.Name.Identifier.ValueText;
                param = method.Parameters.FirstOrDefault(p => p.Name == name);
            }
            else if (index < method.Parameters.Length)
            {
                param = method.Parameters[index];
            }

            if (param == null || param.RefKind != RefKind.None || param.IsParams)
                return false;

            ITypeSymbol candidate = param.Type;
            if (candidate.TypeKind != TypeKind.Delegate)
            {
                var typeInfo = _model.GetTypeInfo(arg.Expression);
                if (typeInfo.Type is { TypeKind: TypeKind.Delegate })
                    candidate = typeInfo.Type;
                else if (typeInfo.ConvertedType is { TypeKind: TypeKind.Delegate })
                    candidate = typeInfo.ConvertedType;
                else if (!IsSystemDelegate(candidate))
                    return false;
            }

            if (candidate is IErrorTypeSymbol)
                return false;
            if (ContainsTypeParameter(candidate))
                return false;

            delegateType = candidate;
            return true;
        }

        static bool IsClosedGenericDelegate(ITypeSymbol type, out INamedTypeSymbol? named)
        {
            if (type is INamedTypeSymbol n
                && n.TypeKind == TypeKind.Delegate
                && n.IsGenericType
                && !ContainsTypeParameter(n))
            {
                named = n;
                return true;
            }
            named = null;
            return false;
        }

        static bool IsDllImport(IMethodSymbol method)
        {
            if (!method.IsExtern) return false;
            foreach (var attr in method.GetAttributes())
            {
                var name = attr.AttributeClass?.Name;
                if (name is "DllImportAttribute" or "DllImport")
                    return true;
            }
            return false;
        }

        static bool IsGetFunctionPointerForDelegate(IMethodSymbol method)
            => method.Name == "GetFunctionPointerForDelegate"
                && method.ContainingType?.Name == "Marshal"
                && method.ContainingNamespace?.ToDisplayString() == "System.Runtime.InteropServices";

        static bool IsSystemDelegate(ITypeSymbol type)
            => type.Name == "Delegate"
                && type.ContainingNamespace?.ToDisplayString() == "System";

        static bool ContainsTypeParameter(ITypeSymbol type)
        {
            if (type.TypeKind == TypeKind.TypeParameter) return true;
            if (type is IArrayTypeSymbol arr) return ContainsTypeParameter(arr.ElementType);
            if (type is IPointerTypeSymbol ptr) return ContainsTypeParameter(ptr.PointedAtType);
            if (type is INamedTypeSymbol named)
            {
                foreach (var ta in named.TypeArguments)
                    if (ContainsTypeParameter(ta)) return true;
                if (named.ContainingType != null && ContainsTypeParameter(named.ContainingType))
                    return true;
            }
            return false;
        }

        public override SyntaxNode? VisitConditionalAccessExpression(ConditionalAccessExpressionSyntax node)
        {
            if (!StartsWithMemberBinding(node.Expression)
                && node.WhenNotNull is InvocationExpressionSyntax inv
                && inv.Expression is MemberBindingExpressionSyntax mb
                && mb.Name.Identifier.ValueText == "GetHashCode"
                && inv.ArgumentList.Arguments.Count == 0)
            {
                var target = (_model.GetOperation(inv) as IInvocationOperation)?.TargetMethod;
                if (target != null
                    && target.Name == "GetHashCode"
                    && target.Parameters.Length == 0
                    && target.ContainingType?.SpecialType == SpecialType.System_String)
                {
                    var visitedReceiver = (ExpressionSyntax)Visit(node.Expression)!;
                    Changed = true;
                    return SyntaxFactory.ParseExpression(
                            $"global::__UnboundIos.__Pin.StringHashNullable({visitedReceiver.WithoutTrivia().ToFullString()})")
                        .WithTriviaFrom(node);
                }
            }
            return base.VisitConditionalAccessExpression(node);
        }

        static bool StartsWithMemberBinding(ExpressionSyntax expr)
        {
            while (true)
            {
                switch (expr)
                {
                    case MemberBindingExpressionSyntax:
                    case ElementBindingExpressionSyntax:
                        return true;
                    case MemberAccessExpressionSyntax ma:
                        expr = ma.Expression;
                        break;
                    case ElementAccessExpressionSyntax ea:
                        expr = ea.Expression;
                        break;
                    case InvocationExpressionSyntax inv:
                        expr = inv.Expression;
                        break;
                    case ConditionalAccessExpressionSyntax ca:
                        expr = ca.Expression;
                        break;
                    default:
                        return false;
                }
            }
        }
    }

    static bool IsAccessibleFromAssemblyRoot(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol arr) return IsAccessibleFromAssemblyRoot(arr.ElementType);
        if (type is IPointerTypeSymbol ptr) return IsAccessibleFromAssemblyRoot(ptr.PointedAtType);
        if (type is not INamedTypeSymbol named) return true;
        for (INamedTypeSymbol? cur = named; cur != null; cur = cur.ContainingType)
        {
            if (cur.IsFileLocal)
                return false;
            if (cur.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                return false;
        }
        foreach (var ta in named.TypeArguments)
            if (!IsAccessibleFromAssemblyRoot(ta)) return false;
        return true;
    }
}
