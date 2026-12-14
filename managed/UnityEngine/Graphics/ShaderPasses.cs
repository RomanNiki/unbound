using System;
using System.Collections.Generic;
using System.Text.Json;
using UnityEngine;
using UnityEngine.Rendering;

namespace Unbound.Runtime
{
    /// <summary>The SubShader a shader draws with under the active render pipeline (after its
    /// fallbacks), as the renderer parsed it: its tags and its passes' names and tags.</summary>
    internal sealed class ShaderPassInfo
    {
        internal string DrawnShader = "";
        internal bool Found;
        /// <summary>The renderer has the shader's source, whether or not it draws anything under
        /// the current pipeline and maximum LOD.</summary>
        internal bool Known;
        /// <summary>The drawn shader's `Fallback` (null: none): passes it lacks, such as its
        /// shadow caster, come from there.</summary>
        internal string Fallback;
        internal int ShadowCasterPass = -1;
        // The same bounded traversal serves preparation and shadow drawing, including cycles.
        const int FallbackPassLimit = 8;
        internal static Func<string, string> s_CallForTests;
        internal static void ResetForTests() { s_Cache.Clear(); s_CallForTests = null; s_Generation++; }

        /// <summary>Drops cached shader pass lookups and bumps <see cref="s_Generation"/> so live
        /// <see cref="Shader"/> instances re-query updated pass metadata on next use.</summary>
        internal static void InvalidateCache()
        {
            s_Cache.Clear();
            s_Generation++;
        }

        /// <summary>Counts clears of the cache: a shader's own copy of its info (Shader.PassInfo)
        /// is stale once it changes.</summary>
        internal static int s_Generation;

        internal static Shader FindPassSource(Shader shader, Func<ShaderPassInfo, bool> matches, out ShaderPassInfo info)
        {
            info = null;
            for (int depth = 0; shader != null && depth <= FallbackPassLimit; depth++)
            {
                info = Of(shader);
                if (info == null) return null;
                if (matches(info)) return shader;
                if (!info.Found || string.IsNullOrEmpty(info.Fallback)) return null;
                shader = Shader.Find(info.Fallback);
            }
            info = null;
            return null;
        }
        internal readonly Dictionary<string, string> Tags = new Dictionary<string, string>();
        /// <summary>The properties marked [Gamma] (interpolated in linear space).</summary>
        internal readonly HashSet<string> Gamma = new HashSet<string>();
        // Working-space bindings from the actual selected ShaderLab source, including built-ins.
        internal HashSet<string> ColorProperties;
        /// <summary>`Dependency` lines: name → shader name.</summary>
        internal readonly Dictionary<string, string> Dependencies = new Dictionary<string, string>();
        internal readonly List<(string Name, Dictionary<string, string> Tags)> Passes = new List<(string, Dictionary<string, string>)>();
        /// <summary>Per pass: whether it says Lighting On.</summary>
        internal readonly List<bool> Supported = new List<bool>();
        internal bool CanDraw(int pass) => pass >= Supported.Count || Supported[pass];
        internal readonly List<Dictionary<string, string>> QueryTags = new List<Dictionary<string, string>>();
        internal readonly List<bool> Lighting = new List<bool>();
        /// <summary>True when the active SubShader sets <c>Tags { "DisableBatching" = "True" }</c>.</summary>
        internal bool DisablesBatching;
        /// <summary>True when any pass is a <c>GrabPass</c>.</summary>
        internal bool HasGrabPass;
        /// <summary>True when any pass program source mentions <c>unity_SpriteColor</c>.</summary>
        internal bool UsesSpriteColor;

        /// <summary>A pass's LightMode as the built-in pipeline reads it: its tag, else Always
        /// (empty for an untagged pass named like a shadow caster or meta pass, which no forward
        /// draw runs).</summary>
        internal string BuiltinLightMode(int pass)
        {
            if (Passes[pass].Tags.TryGetValue("LightMode", out var mode)) return mode.Length == 0 ? "Always" : mode;
            var name = Passes[pass].Name.ToUpperInvariant();
            return name.EndsWith("CASTER") || name.EndsWith("META") ? "" : "Always";
        }

        List<int> m_ForwardPasses;

        /// <summary>The passes the built-in forward renderer draws for a renderer, in order:
        /// Always and ForwardBase ones, Vertex ones when there are no forward ones (as the
        /// renderer's <c>forward_passes</c>).</summary>
        internal List<int> ForwardPasses
        {
            get
            {
                if (m_ForwardPasses != null) return m_ForwardPasses;
                var list = new List<int>();
                bool forward = false;
                for (int i = 0; i < Passes.Count; i++)
                {
                    var mode = BuiltinLightMode(i);
                    forward |= mode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase) || mode.Equals("ForwardAdd", StringComparison.OrdinalIgnoreCase);
                }
                for (int i = 0; i < Passes.Count; i++)
                {
                    var mode = BuiltinLightMode(i);
                    if (mode.Equals("Always", StringComparison.OrdinalIgnoreCase) || mode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase)
                        || (!forward && mode.Equals("Vertex", StringComparison.OrdinalIgnoreCase)))
                        list.Add(i);
                }
                return m_ForwardPasses = list;
            }
        }

        internal readonly List<string> PassLightModes = new List<string>();

        /// <summary>A pass's LightMode as renderer lists match it (untagged: SRPDefaultUnlit).</summary>
        internal string LightMode(int pass) =>
            pass < PassLightModes.Count ? PassLightModes[pass]
                : (Passes[pass].Tags.TryGetValue("LightMode", out var mode) ? mode : "SRPDefaultUnlit");

        /// <summary>Whether a pass has one of the LightMode tags.</summary>
        internal bool HasPassFor(List<string> lightModes)
        {
            for (int i = 0; i < Passes.Count; i++)
                if (CanDraw(i) && lightModes.Contains(LightMode(i))) return true;
            return false;
        }

        static readonly Dictionary<(string Shader, string Pipeline), ShaderPassInfo> s_Cache = new Dictionary<(string, string), ShaderPassInfo>();
        internal static int s_CacheCount => s_Cache.Count;

        /// <summary>The shader's passes under its maximum LOD (null before the renderer is up).</summary>
        internal static ShaderPassInfo Of(Shader shader) => shader?.PassInfo;

        /// <summary>The passes of the shader the renderer knows by <paramref name="name"/>.</summary>
        internal static ShaderPassInfo OfName(string name)
        {
            if (name == null) return null;
            var key = (name, Shader.globalRenderPipeline);
            if (s_Cache.TryGetValue(key, out var info)) return info;
            if (s_CallForTests == null && !Native.IsReady && Native.CallOverride == null) return null;
            try
            {
                // The pipeline tag may still be in the stream.
                GfxStream.Flush();
                var root = JsonDocument.Parse(s_CallForTests != null ? s_CallForTests(name) : Native.Call("shader-passes", name)).RootElement;
                info = new ShaderPassInfo
                {
                    DrawnShader = root.GetProperty("shader").GetString() ?? "",
                    Found = root.GetProperty("found").GetBoolean(),
                };
                info.Known = root.TryGetProperty("known", out var known) ? known.GetBoolean() : info.Found;
                foreach (var tag in root.GetProperty("tags").EnumerateObject()) info.Tags[tag.Name] = tag.Value.GetString() ?? "";
                info.DisablesBatching = info.Tags.TryGetValue("DisableBatching", out var dbTag)
                    && string.Equals(dbTag, "True", StringComparison.OrdinalIgnoreCase);
                info.HasGrabPass = root.TryGetProperty("has_grab_pass", out var hgp)
                    && hgp.ValueKind == JsonValueKind.True;
                info.UsesSpriteColor = root.TryGetProperty("uses_sprite_color", out var usc)
                    && usc.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("fallback", out var fallback) && fallback.ValueKind == JsonValueKind.String)
                    info.Fallback = fallback.GetString();
                if (root.TryGetProperty("colors", out var colors))
                {
                    info.ColorProperties = new HashSet<string>();
                    foreach (var c in colors.EnumerateArray()) info.ColorProperties.Add(c.GetString() ?? "");
                }
                if (root.TryGetProperty("gamma", out var gamma))
                    foreach (var g in gamma.EnumerateArray()) info.Gamma.Add(g.GetString() ?? "");
                if (root.TryGetProperty("dependencies", out var dependencies))
                    foreach (var d in dependencies.EnumerateObject()) info.Dependencies[d.Name] = d.Value.GetString() ?? "";
                foreach (var pass in root.GetProperty("passes").EnumerateArray())
                {
                    var tags = new Dictionary<string, string>();
                    foreach (var tag in pass.GetProperty("tags").EnumerateObject()) tags[tag.Name] = tag.Value.GetString() ?? "";
                    // Unsupported generated passes keep their indices, while shadow drawing
                    // retains its existing fallback until their programs are implemented.
                    bool supported = !pass.TryGetProperty("supported", out var available) || available.ValueKind != JsonValueKind.False;
                    info.Supported.Add(supported);
                    if (supported && info.ShadowCasterPass < 0 && tags.TryGetValue("LightMode", out var lightMode) && lightMode == "ShadowCaster")
                        info.ShadowCasterPass = info.Passes.Count;
                    var queryTags = tags;
                    if (pass.TryGetProperty("query_tags", out var ownTags))
                    {
                        queryTags = new Dictionary<string, string>();
                        foreach (var tag in ownTags.EnumerateObject()) queryTags[tag.Name] = tag.Value.GetString() ?? "";
                    }
                    info.QueryTags.Add(queryTags);
                    info.Passes.Add((pass.GetProperty("name").GetString() ?? "", tags));
                    info.PassLightModes.Add(tags.TryGetValue("LightMode", out var lm) ? lm : "SRPDefaultUnlit");
                    info.Lighting.Add(pass.TryGetProperty("lighting", out var lighting) && lighting.ValueKind == JsonValueKind.True);
                }
            }
            catch (Exception)
            {
                // Cache failed lookups when connected to a live runtime (e.g. headless NullBackend
                // where `shader-passes` has no renderer) so repeated draw-path queries do not throw
                // and unwind every frame until ShaderPassInfo.InvalidateCache() runs.
                if (s_CallForTests == null && Native.IsReady && Native.CallOverride == null)
                    s_Cache[key] = null;
                return null;
            }
            s_Cache[key] = info;
            return info;
        }
    }
}

namespace UnityEngine
{
    public sealed partial class Shader
    {
        /// <summary>The declared pass count of the SubShader the shader runs (see
        /// <see cref="DeclaredPassCount"/>); the renderer's pass list while that is not known
        /// (the behaviour before SubShader LODs were declared).</summary>
        public int passCount => DeclaredPassCount() ?? Unbound.Runtime.ShaderPassInfo.Of(this)?.Passes.Count ?? 1;

        /// <summary>
        /// The pass count of the SubShader the shader's queries answer from
        /// (<see cref="ActiveSubShader"/>), counting every declared pass (a surface program's
        /// generated ones too). Null (unknown) when that SubShader is unknown.
        /// </summary>
        int? DeclaredPassCount() =>
            ActiveSubShader("Shader.passCount", "follows the renderer's pass list")?.Passes.Count;

        // An inactive or unmeasured subshader cannot establish the state of the property store.
        internal bool? ProfilerPassAvailable(int pass, bool allPasses, bool useActivePipeline)
        {
            if (!allPasses && pass < 0) return false;
            bool scriptable = GraphicsSettings.currentRenderPipeline != null || RenderPipelineManager.currentPipeline != null;
            // An empty shader tag is also valid with an active custom render pipeline. SetPass
            // was measured there. The Blit allocation measurement covers the Built-In pipeline.
            bool measuredPipeline = scriptable ? useActivePipeline : globalRenderPipeline.Length == 0;
            if (!measuredPipeline || ActiveSubShader(null, null) is not { } active
                || active.Lod is not int lod || lod > EffectiveLOD
                || !Unbound.Runtime.ShaderDeclarations.RunsUnder(Unbound.Runtime.ShaderDeclarations.Tag(active.Tags, "RenderPipeline"), globalRenderPipeline))
                return null;
            int count = active.Passes.Count;
            if (count == 0 || !allPasses && pass >= count) return false;
            if (!allPasses) return OrdinaryProfilerPass(active.Passes[pass]) ? true : null;
            foreach (var tags in active.Passes)
                if (OrdinaryProfilerPass(tags)) return true;
            return null;
        }

        // Shader declarations mark GrabPass separately, including in a headless run. A tag of
        // that kind cannot establish that a regular pass initialized the property storage.
        static bool OrdinaryProfilerPass(Dictionary<string, string> tags) =>
            !string.Equals(Unbound.Runtime.ShaderDeclarations.Tag(tags, "LightMode"), "GrabPass", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The names of the passes <see cref="passCount"/> counts, in order: those of the
        /// SubShader the shader's queries answer from (<see cref="ActiveSubShader"/>), as
        /// declared. Null (unknown) when that SubShader is unknown, the host does not name its
        /// passes, or under a render pipeline (which declared SubShader it selects is not
        /// measured; nothing is warned about, the pipeline's own code asks every frame).
        /// </summary>
        internal List<string> ActivePassNames(string api, bool allowRenderPipeline = false)
        {
            if (!allowRenderPipeline && !Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured && globalRenderPipeline.Length != 0)
                return null;
            var sub = ActiveSubShader(api, "follows the renderer's pass list");
            if (sub == null) return null;
            foreach (var name in sub.PassNames)
                if (name == null) return null;
            return sub.PassNames;
        }

        /// <summary>Whether a pass of the active SubShader declares procedural instancing
        /// (<c>#pragma instancing_options procedural:...</c>), for <paramref name="api"/>: false,
        /// noticed, where Unbound cannot read the SubShaders or a pass (matches the Unity
        /// 6000.0.71f1 Editor: ParticleSystemRenderer.supportsMeshInstancing, tests/projects/particlerender;
        /// ShaderUtil.HasProceduralInstancing, tests/projects/smallstubs).</summary>
        internal bool HasProceduralInstancingPass(string api)
        {
            if (!Unbound.Runtime.ShaderDeclarations.Of(this).SubShadersKnown)
            {
                Unbound.Runtime.Stubs.Ignored(api + " of a shader Unbound cannot read", "answers false (its SubShaders are not known)");
                return false;
            }
            var active = ActiveSubShader(api, "answers false");
            if (active == null) return false;
            bool unknown = false;
            foreach (var procedural in active.ProceduralInstancing)
            {
                if (procedural == true) return true;
                unknown |= procedural == null;
            }
            if (unknown)
                Unbound.Runtime.Stubs.Ignored(api + " of a shader whose passes are not all read",
                    "answers false for a pass Unbound cannot read (a UsePass, an include with pragmas, a serialized built-in shader)");
            return false;
        }

        /// <summary>Zero-allocation cached check of whether the shader may have an instancing
        /// variant under the active pipeline (never emits Stubs.Ignored; unknown shaders return true
        /// and let the render executor verify per pass with clean fallback).</summary>
        internal bool SupportsInstancingFast()
        {
            var pipeline = s_GlobalRenderPipeline;
            int lod = EffectiveLOD;
            if (m_State.m_InstancingSupport >= 0
                && m_State.m_InstancingSupportGen == Unbound.Runtime.ShaderPassInfo.s_Generation
                && m_State.m_InstancingSupportLod == lod
                && ReferenceEquals(m_State.m_InstancingSupportPipeline, pipeline))
                return m_State.m_InstancingSupport != 0;
            bool result;
            var decl = Unbound.Runtime.ShaderDeclarations.Of(this);
            if (decl.SubShadersKnown)
            {
                var active = ActiveSubShader(null, null);
                if (active == null && decl.SubShaders.Count > 0)
                {
                    var first = decl.SubShaders[0];
                    if (first.Lod == null
                        && Unbound.Runtime.ShaderDeclarations.RunsUnder(
                            Unbound.Runtime.ShaderDeclarations.Tag(first.Tags, "RenderPipeline"), pipeline))
                        active = first;
                }
                if (active == null) result = false;
                else
                {
                    bool anyTrue = false;
                    bool anyUnknown = false;
                    foreach (var inst in active.Instancing)
                    {
                        if (inst == true) { anyTrue = true; break; }
                        if (inst == null) anyUnknown = true;
                    }
                    if (!anyTrue)
                    {
                        foreach (var sets in active.KeywordSets)
                        {
                            if (Unbound.Runtime.ShaderDeclarations.Offers(sets, Unbound.Runtime.ShaderDeclarations.InstancingKeyword))
                            {
                                anyTrue = true;
                                break;
                            }
                        }
                    }
                    result = anyTrue || anyUnknown;
                }
            }
            else if (m_SourceInstancing.HasValue)
            {
                result = m_SourceInstancing.Value;
            }
            else
            {
                result = true;
            }
            m_State.m_InstancingSupport = result ? (sbyte)1 : (sbyte)0;
            m_State.m_InstancingSupportGen = Unbound.Runtime.ShaderPassInfo.s_Generation;
            m_State.m_InstancingSupportLod = lod;
            m_State.m_InstancingSupportPipeline = pipeline;
            return result;
        }

        static int s_NextPassKeywordsStamp;

        /// <summary>Returns the cached pass-keywords stamp when up to date for the current
        /// pipeline, LOD, and shader-pass generation, or 0 if not yet loaded or stale.</summary>
        internal int CurrentPassKeywordsStamp =>
            m_State.m_PassRelevantKeywordsLoaded
            && m_State.m_PassRelevantKeywordsGen == Unbound.Runtime.ShaderPassInfo.s_Generation
            && m_State.m_PassRelevantKeywordsLod == EffectiveLOD
            && ReferenceEquals(m_State.m_PassRelevantKeywordsPipeline, s_GlobalRenderPipeline)
                ? m_State.m_PassKeywordsStamp : 0;

        /// <summary>Returns the set of local/multi-compile keyword names declared by pass
        /// <paramref name="passIndex"/> of this shader's active SubShader, or null if the pass's
        /// keyword declarations are unknown (so callers conservatively hash all material keywords).
        /// Also outputs a monotonic stamp for zero-allocation caller caching.</summary>
        internal HashSet<string> PassRelevantKeywords(int passIndex, out int stamp)
        {
            var pipeline = s_GlobalRenderPipeline;
            int lod = EffectiveLOD;
            if (!m_State.m_PassRelevantKeywordsLoaded
                || m_State.m_PassRelevantKeywordsGen != Unbound.Runtime.ShaderPassInfo.s_Generation
                || m_State.m_PassRelevantKeywordsLod != lod
                || !ReferenceEquals(m_State.m_PassRelevantKeywordsPipeline, pipeline))
            {
                HashSet<string>[] table = null;
                var decl = Unbound.Runtime.ShaderDeclarations.Of(this);
                if (decl.SubShadersKnown)
                {
                    var active = ActiveSubShader(null, null);
                    if (active == null && decl.SubShaders.Count > 0)
                    {
                        var first = decl.SubShaders[0];
                        if (first.Lod == null
                            && Unbound.Runtime.ShaderDeclarations.RunsUnder(
                                Unbound.Runtime.ShaderDeclarations.Tag(first.Tags, "RenderPipeline"), pipeline))
                            active = first;
                    }
                    if (active != null && active.KeywordSets.Count > 0)
                    {
                        var pi = PassInfo;
                        bool aligned = pi == null || !pi.Found
                            || ((string.IsNullOrEmpty(pi.DrawnShader) || pi.DrawnShader == SourceName || pi.DrawnShader == m_Name)
                                && pi.Passes.Count == active.KeywordSets.Count);
                        if (aligned)
                        {
                            table = new HashSet<string>[active.KeywordSets.Count];
                            for (int p = 0; p < active.KeywordSets.Count; p++)
                            {
                                var sets = active.KeywordSets[p];
                                if (sets == null) continue;
                                var kws = new HashSet<string>(StringComparer.Ordinal);
                                for (int g = 0; g < sets.Length; g++)
                                {
                                    var group = sets[g];
                                    if (group == null) continue;
                                    for (int k = 0; k < group.Length; k++)
                                    {
                                        var name = group[k];
                                        if (!string.IsNullOrEmpty(name) && name != "_" && name != "INSTANCING_ON")
                                            kws.Add(name);
                                    }
                                }
                                table[p] = kws;
                            }
                        }
                    }
                }
                m_State.m_PassRelevantKeywords = table;
                m_State.m_PassRelevantKeywordsLoaded = true;
                m_State.m_PassRelevantKeywordsGen = Unbound.Runtime.ShaderPassInfo.s_Generation;
                m_State.m_PassRelevantKeywordsLod = lod;
                m_State.m_PassRelevantKeywordsPipeline = pipeline;
                m_State.m_PassKeywordsStamp = ++s_NextPassKeywordsStamp;
            }
            stamp = m_State.m_PassKeywordsStamp;
            var arr = m_State.m_PassRelevantKeywords;
            return arr != null && (uint)passIndex < (uint)arr.Length ? arr[passIndex] : null;
        }

        /// <summary>Whether a pass of the active SubShader declares GPU instancing
        /// (<c>#pragma multi_compile_instancing</c>, or a surface shader without <c>noinstancing</c>),
        /// for <paramref name="api"/> (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/materialeditorfields instancing.*).</summary>
        internal bool HasInstancingPass(string api)
        {
            var decl = Unbound.Runtime.ShaderDeclarations.Of(this);
            if (!decl.SubShadersKnown)
            {
                if (m_SourceInstancing.HasValue) return m_SourceInstancing.Value;
                Unbound.Runtime.Stubs.Ignored(api + " of a shader Unbound cannot read", "answers false (its SubShaders are not known)");
                return false;
            }
            var active = ActiveSubShader(api, "answers false");
            if (active == null) return false;
            bool unknown = false;
            foreach (var inst in active.Instancing)
            {
                if (inst == true) return true;
                unknown |= inst == null;
            }
            if (unknown)
                Unbound.Runtime.Stubs.Ignored(api + " of a shader whose passes are not all read",
                    "answers false for a pass Unbound cannot read (a UsePass, an include with pragmas, an older host)");
            return false;
        }

        /// <summary>Whether a pass of the active SubShader declares a vertex <c>TANGENT</c> input
        /// channel, for <paramref name="api"/> (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/terraintoolsstatic su.hasTan.*).</summary>
        internal bool HasTangentChannelPass(string api)
        {
            var decl = Unbound.Runtime.ShaderDeclarations.Of(this);
            if (!decl.SubShadersKnown)
            {
                if (m_SourceTangentChannel.HasValue) return m_SourceTangentChannel.Value;
                Unbound.Runtime.Stubs.Ignored(api + " of a shader Unbound cannot read", "answers false (its SubShaders are not known)");
                return false;
            }
            var active = ActiveSubShader(api, "answers false");
            if (active == null) return false;
            bool unknown = false;
            foreach (var code in active.SourceCodes)
            {
                if (code == null) { unknown = true; continue; }
                var has = Unbound.Runtime.ShaderLab.HasTangentChannel(code, isPassProgram: true);
                if (has == true) return true;
                unknown |= has == null;
            }
            if (unknown)
                Unbound.Runtime.Stubs.Ignored(api + " of a shader whose pass sources are not all read",
                    "answers false for passes Unbound cannot fully analyze (serialized built-in shaders, UsePass, surface passes, #include)");
            return false;
        }

        /// <summary>
        /// The SubShader Shader.passCount, Shader.renderQueue and Material.GetTag without
        /// fallbacks answer from: the first of its own then its Fallback chain's SubShaders that
        /// runs under the pipeline tag (<see cref="Unbound.Runtime.ShaderDeclarations.RunsUnder"/>)
        /// and whose LOD is at most this shader's limit (<see cref="maximumLOD"/>, else
        /// <see cref="globalMaximumLOD"/>; the Fallback's own limit does not apply); when none is,
        /// the first SubShader, whatever its tag. Matches the Unity 6000.0.71f1 Editor:
        /// tests/projects/shaderpasscount (the built-in pipeline's LOD cells) and
        /// tests/projects/graphicsgaps select.* (under URP and other pipeline tags, a Fallback's
        /// SubShader, tagged first SubShaders when none is in reach). A SubShader the device runs
        /// none of the passes of is passed over, one that lost some of them answers with the rest,
        /// and one with geometry or tessellation stages counts as the Editor's device runs them
        /// (tests/projects/graphicsgaps select.restricted.*, OpenGL Core and Vulkan). Null
        /// (unknown, warned once per <paramref name="api"/> and condition) for a negative limit, a
        /// SubShader the device may run or not (not known: <see
        /// cref="Unbound.Runtime.ShaderDeclarations.SubShader.Runs"/>) or an older-host answer; the
        /// caller then keeps its renderer-based answer.
        /// </summary>
        internal Unbound.Runtime.ShaderDeclarations.SubShader ActiveSubShader(string api, string keeps)
        {
            int idx = ActiveSubShaderIndex(api, keeps);
            if (idx < 0) return null;
            var d = Unbound.Runtime.ShaderDeclarations.Of(this);
            return idx < d.SubShaders.Count ? d.SubShaders[idx] : null;
        }

        internal int ActiveSubShaderIndex(string api, string keeps)
        {
            var d = Unbound.Runtime.ShaderDeclarations.Of(this);
            if (!d.SubShadersKnown || d.SubShaders.Count == 0) return -1;
            int limit = EffectiveLOD;
            if (limit < 0 && !Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured)
            {
                SelectionUnknown(api, keeps, "under a negative maximum LOD", "it is not measured");
                return -1;
            }
            var pipeline = globalRenderPipeline;
            for (int i = 0; i < d.SubShaders.Count; i++)
            {
                var sub = d.SubShaders[i];
                if (sub.Lod is not int lod) { SelectionUnknown(api, keeps, "without SubShader LODs", "this host does not send them"); return -1; }
                if (lod > limit || !Unbound.Runtime.ShaderDeclarations.RunsUnder(Unbound.Runtime.ShaderDeclarations.Tag(sub.Tags, "RenderPipeline"), pipeline))
                    continue;
                // One the device does not run is passed over, as the renderer passes it over.
                if (sub.Runs == false) continue;
                if (sub.Runs == null)
                {
                    SelectionUnknown(api, keeps, "with a SubShader the device may not run", "whether it runs it is not known");
                    return -1;
                }
                return i;
            }
            if (Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured)
            {
                // Device-excluded SubShaders (Runs == false) are omitted from the runtime SubShader
                // list in Unity 6000.0; when no SubShader matches pipeline/LOD, Unity falls back to
                // the first device-supported SubShader, or to Hidden/InternalErrorShader (queue 2000)
                // when no SubShader runs on this device (tests/projects/shadersubselection).
                for (int i = 0; i < d.SubShaders.Count; i++)
                {
                    var sub = d.SubShaders[i];
                    if (sub.Runs == false) continue;
                    if (sub.Runs == true) return i;
                    SelectionUnknown(api, keeps, "with no SubShader in reach", "a first SubShader the device may not run is not measured");
                    return -1;
                }
                return -1;
            }
            var first = d.SubShaders[0];
            if (first.Runs != true)
            {
                SelectionUnknown(api, keeps, "with no SubShader in reach", "a first SubShader the device may not run is not measured");
                return -1;
            }
            return 0;
        }

        /// <summary>Warns once per query and condition and gives no answer (the caller keeps its
        /// renderer-based answer).</summary>
        static Unbound.Runtime.ShaderDeclarations.SubShader SelectionUnknown(string api, string keeps, string condition, string why)
        {
            if (api != null) Unbound.Runtime.Stubs.Ignored(api + " " + condition, keeps + ": " + why);
            return null;
        }

        /// <summary>The shader a `Dependency` line names (null when there is none).</summary>
        public Shader GetDependency(string name)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("name");
            var info = Unbound.Runtime.ShaderPassInfo.Of(this);
            return info != null && info.Dependencies.TryGetValue(name, out var shader) ? Find(shader) : null;
        }

        /// <summary>A SubShader's pass count (canonical: -1 for an index out of range). The
        /// renderer's SubShader alone while the host cannot say (the behaviour before SubShaders
        /// were read).</summary>
        public int GetPassCountInSubshader(int subshaderIndex)
        {
            var d = Unbound.Runtime.ShaderDeclarations.Of(this);
            if (!d.SubShadersKnown) return subshaderIndex == 0 ? passCount : 0;
            return subshaderIndex >= 0 && subshaderIndex < d.SubShaders.Count ? d.SubShaders[subshaderIndex].Passes.Count : -1;
        }

        public ShaderTagId FindPassTagValue(int passIndex, ShaderTagId tagName)
        {
            if (Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured
                && ActiveSubShader("Shader.FindPassTagValue", "follows the renderer's pass list") is { } activeSub)
            {
                if (passIndex < 0 || passIndex >= activeSub.Passes.Count) return ShaderTagId.none;
                var value = Unbound.Runtime.ShaderDeclarations.Tag(activeSub.Passes[passIndex], tagName.name);
                return value != null ? new ShaderTagId(value) : ShaderTagId.none;
            }
            var info = Unbound.Runtime.ShaderPassInfo.Of(this);
            if (info != null)
            {
                if (passIndex < 0 || passIndex >= info.Passes.Count) return ShaderTagId.none;
                var tags = passIndex < info.QueryTags.Count ? info.QueryTags[passIndex] : info.Passes[passIndex].Tags;
                var value = Unbound.Runtime.ShaderDeclarations.Tag(tags, tagName.name);
                return value != null ? new ShaderTagId(value) : ShaderTagId.none;
            }
            if (ActiveSubShader("Shader.FindPassTagValue", "returns ShaderTagId.none") is { } sub
                && passIndex >= 0 && passIndex < sub.Passes.Count)
            {
                var value = Unbound.Runtime.ShaderDeclarations.Tag(sub.Passes[passIndex], tagName.name);
                return value != null ? new ShaderTagId(value) : ShaderTagId.none;
            }
            return ShaderTagId.none;
        }

        /// <summary>A pass's own tag (without its SubShader's) as Unity stores it: built-in light
        /// modes upper-cased (canonical *.passLightModes).</summary>
        public ShaderTagId FindPassTagValue(int subshaderIndex, int passIndex, ShaderTagId tagName)
        {
            var d = Unbound.Runtime.ShaderDeclarations.Of(this);
            if (!d.SubShadersKnown) return subshaderIndex == 0 ? FindPassTagValue(passIndex, tagName) : ShaderTagId.none;
            if (subshaderIndex < 0 || subshaderIndex >= d.SubShaders.Count) return ShaderTagId.none;
            var passes = d.SubShaders[subshaderIndex].Passes;
            if (passIndex < 0 || passIndex >= passes.Count) return ShaderTagId.none;
            var value = Unbound.Runtime.ShaderDeclarations.Tag(passes[passIndex], tagName.name);
            return value != null ? new ShaderTagId(value) : ShaderTagId.none;
        }

        /// <summary>A SubShader's tag as Unity stores it. An index out of range throws (canonical
        /// *.subshaderTag[count] and [-1]; Unity's C# checks the index before the native call and
        /// passes its text as the parameter name; game code reads the message as Mono writes it,
        /// Unbound.Runtime.MonoExceptions).</summary>
        public ShaderTagId FindSubshaderTagValue(int subshaderIndex, ShaderTagId tagName)
        {
            var d = Unbound.Runtime.ShaderDeclarations.Of(this);
            if (!d.SubShadersKnown)
            {
                var info = Unbound.Runtime.ShaderPassInfo.Of(this);
                if (info == null || subshaderIndex != 0) return ShaderTagId.none;
                return info.Tags.TryGetValue(tagName.name, out var tag) ? new ShaderTagId(tag) : ShaderTagId.none;
            }
            if (subshaderIndex < 0 || subshaderIndex >= d.SubShaders.Count)
                throw new ArgumentOutOfRangeException($"Invalid subshaderIndex {subshaderIndex}. Value must be in the range [0, {d.SubShaders.Count})");
            var value = Unbound.Runtime.ShaderDeclarations.Tag(d.SubShaders[subshaderIndex].Tags, tagName.name);
            return value != null ? new ShaderTagId(value) : ShaderTagId.none;
        }
    }
}
