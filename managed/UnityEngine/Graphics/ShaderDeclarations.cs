using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>A keyword a shader or compute shader declares (its keyword space's entry).</summary>
    internal readonly struct DeclaredKeyword
    {
        internal readonly string Name;
        internal readonly bool Local;
        internal readonly bool Dynamic;

        internal DeclaredKeyword(string name, bool local, bool dynamic)
        {
            Name = name;
            Local = local;
            Dynamic = dynamic;
        }
    }

    /// <summary>
    /// What a shader declares, as the host's provider reads it (crates/unbound-runtime
    /// shader_declarations.rs gives the answers' format): its SubShaders (then its fallbacks', as
    /// <c>Shader.subshaderCount</c> counts them) with tags as Unity stores them, and its keyword
    /// space in Unity's order. Each part is known or not: an unknown part is never an empty one.
    /// Callers use a part only when it is known and otherwise keep their name-based behaviour
    /// (the behaviour before declarations were read), so a missing or older host, an unmeasured
    /// release or an unreadable source never makes keywords invalid or keyword calls no-ops.
    /// </summary>
    internal sealed class ShaderDeclarations
    {
        /// <summary>Compact read-on-demand storage for shader pass source strings: passes with
        /// substantial HLSL/CG source are stored as UTF-8 Deflate bytes and inflated on access so
        /// <see cref="s_Kept"/> does not retain tens of megabytes of uncompressed UTF-16 source text.</summary>
        internal sealed class CompressedSourceList : IReadOnlyList<string>
        {
            const int CompressThresholdChars = 128;
            readonly List<object> m_Entries = new List<object>();

            public int Count => m_Entries.Count;

            internal void Add(string source)
            {
                if (source == null || source.Length < CompressThresholdChars)
                {
                    m_Entries.Add(source);
                    return;
                }
                int maxBytes = Encoding.UTF8.GetMaxByteCount(source.Length);
                var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
                try
                {
                    int utf8Len = Encoding.UTF8.GetBytes(source, 0, source.Length, rented, 0);
                    using var ms = new MemoryStream(Math.Max(64, utf8Len / 4));
                    using (var deflate = new DeflateStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                        deflate.Write(rented, 0, utf8Len);
                    // Keep compressed bytes only when they beat UTF-16 string storage.
                    if (ms.Length < source.Length * 2)
                        m_Entries.Add(ms.ToArray());
                    else
                        m_Entries.Add(source);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            public string this[int index]
            {
                get
                {
                    var entry = m_Entries[index];
                    if (entry is null) return null;
                    if (entry is string s) return s;
                    return Decompress((byte[])entry);
                }
            }

            static string Decompress(byte[] data)
            {
                using var input = new MemoryStream(data, writable: false);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream((int)Math.Min((long)data.Length * 4, int.MaxValue));
                deflate.CopyTo(output);
                return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
            }

            public IEnumerator<string> GetEnumerator()
            {
                for (int i = 0; i < m_Entries.Count; i++)
                    yield return this[i];
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            internal long StoredBytesForTests()
            {
                long total = 0;
                for (int i = 0; i < m_Entries.Count; i++)
                {
                    if (m_Entries[i] is byte[] b) total += b.Length;
                    else if (m_Entries[i] is string s) total += s.Length * 2L;
                }
                return total;
            }
        }

        internal sealed class SubShader
        {
            internal readonly Dictionary<string, string> Tags = new Dictionary<string, string>(StringComparer.Ordinal);
            internal readonly List<Dictionary<string, string>> Passes = new List<Dictionary<string, string>>();
            /// <summary>Each pass's name as declared (empty: unnamed; names are compared
            /// case-insensitively); null for a pass the host sends no name for (an older host).</summary>
            internal readonly List<string> PassNames = new List<string>();
            /// <summary>Per pass: whether its program declares procedural instancing
            /// (`#pragma instancing_options procedural:...`); null where the host does not know.</summary>
            internal readonly List<bool?> ProceduralInstancing = new List<bool?>();
            /// <summary>Per pass: whether its program declares GPU instancing
            /// (`#pragma multi_compile_instancing` or a surface shader without `noinstancing`);
            /// null where the host does not know.</summary>
            internal readonly List<bool?> Instancing = new List<bool?>();
            /// <summary>Each pass's variant choices, null when the host cannot read them.</summary>
            internal readonly List<string[][]> KeywordSets = new List<string[][]>();
            /// <summary>Each pass's reason for unknown choices, empty when known.</summary>
            internal readonly List<string> KeywordSetReasons = new List<string>();
            /// <summary>Per pass: whether the pass is a GrabPass.</summary>
            internal readonly List<bool> IsGrabPass = new List<bool>();
            /// <summary>Per pass: raw ShaderLab CG/HLSL source code (null when none or unknown).</summary>
            internal readonly CompressedSourceList SourceCodes = new CompressedSourceList();
            /// <summary>Per pass: bitmask of shader stages (bit 0=Vertex, 1=Fragment, 2=Geometry, 3=Hull, 4=Domain; null when unknown).</summary>
            internal readonly List<byte?> Stages = new List<byte?>();
            /// <summary>Per pass: declared keywords with stage bitmasks (0x7F = all stages; null when unknown).</summary>
            internal readonly List<(string Name, byte StageMask)[]> StageKeywords = new List<(string, byte)[]>();
            /// <summary>Its <c>LOD</c> (0: none); null when the host does not send it (an older
            /// host): Shader.passCount then keeps the renderer's pass list.</summary>
            internal int? Lod;
            /// <summary>Whether the device runs it (the host leaves out a SubShader the device
            /// runs none of the passes of; false: a stage the device does not run), null when
            /// that is not known (unmeasured stages or pragmas, or an older host that does not
            /// say).</summary>
            internal bool? Runs;
        }

        /// <summary>Whether the host knows a shader (a compute file) by the name.</summary>
        internal bool Found;
        /// <summary>Whether the shader has at least one device-supported own or Fallback SubShader
        /// rather than falling back to <c>Hidden/InternalErrorShader</c> (true when omitted by an
        /// older host or unit test stand-in).</summary>
        internal bool Supported = true;
        /// <summary>Whether <see cref="SubShaders"/> is complete (own SubShaders, then the Fallback
        /// chain's, every pass resolved).</summary>
        internal bool SubShadersKnown;
        /// <summary>Whether <see cref="SerializedSubShaders"/> is complete.</summary>
        internal bool SerializedSubShadersKnown;
        /// <summary>Count of the shader's own serialized SubShaders (excluding Fallbacks); null when unknown.</summary>
        internal int? SerializedSubShaderCount;
        /// <summary>Whether <see cref="Keywords"/> is the complete keyword space (it may be known and
        /// empty: a compute file that declares nothing).</summary>
        internal bool KeywordsKnown;
        /// <summary>Whether something unknown may become known (an input that could not be read):
        /// the answer is kept for the current frame only and asked for again later.</summary>
        internal bool Transient;
        internal string Reason = "";
        internal readonly List<SubShader> SubShaders = new List<SubShader>();
        /// <summary>Own serialized SubShaders in declaration order (including platform-unsupported
        /// SubShaders excluded from runtime <see cref="SubShaders"/>).</summary>
        internal readonly List<SubShader> SerializedSubShaders = new List<SubShader>();
        internal readonly List<DeclaredKeyword> Keywords = new List<DeclaredKeyword>();
        readonly Dictionary<string, int> m_Index = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>The keyword of a pass's DOTS instancing variant (BatchRendererGroup draws).</summary>
        internal const string DotsInstancingKeyword = "DOTS_INSTANCING_ON";

        /// <summary>The keyword of a GPU instancing variant (`multi_compile_instancing`).</summary>
        internal const string InstancingKeyword = "INSTANCING_ON";

        /// <summary>Whether a pass of a shader offers <paramref name="keyword"/> (false for a
        /// shader whose passes are not known).</summary>
        internal static bool AnyPassOffers(Shader shader, string keyword)
        {
            if (shader == null) return false;
            var declarations = Of(shader);
            if (!declarations.SubShadersKnown) return false;
            foreach (var sub in declarations.SubShaders)
                foreach (var sets in sub.KeywordSets)
                    if (Offers(sets, keyword)) return true;
            return false;
        }

        /// <summary>Whether a pass's variant choices offer <paramref name="keyword"/> (false for
        /// unknown choices).</summary>
        internal static bool Offers(string[][] keywordSets, string keyword)
        {
            if (keywordSets == null) return false;
            foreach (var set in keywordSets)
                if (set != null && Array.IndexOf(set, keyword) >= 0) return true;
            return false;
        }

        /// <summary>A keyword's index in the space (-1: not declared, or the space is unknown).</summary>
        internal int IndexOf(string name) => KeywordsKnown && name != null && m_Index.TryGetValue(name, out var i) ? i : -1;

        /// <summary>The answer when nothing can be asked (no host yet, no name): everything unknown.</summary>
        static readonly ShaderDeclarations s_None = new ShaderDeclarations { Reason = "not asked" };
        /// <summary>True only when <see cref="Get"/> actually emitted a <see cref="Stubs.Ignored"/> notice for <see cref="Reason"/>.</summary>
        internal bool ReasonLogged;

        static readonly object s_Lock = new object();
        /// <summary>Answers whose every part is known, or unknown for a reason that does not pass
        /// (an unmeasured release, a GLSL pass): kept for the session. Authored shader, compute and
        /// include edits require a restart; content hot reload is not implemented. Generated files
        /// use content-hashed paths, and previously missing shaders are asked for again.</summary>
        static readonly Dictionary<(string, string), ShaderDeclarations> s_Kept = new Dictionary<(string, string), ShaderDeclarations>();
        /// <summary>Answers that may change (transient, or no such shader yet), with the frame they
        /// were asked in: asked again at most once a frame.</summary>
        static readonly Dictionary<(string, string), (ShaderDeclarations Answer, int Frame)> s_Recent = new Dictionary<(string, string), (ShaderDeclarations, int)>();
        /// <summary>Set when the host answers neither method (an older host, or one without a
        /// provider): it will not for the rest of the session.</summary>
        static bool s_Unavailable;

        /// <summary>Stands in for the native call in tests: (method, request) → answer, or throws as
        /// the native call does.</summary>
        internal static Func<string, string, string> s_CallForTests;
        /// <summary>The frame transient answers are kept for (tests set it).</summary>
        internal static int? s_FrameForTests;

        static int Frame => s_FrameForTests ?? Time.frameCount;

        internal static void ResetForTests()
        {
            lock (s_Lock)
            {
                s_Kept.Clear();
                s_Recent.Clear();
                s_Unavailable = false;
            }
        }

        /// <summary>Drops cached shader and compute declaration answers after live `.shader`,
        /// `.cginc`, `.hlsl`, or `.compute` asset changes so subsequent queries read the updated
        /// host declarations immediately.</summary>
        internal static void InvalidateCache()
        {
            lock (s_Lock)
            {
                s_Kept.Clear();
                s_Recent.Clear();
            }
        }

        /// <summary>A shader's declarations when they were read and kept already (null otherwise):
        /// nothing is asked.</summary>
        internal static ShaderDeclarations Kept(UnityEngine.Shader shader)
        {
            if (shader == null || string.IsNullOrEmpty(shader.name)) return null;
            lock (s_Lock) return s_Kept.TryGetValue(("shader-declarations", shader.SourceName), out var kept) ? kept : null;
        }

        /// <summary>A shader's declarations (by its name).</summary>
        internal static ShaderDeclarations Of(UnityEngine.Shader shader) =>
            Get("shader-declarations", shader != null ? shader.SourceName : null, "name");

        /// <summary>A compute shader's declared keywords (by its file).</summary>
        internal static ShaderDeclarations OfCompute(ComputeShader shader) =>
            Get("compute-declarations", shader != null ? shader.m_File : null, "file");

        static ShaderDeclarations Get(string method, string name, string field)
        {
            if (string.IsNullOrEmpty(name)) return s_None;
            var key = (method, name);
            lock (s_Lock)
            {
                if (s_Kept.TryGetValue(key, out var kept)) return kept;
                if (s_Recent.TryGetValue(key, out var recent) && recent.Frame == Frame) return recent.Answer;
                if (s_Unavailable) return s_None;
            }
            if (s_CallForTests == null && !Native.IsReady) return s_None;
            string json;
            try
            {
                var request = $"{{\"{JsonEncodedText.Encode(field)}\":\"{JsonEncodedText.Encode(name)}\"}}";
                json = s_CallForTests != null ? s_CallForTests(method, request) : Native.Call(method, request);
            }
            catch (Exception e)
            {
                lock (s_Lock) s_Unavailable = true;
                Stubs.Ignored("ShaderDeclarations",
                    "are not available from this host (" + e.Message + "): keyword spaces, SubShaders and their tags keep name-based answers");
                return s_None;
            }
            ShaderDeclarations d;
            try { d = Parse(json); }
            catch (Exception e)
            {
                d = new ShaderDeclarations { Transient = true, Reason = "an answer could not be read: " + e.Message };
            }
            if (d.Reason.Length > 0)
            {
                d.ReasonLogged = true;
                Stubs.Ignored("ShaderDeclarations: " + d.Reason,
                    d.Transient ? "(asked again later; name-based answers meanwhile)" : "(name-based answers are used)");
            }
            bool first = false;
            lock (s_Lock)
            {
                if (d.Found && !d.Transient) first = s_Kept.TryAdd(key, d);
                else s_Recent[key] = (d, Frame);
            }
            if (first && method == "shader-declarations") ReportUndefinedQueues(name, d);
            return d;
        }

        /// <summary>The Editor's error for each `Queue` value of the shader's SubShaders (its
        /// Fallback chain's too) it does not take, once per value (Unity 6000.0.71f1 Editor,
        /// tests/projects/graphicsgaps queue.errors). The Editor logs it as the shader loads;
        /// Unbound when the shader's declarations are first asked for.</summary>
        static void ReportUndefinedQueues(string name, ShaderDeclarations d)
        {
            if (!d.SubShadersKnown) return;
            HashSet<string> reported = null;
            foreach (var sub in d.SubShaders)
            {
                var queue = Tag(sub.Tags, "Queue");
                if (queue == null || ShaderLab.QueueValue(queue) != null) continue;
                reported ??= new HashSet<string>(StringComparer.Ordinal);
                if (reported.Add(queue)) Debug.LogError(ShaderLab.UndefinedQueueMessage(UnityEngine.Shader.ShownName(name), queue));
            }
        }

        /// <summary>The Editor's error for a selected SubShader's `Queue` value it does not take
        /// when a new pipeline tag selects again, which names no shader (tests/projects/graphicsgaps
        /// queue.errors.unknown).</summary>
        internal static void ReportUndefinedQueueAfterPipelineChange(SubShader active)
        {
            var queue = active != null ? Tag(active.Tags, "Queue") : null;
            if (queue != null && ShaderLab.QueueValue(queue) == null) Debug.LogError(ShaderLab.UndefinedQueueMessage("Unknown", queue));
        }

        /// <summary>All known shader names (built-in and project) reported by the host.</summary>
        internal static string[] AllShaderNames()
        {
            if (s_CallForTests == null && !Native.IsReady) return Array.Empty<string>();
            try
            {
                var json = s_CallForTests != null ? s_CallForTests("shader-list", "") : Native.Call("shader-list", "");
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
                var list = new List<string>(doc.RootElement.GetArrayLength());
                foreach (var el in doc.RootElement.EnumerateArray())
                    if (el.ValueKind == JsonValueKind.String) list.Add(el.GetString() ?? "");
                return list.ToArray();
            }
            catch (Exception e)
            {
                Stubs.Ignored("ShaderDeclarations.AllShaderNames", $"failed to query shader list ({e.Message}); returns empty");
                return Array.Empty<string>();
            }
        }

        static void ParseSubShaderList(JsonElement array, List<SubShader> target, ShaderDeclarations d)
        {
            foreach (var sub in array.EnumerateArray())
            {
                var s = new SubShader();
                Tags(sub.GetProperty("tags"), s.Tags);
                // Optional (an older host sends neither): a missing LOD or `runs` is unknown.
                if (sub.TryGetProperty("lod", out var lod) && lod.ValueKind == JsonValueKind.Number && lod.TryGetInt64(out var l) && l >= 0)
                    s.Lod = (int)Math.Min(l, int.MaxValue);
                s.Runs = sub.TryGetProperty("runs", out var runs) && runs.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? runs.GetBoolean() : null;
                foreach (var pass in sub.GetProperty("passes").EnumerateArray())
                {
                    var passTagsElem = pass.GetProperty("tags");
                    var tags = new Dictionary<string, string>(passTagsElem.GetArrayLength(), StringComparer.Ordinal);
                    Tags(passTagsElem, tags);
                    s.Passes.Add(tags);
                    s.PassNames.Add(pass.TryGetProperty("name", out var passName) && passName.ValueKind == JsonValueKind.String ? passName.GetString() : null);
                    s.ProceduralInstancing.Add(pass.TryGetProperty("procedural_instancing", out var procedural)
                        && procedural.ValueKind is JsonValueKind.True or JsonValueKind.False ? procedural.GetBoolean() : null);
                    s.Instancing.Add(pass.TryGetProperty("instancing", out var instancing)
                        && instancing.ValueKind is JsonValueKind.True or JsonValueKind.False ? instancing.GetBoolean() : null);
                    string[][] sets = null;
                    if (pass.TryGetProperty("keyword_sets", out var choices) && choices.ValueKind == JsonValueKind.Array)
                    {
                        int groupCount = choices.GetArrayLength();
                        sets = groupCount == 0 ? Array.Empty<string[]>() : new string[groupCount][];
                        int gi = 0;
                        foreach (var group in choices.EnumerateArray())
                        {
                            int kwCount = group.GetArrayLength();
                            var names = kwCount == 0 ? Array.Empty<string>() : new string[kwCount];
                            int ki = 0;
                            foreach (var keyword in group.EnumerateArray()) names[ki++] = keyword.GetString();
                            sets[gi++] = names;
                        }
                    }
                    s.KeywordSets.Add(sets);
                    string why = sets == null ? "variant choices not supplied by this host" : "";
                    if (pass.TryGetProperty("keyword_sets_reason", out var choiceReason)
                        && choiceReason.ValueKind == JsonValueKind.String)
                        why = choiceReason.GetString() ?? why;
                    s.KeywordSetReasons.Add(why);
                    d.Transient |= pass.TryGetProperty("keyword_sets_transient", out var retry)
                        && retry.ValueKind == JsonValueKind.True;
                    s.IsGrabPass.Add(pass.TryGetProperty("is_grab_pass", out var grab) && grab.ValueKind == JsonValueKind.True);
                    s.SourceCodes.Add(pass.TryGetProperty("source_code", out var src) && src.ValueKind == JsonValueKind.String ? src.GetString() : null);
                    s.Stages.Add(pass.TryGetProperty("stages", out var st) && st.ValueKind == JsonValueKind.Number && st.TryGetByte(out var stByte) ? stByte : (byte?)null);
                    (string, byte)[] stageKws = null;
                    if (pass.TryGetProperty("stage_keywords", out var sk) && sk.ValueKind == JsonValueKind.Array)
                    {
                        int skCount = sk.GetArrayLength();
                        stageKws = skCount == 0 ? Array.Empty<(string, byte)>() : new (string, byte)[skCount];
                        int si = 0;
                        foreach (var entry in sk.EnumerateArray())
                        {
                            var pairEnum = entry.EnumerateArray();
                            string kName = pairEnum.MoveNext() ? (pairEnum.Current.GetString() ?? "") : "";
                            byte mask = pairEnum.MoveNext() ? pairEnum.Current.GetByte() : (byte)0;
                            stageKws[si++] = (kName, mask);
                        }
                    }
                    s.StageKeywords.Add(stageKws);
                }
                target.Add(s);
            }
        }

        /// <summary>An answer; a known flag that is missing counts as unknown.</summary>
        static ShaderDeclarations Parse(string json)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            bool Flag(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            string text = "";
            if (root.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String) text = reason.GetString() ?? "";
            int? serializedCount = null;
            if (root.TryGetProperty("serialized_subshader_count", out var serCnt) && serCnt.ValueKind == JsonValueKind.Number && serCnt.TryGetInt32(out var sc) && sc >= 0)
                serializedCount = sc;
            bool hasSerKnown = root.TryGetProperty("serialized_subshaders_known", out var serKnownProp)
                && serKnownProp.ValueKind is JsonValueKind.True or JsonValueKind.False;
            bool subKnown = Flag("subshaders_known");
            bool serKnown = hasSerKnown ? serKnownProp.GetBoolean() : subKnown;
            bool supported = !root.TryGetProperty("supported", out var supProp)
                || supProp.ValueKind != JsonValueKind.False;
            var d = new ShaderDeclarations
            {
                Found = Flag("found"),
                Supported = supported,
                SubShadersKnown = subKnown,
                SerializedSubShadersKnown = serKnown,
                SerializedSubShaderCount = serializedCount,
                KeywordsKnown = Flag("keywords_known"),
                Transient = Flag("transient"),
                Reason = text,
            };
            if (d.SubShadersKnown && root.TryGetProperty("subshaders", out var subs) && subs.ValueKind == JsonValueKind.Array)
                ParseSubShaderList(subs, d.SubShaders, d);
            if (root.TryGetProperty("serialized_subshaders", out var serSubs) && serSubs.ValueKind == JsonValueKind.Array)
            {
                ParseSubShaderList(serSubs, d.SerializedSubShaders, d);
                d.SerializedSubShadersKnown = true;
            }
            else if (d.SerializedSubShadersKnown && d.SubShadersKnown)
            {
                int own = Math.Min(d.SerializedSubShaderCount ?? d.SubShaders.Count, d.SubShaders.Count);
                for (int i = 0; i < own; i++) d.SerializedSubShaders.Add(d.SubShaders[i]);
            }
            if (d.KeywordsKnown && root.TryGetProperty("keywords", out var keywords))
                foreach (var k in keywords.EnumerateArray())
                {
                    var name = k.GetProperty("name").GetString() ?? "";
                    if (d.m_Index.ContainsKey(name)) continue;
                    d.m_Index[name] = d.Keywords.Count;
                    d.Keywords.Add(new DeclaredKeyword(name, k.GetProperty("local").GetBoolean(), k.GetProperty("dynamic").GetBoolean()));
                }
            return d;
        }

        static void Tags(JsonElement tags, Dictionary<string, string> into)
        {
            foreach (var pair in tags.EnumerateArray())
            {
                var en = pair.EnumerateArray();
                string key = en.MoveNext() ? (en.Current.GetString() ?? "") : "";
                string val = en.MoveNext() ? (en.Current.GetString() ?? "") : "";
                into[key] = val;
            }
        }

        /// <summary>Tag names Unity stores upper-cased and looks up whatever their case.</summary>
        static readonly string[] s_UpperNames = { "QUEUE", "IGNOREPROJECTOR", "LIGHTMODE", "SHADOWSUPPORT" };

        /// <summary>
        /// Whether a SubShader with this <c>RenderPipeline</c> tag runs under the pipeline tag
        /// (<see cref="UnityEngine.Shader.globalRenderPipeline"/>): one without the tag, or whose
        /// tag lists no name, runs under any; otherwise a comma-separated name of the tag must
        /// equal a comma-separated name of the pipeline tag, as written (no trimming, in case). A
        /// tag name that is a render pipeline's own tag in another case reads as that pipeline's
        /// spelling (<see cref="PipelineTagSpelling"/>). Matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/graphicsgaps select.*. Allocates nothing.
        /// </summary>
        internal static bool RunsUnder(string tag, string pipeline)
        {
            if (tag == null) return true;
            bool named = false;
            var rest = tag.AsSpan();
            while (true)
            {
                int comma = rest.IndexOf(',');
                var part = comma < 0 ? rest : rest[..comma];
                if (part.Length != 0)
                {
                    named = true;
                    if (Lists(pipeline, PipelineTagSpelling(part))) return true;
                }
                if (comma < 0) return !named;
                rest = rest[(comma + 1)..];
            }
        }

        /// <summary>Whether a comma-separated list names <paramref name="name"/> as written.</summary>
        static bool Lists(string list, ReadOnlySpan<char> name)
        {
            var rest = (list ?? "").AsSpan();
            while (true)
            {
                int comma = rest.IndexOf(',');
                var part = comma < 0 ? rest : rest[..comma];
                if (part.Length != 0 && part.SequenceEqual(name)) return true;
                if (comma < 0) return false;
                rest = rest[(comma + 1)..];
            }
        }

        /// <summary>The render pipelines' own shader tags (URP's and HDRP's
        /// <c>renderPipelineShaderTag</c>). The Editor keeps one spelling per tag name, whatever
        /// the case, the first it reads; with URP installed its tag is read before a project's
        /// shaders (tests/projects/graphicsgaps SelD: a "universalpipeline" SubShader runs under
        /// "UniversalPipeline" and not under "universalpipeline"). That HDRP's, or URP's without
        /// the package, is read first is not measured.</summary>
        static readonly string[] s_PipelineTags = { "UniversalPipeline", "HDRenderPipeline" };

        static ReadOnlySpan<char> PipelineTagSpelling(ReadOnlySpan<char> name)
        {
            foreach (var tag in s_PipelineTags)
                if (name.Equals(tag, StringComparison.OrdinalIgnoreCase)) return tag;
            return name;
        }

        /// <summary>A tag's value as Unity stores it (null: none). On Unity 6000.0 tag names match
        /// case-insensitively without allocating (tests/projects/shadersubselection `tagOrder.*`).</summary>
        internal static string Tag(Dictionary<string, string> tags, string name)
        {
            if (name == null) return null;
            if (tags.TryGetValue(name, out var v)) return v;
            if (Compat.ShaderSubShaderSelectionMeasured)
            {
                foreach (var kv in tags)
                    if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
                return null;
            }
            var upper = name.ToUpperInvariant();
            return Array.IndexOf(s_UpperNames, upper) >= 0 && tags.TryGetValue(upper, out v) ? v : null;
        }
    }
}
