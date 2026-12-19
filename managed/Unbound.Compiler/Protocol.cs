using System.Collections.Generic;

namespace Unbound.Compiler;

/// <summary>What to compile: the assembly graph the Rust side derived, in dependency order.</summary>
public sealed class CompileRequest
{
    /// <summary>Content-addressed outputs: <c>&lt;CacheDir&gt;/&lt;assembly&gt;/&lt;key&gt;.dll</c>.</summary>
    public string CacheDir { get; set; } = "";
    public List<AssemblySpec> Assemblies { get; set; } = new();
    /// <summary>Class library references of the .NET Framework 4.8 profile.</summary>
    public List<string> BclReferences { get; set; } = new();
    /// <summary>Class library references of the .NET Standard 2.1 profile, for the assemblies marked
    /// <see cref="AssemblySpec.NetStandard"/>.</summary>
    public List<string> NetStandardReferences { get; set; } = new();
    /// <summary>Unity engine (and Editor) reference assemblies of the Editor-only assemblies: every
    /// engine module.</summary>
    public List<string> EngineReferences { get; set; } = new();
    /// <summary>The engine references of the other assemblies: without the modules the build target
    /// or the project's packages leave out.</summary>
    public List<string> RuntimeEngineReferences { get; set; } = new();
    /// <summary>The modules the project's packages leave out of the runtime assemblies.</summary>
    public List<DisabledModule> DisabledModules { get; set; } = new();
    public string LanguageVersion { get; set; } = "9.0";
    /// <summary>The newest C# version the release's compiler knows: what a response file's
    /// <c>-langversion:latest</c> means there; null when not known.</summary>
    public string? LanguageVersionMax { get; set; }
    /// <summary>When true (iOS NativeAOT), pins managed delegate arguments passed to `[DllImport]`
    /// / `Marshal.GetFunctionPointerForDelegate` so NativeAOT GC cannot recycle reverse-P/Invoke
    /// thunks still held by native SDKs.</summary>
    public bool PinPinvokeCallbacks { get; set; }
    /// <summary>Command-line style options the Editor passes: <c>/nowarn:0169</c>.</summary>
    public List<string> CompilerOptions { get; set; } = new();
    /// <summary>Roslyn analyzers and source generators (paths) applied to every assembly.</summary>
    public List<string> Analyzers { get; set; } = new();
    /// <summary>The project directory, which the Editor passes to source generators.</summary>
    public string ProjectPath { get; set; } = "";
    /// <summary>Prefix mappings (<c>From</c> -&gt; <c>To</c>) applied to emitted PDB document paths
    /// and <c>[CallerFilePath]</c> values so stack traces agree with the runtime <c>ProjectView</c>
    /// directory (<c>Application.dataPath</c>).</summary>
    public List<PathMapEntry> PathMap { get; set; } = new();
    /// <summary>Deterministic fingerprint of resolved packages (name, version, source, replaces, root)
    /// so toggling package providers never reuses stale compiled assemblies.</summary>
    public string PackageFingerprint { get; set; } = "";
}

public sealed class PathMapEntry
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
}

public sealed class AssemblySpec
{
    public string Name { get; set; } = "";
    public List<string> Sources { get; set; } = new();
    public List<string> Defines { get; set; } = new();
    /// <summary>Script assemblies of this request, by name.</summary>
    public List<string> References { get; set; } = new();
    /// <summary>Precompiled plugin DLLs.</summary>
    public List<string> Plugins { get; set; } = new();
    public List<string> Analyzers { get; set; } = new();
    /// <summary>The analyzers' additional files from the project
    /// (<c>*.&lt;Analyzer&gt;.additionalfile</c>), as the Editor hands them out.</summary>
    public List<string> AdditionalFiles { get; set; } = new();
    public bool AllowUnsafe { get; set; }
    public bool NoEngineReferences { get; set; }
    /// <summary>Compiles against <see cref="CompileRequest.EngineReferences"/> rather than
    /// <see cref="CompileRequest.RuntimeEngineReferences"/>.</summary>
    public bool EditorOnly { get; set; }
    /// <summary>Compiles against <see cref="CompileRequest.NetStandardReferences"/>.</summary>
    public bool NetStandard { get; set; }
    /// <summary>Not IL post-processed (the Editor's skip list).</summary>
    public bool SkipCodeGen { get; set; }
    /// <summary>Compiled with optimizations (<c>/optimize+</c>): the Editor's Release code
    /// optimization, or a package that cannot be edited.</summary>
    public bool Optimize { get; set; }
    /// <summary>A package the Editor keeps in its package cache, whose sources its script updater
    /// rewrites without asking (<see cref="MovedTypes"/>).</summary>
    public bool UpdatesMovedTypes { get; set; }
    /// <summary>The response file's arguments (<c>csc.rsp</c>), after the request's own options;
    /// its references are among <see cref="Plugins"/>.</summary>
    public List<string> ResponseArguments { get; set; } = new();
    /// <summary>The response file's references under an <c>extern alias</c>.</summary>
    public List<AliasedReference> AliasedReferences { get; set; } = new();
}

public sealed class AliasedReference
{
    public string Alias { get; set; } = "";
    public string Path { get; set; } = "";
}

/// <summary>An engine module whose built-in package the project does not have.</summary>
public sealed class DisabledModule
{
    /// <summary><c>UnityEngine.ScreenCaptureModule</c></summary>
    public string Assembly { get; set; } = "";
    /// <summary><c>com.unity.modules.screencapture</c></summary>
    public string Package { get; set; } = "";
    /// <summary>The package's display name: <c>Screen Capture</c>.</summary>
    public string DisplayName { get; set; } = "";
}

public sealed class CompileResponse
{
    public List<AssemblyResult> Assemblies { get; set; } = new();
    public long Milliseconds { get; set; }
    public int Compiled { get; set; }
    public int Cached { get; set; }
    public int Failed { get; set; }
}

public sealed class AssemblyResult
{
    public string Name { get; set; } = "";
    /// <summary><c>compiled</c>, <c>unchanged</c> (warm and identical), <c>cached</c>, <c>failed</c>
    /// or <c>skipped</c> (a reference failed).</summary>
    public string Status { get; set; } = "";
    public string? Dll { get; set; }
    public string? Pdb { get; set; }
    /// <summary><see cref="Dll"/> is an IL post-processor's output (Edit and Continue cannot patch it).</summary>
    public bool PostProcessed { get; set; }
    /// <summary>The compiler's output, when <see cref="Dll"/> is its post-processed image.</summary>
    public string? UnprocessedDll { get; set; }
    /// <summary>Hash of the public surface: dependents recompile only when it changes.</summary>
    public string? InterfaceHash { get; set; }
    public List<DiagnosticInfo> Errors { get; set; } = new();
    public int Warnings { get; set; }
    /// <summary>The compiler's warnings, as the Editor reports them with an assembly's compilation.</summary>
    public List<DiagnosticInfo> WarningList { get; set; } = new();
    public long Milliseconds { get; set; }
}

public sealed class DiagnosticInfo
{
    public string Id { get; set; } = "";
    public string Message { get; set; } = "";
    public string? File { get; set; }
    public int Line { get; set; }
    public int Column { get; set; }

    public override string ToString()
    {
        if (!string.IsNullOrEmpty(File))
            return $"{File}({Line},{Column}): {Id}: {Message}";
        return string.IsNullOrEmpty(Id) ? Message : $"{Id}: {Message}";
    }
}
