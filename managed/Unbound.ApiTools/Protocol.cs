using System.Collections.Generic;

namespace Unbound.ApiTools;

/// <summary>The <c>facades</c> host method: generate (or reuse) a release's module facades.</summary>
public sealed class FacadesRequest
{
    /// <summary>The release's <c>Editor/Data/Managed/UnityEngine</c>.</summary>
    public string UnityManagedEngineDir { get; set; } = "";
    /// <summary>Per release: <c>&lt;cache&gt;/facades/&lt;unity-version&gt;</c>.</summary>
    public string OutputDir { get; set; } = "";
    /// <summary>The install's platform modules (<c>PlaybackEngines/*/UnityEditor.*.dll</c>, ...).</summary>
    public List<string> PlatformModules { get; set; } = new();
}

/// <summary>The <c>api-gaps</c> host method.</summary>
public sealed class ApiGapsRequest
{
    /// <summary>Compiled script assemblies and the precompiled plugins they reference.</summary>
    public List<string> GameAssemblies { get; set; } = new();
    /// <summary>Unbound's <c>UnityEngine.CoreModule.dll</c>.</summary>
    public string ImplAssembly { get; set; } = "";
    /// <summary>Additional Unbound implementation assemblies (e.g. <c>UnityEditor.CoreModule.dll</c>).</summary>
    public List<string> AdditionalImplAssemblies { get; set; } = new();
    public string UnityManagedEngineDir { get; set; } = "";
    public List<string> PlatformModules { get; set; } = new();
    public string? ReleaseFamily { get; set; }
}

/// <summary>The <c>gen-stubs</c> host method.</summary>
public sealed class StubsRequest
{
    public string ReleaseFamily { get; set; } = "";
    public string UnityManagedEngineDir { get; set; } = "";
    /// <summary>The implementation built without stubs (<c>-p:UnboundNoStubs=true</c>).</summary>
    public string ImplAssembly { get; set; } = "";
    /// <summary>Referenced implementation assemblies already built (e.g. <c>UnityEngine.CoreModule.dll</c> when generating Editor stubs).</summary>
    public List<string> ReferenceImplAssemblies { get; set; } = new();
    /// <summary><c>target/managed-build/generated-stubs/&lt;family&gt;</c>.</summary>
    public string OutputDir { get; set; } = "";
    /// <summary><c>managed/UnityEngine</c> (or <c>managed/UnityEditor</c>): hand-written sources, read for partial modifiers and
    /// constructors.</summary>
    public string? ImplSourceDir { get; set; }
    /// <summary>Additional source directories whose API surface affects generated stubs (e.g. <c>managed/UnityEngine</c> for Editor stubs).</summary>
    public List<string> ExtraSourceDirs { get; set; } = new();
    /// <summary>Optional scope: <c>all</c> (default), <c>engine</c>, or <c>editor</c>.</summary>
    public string? Scope { get; set; }
    public List<string> PlatformModules { get; set; } = new();
}

/// <summary>The <c>api-check</c> host method.</summary>
public sealed class ApiCheckRequest
{
    public string? Release { get; set; }
    public string UnityManagedEngineDir { get; set; } = "";
    /// <summary>The implementation built without stubs (<c>-p:UnboundNoStubs=true</c>).</summary>
    public string ImplAssembly { get; set; } = "";
    /// <summary>Additional no-stubs implementation assemblies (e.g. <c>UnityEditor.CoreModule.dll</c>).</summary>
    public List<string> AdditionalImplAssemblies { get; set; } = new();
    /// <summary><c>managed/UnityEngine</c>: its hand-written sources are checked for members that
    /// silently do nothing.</summary>
    public string? ImplSourceDir { get; set; }
    /// <summary>Additional hand-written source directories (e.g. <c>managed/UnityEditor</c>).</summary>
    public List<string> AdditionalImplSourceDirs { get; set; } = new();
    public List<string> PlatformModules { get; set; } = new();
}
