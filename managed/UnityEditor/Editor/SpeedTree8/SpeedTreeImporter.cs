using System;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityEditor
{
    /// <summary>
    /// The SpeedTree 7 and 8 importer's settings, read from and written to its .meta section
    /// (<c>SpeedTreeImporter:</c>), with the values the Unity 6000.0.71f1 Editor gives them
    /// (SpeedTree8ImportTests, SpeedTree7FileTests, tests/projects/speedtree7): the per-level
    /// arrays are the levels' <c>lODSettings</c>, the "by default" settings the tree-wide ones.
    /// Property setters are measured on Unity 6000.0.71f1 (<see cref="Compat.SpeedTreeImporterEditsMeasured"/>);
    /// other release families report unsupported. Unbound imports both SpeedTree 7 (<c>.spm</c>)
    /// and SpeedTree 8 (<c>.st</c>) files.
    /// </summary>
    public partial class SpeedTreeImporter : AssetImporter
    {
        static readonly System.Collections.Generic.HashSet<string> s_ImportedAssets =
            new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);

        /// <summary>Whether this session has imported the tree (false while its first import runs).</summary>
        internal bool m_HasImported;
        /// <summary>Scale assigned via <see cref="scaleFactor"/> before the next import/reimport;
        /// after import, <see cref="scaleFactor"/> reads <see cref="ImportScale"/> again.</summary>
        float? m_AssignedScaleFactor;
        /// <summary>Whether <see cref="selectedWindQuality"/> was assigned since the last import/reimport.</summary>
        bool m_SelectedWindAssigned;

        static string ImportKey(string guid, string path)
        {
            if (!string.IsNullOrEmpty(guid)) return "g:" + guid.ToLowerInvariant();
            return string.IsNullOrEmpty(path) ? null : "p:" + path.Replace('\\', '/');
        }

        internal static bool IsImportedAsset(string guid, string path)
        {
            var key = ImportKey(guid, path);
            if (key == null) return false;
            lock (s_ImportedAssets) return s_ImportedAssets.Contains(key);
        }

        /// <summary>Records that this tree finished importing so <see cref="hasImported"/> survives
        /// clean-importer eviction and recreation from <c>.meta</c>.</summary>
        internal void MarkImported()
        {
            m_HasImported = true;
            var key = ImportKey(m_Guid, m_AssetPath);
            if (key != null)
                lock (s_ImportedAssets) s_ImportedAssets.Add(key);
        }

        /// <summary>Clears imported state for this tree (e.g. a corrupt reimport).</summary>
        internal void ClearImported()
        {
            m_HasImported = false;
            ForgetImported(m_Guid, m_AssetPath);
        }

        /// <summary>Removes recorded imported state for a deleted or test-cleaned tree.</summary>
        internal static void ForgetImported(string guid, string path = null)
        {
            lock (s_ImportedAssets)
            {
                if (!string.IsNullOrEmpty(guid)) s_ImportedAssets.Remove("g:" + guid.ToLowerInvariant());
                if (!string.IsNullOrEmpty(path)) s_ImportedAssets.Remove("p:" + path.Replace('\\', '/'));
            }
        }

        internal override bool HasPendingInMemoryEdits =>
            base.HasPendingInMemoryEdits || m_AssignedScaleFactor.HasValue || m_SelectedWindAssigned;

        internal override void ReadSettings(YNode body)
        {
            m_HasImported = IsImportedAsset(m_Guid, m_AssetPath);
        }

        float F(string path, float fallback = 0f) => MetaSettings.Float(m_Settings, path, fallback);
        bool B(string path, bool fallback = false) => MetaSettings.Bool(m_Settings, path, fallback);
        int I(string path, int fallback = 0) => MetaSettings.Int(m_Settings, path, fallback);
        void SetF(string path, float value) { if (m_Settings == null) return; MetaSettings.SetFloat(m_Settings, path, value); Changed(); }
        void SetB(string path, bool value) { if (m_Settings == null) return; MetaSettings.SetBool(m_Settings, path, value); Changed(); }
        void SetI(string path, int value) { if (m_Settings == null) return; MetaSettings.SetInt(m_Settings, path, value); Changed(); }

        void SetC(string path, Color value)
        {
            if (m_Settings == null) return;
            MetaSettings.SetFloat(m_Settings, path + ".r", value.r);
            MetaSettings.SetFloat(m_Settings, path + ".g", value.g);
            MetaSettings.SetFloat(m_Settings, path + ".b", value.b);
            MetaSettings.SetFloat(m_Settings, path + ".a", value.a);
            Changed();
        }

        void SetPerLevel<T>(string member, T[] values, Action<YNode, T> write)
        {
            if (!Compat.SpeedTreeImporterEditsMeasured) { Unsupported(member); return; }
            var levels = Levels;
            if (values == null || values.Length != levels.Length)
                throw new ArgumentException("Array size mismatch.");
            for (int i = 0; i < levels.Length; i++) write(levels[i], values[i]);
            Changed();
        }

        internal void ClearTransientAssignments()
        {
            m_AssignedScaleFactor = null;
            m_SelectedWindAssigned = false;
        }

        internal override void Reimported() => ClearTransientAssignments();

        Color C(string path)
        {
            var node = MetaSettings.Find(m_Settings, path);
            if (node == null) return new Color(0f, 0f, 0f, 0f);
            float Part(string key) => (float)(node.Get(key)?.AsDouble(0) ?? 0);
            return new Color(Part("r"), Part("g"), Part("b"), Part("a"));
        }

        /// <summary>The levels' settings, in level order.</summary>
        YNode[] Levels => MetaSettings.Find(m_Settings, "lODSettings")?.Items ?? Array.Empty<YNode>();

        T[] PerLevel<T>(Func<YNode, T> read)
        {
            var levels = Levels;
            var values = new T[levels.Length];
            for (int i = 0; i < values.Length; i++) values[i] = read(levels[i]);
            return values;
        }

        static bool LevelBool(YNode level, string key) => (level.Get(key)?.AsLong(0) ?? 0) != 0;

        /// <summary>Whether a level overrides the tree's settings: a level of an older .meta
        /// (serializedVersion 6, whose levels have no <c>enableSettingOverride</c> and no tree-wide
        /// settings) always does.</summary>
        static bool LevelOverrides(YNode level) => (level.Get("enableSettingOverride")?.AsLong(1) ?? 1) != 0;

        /// <summary>The tree's selected wind quality; an older .meta without one has its best.</summary>
        int SelectedWindQuality
        {
            get
            {
                int raw = I("selectedWindQuality", I("bestWindQuality"));
                if (Compat.SpeedTreeImporterEditsMeasured && !m_SelectedWindAssigned)
                {
                    int best = I("bestWindQuality");
                    if (best >= 0 && raw > best) return best;
                }
                return raw;
            }
        }

        void Unsupported(string member) => Stubs.NotImplemented("UnityEditor.SpeedTreeImporter." + member);

        public enum MaterialLocation
        {
            External = 0,
            InPrefab = 1,
        }

        public static readonly string[] windQualityNames = { "None", "Fastest", "Fast", "Better", "Best", "Palm" };

        public bool hasImported { get { CheckImporterState("get_hasImported"); return m_HasImported; } }

        /// <summary>The folder External materials come from: the tree's folder, "&lt;name&gt; Materials".</summary>
        public string materialFolderPath
        {
            get
            {
                CheckImporterState("get_materialFolderPath");
                string path = assetPath;
                int slash = path.LastIndexOf('/');
                return (slash >= 0 ? path.Substring(0, slash + 1) : "") + System.IO.Path.GetFileNameWithoutExtension(path) + " Materials";
            }
        }

        public MaterialLocation materialLocation
        {
            get { CheckImporterState("get_materialLocation"); return (MaterialLocation)I("materialLocation", (int)MaterialLocation.InPrefab); }
            set { CheckImporterState("set_materialLocation"); if (Compat.SpeedTreeImporterEditsMeasured) SetI("materialLocation", (int)value); else Unsupported("materialLocation"); }
        }

        /// <summary>Whether the tree is a SpeedTree 8 file (by its extension).</summary>
        public bool isV8
        {
            get { CheckImporterState("get_isV8"); return string.Equals(System.IO.Path.GetExtension(assetPath), ".st", StringComparison.OrdinalIgnoreCase); }
        }

        /// <summary>The render pipeline's SpeedTree shader, else the built-in one.</summary>
        public Shader defaultShader
        {
            get
            {
                CheckImporterState("get_defaultShader");
                var pipeline = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
                var shader = pipeline == null ? null : isV8 ? pipeline.defaultSpeedTree8Shader : pipeline.defaultSpeedTree7Shader;
                return shader != null ? shader : Shader.Find(isV8 ? "Nature/SpeedTree8" : "Nature/SpeedTree");
            }
        }

        /// <summary>SpeedTree 7's billboard shader; none for SpeedTree 8, whose billboards are mesh levels.</summary>
        public Shader defaultBillboardShader
        {
            get { CheckImporterState("get_defaultBillboardShader"); return isV8 ? null : Shader.Find("Nature/SpeedTree Billboard"); }
        }

        /// <summary>The import scale: the unit conversion's (Leave As Is 1, feet, centimetres and
        /// inches to metres, Custom the .meta's <c>scaleFactor</c>); an older .meta without a unit
        /// conversion has its <c>scaleFactor</c> (tests/projects/speedtree8 Card_Units0, Card_Inches,
        /// Card_Custom: the getter answers the scale the import uses).</summary>
        public float scaleFactor
        {
            get { CheckImporterState("get_scaleFactor"); return m_AssignedScaleFactor ?? ImportScale; }
            set
            {
                CheckImporterState("set_scaleFactor");
                if (Compat.SpeedTreeImporterEditsMeasured) { SetF("scaleFactor", value); m_AssignedScaleFactor = value; }
                else Unsupported("scaleFactor");
            }
        }

        public Color mainColor
        {
            get { CheckImporterState("get_mainColor"); return C("mainColor"); }
            set { CheckImporterState("set_mainColor"); if (Compat.SpeedTreeImporterEditsMeasured) SetC("mainColor", value); else Unsupported("mainColor"); }
        }

        // The deprecated specColor and shininess are plain C# properties, as in Unity's C#: an
        // uncreated importer reads clear and 0 where its other members throw (Unity 6000.0.71f1
        // Editor, tests/projects/defaultstate), and they keep what is set.
        [Obsolete("specColor is no longer used and has been deprecated.", true)]
        public Color specColor { get; set; }

        [Obsolete("shininess is no longer used and has been deprecated.", true)]
        public float shininess { get; set; }

        public Color hueVariation
        {
            get { CheckImporterState("get_hueVariation"); return C("hueVariation"); }
            set { CheckImporterState("set_hueVariation"); if (Compat.SpeedTreeImporterEditsMeasured) SetC("hueVariation", value); else Unsupported("hueVariation"); }
        }

        public float alphaTestRef
        {
            get { CheckImporterState("get_alphaTestRef"); return F("alphaTestRef", 0.33f); }
            set { CheckImporterState("set_alphaTestRef"); if (Compat.SpeedTreeImporterEditsMeasured) SetF("alphaTestRef", value); else Unsupported("alphaTestRef"); }
        }

        public bool enableBumpByDefault
        {
            get { CheckImporterState("get_enableBumpByDefault"); return B("enableBumpMapping", true); }
            set { CheckImporterState("set_enableBumpByDefault"); if (Compat.SpeedTreeImporterEditsMeasured) SetB("enableBumpMapping", value); else Unsupported("enableBumpByDefault"); }
        }

        public bool enableHueByDefault
        {
            get { CheckImporterState("get_enableHueByDefault"); return B("enableHueVariation"); }
            set { CheckImporterState("set_enableHueByDefault"); if (Compat.SpeedTreeImporterEditsMeasured) SetB("enableHueVariation", value); else Unsupported("enableHueByDefault"); }
        }

        public bool enableSubsurfaceByDefault
        {
            get { CheckImporterState("get_enableSubsurfaceByDefault"); return B("enableSubsurfaceScattering", true); }
            set { CheckImporterState("set_enableSubsurfaceByDefault"); if (Compat.SpeedTreeImporterEditsMeasured) SetB("enableSubsurfaceScattering", value); else Unsupported("enableSubsurfaceByDefault"); }
        }

        public bool castShadowsByDefault
        {
            get { CheckImporterState("get_castShadowsByDefault"); return B("enableShadowCasting", true); }
            set { CheckImporterState("set_castShadowsByDefault"); if (Compat.SpeedTreeImporterEditsMeasured) SetB("enableShadowCasting", value); else Unsupported("castShadowsByDefault"); }
        }

        public bool receiveShadowsByDefault
        {
            get { CheckImporterState("get_receiveShadowsByDefault"); return B("enableShadowReceiving", true); }
            set { CheckImporterState("set_receiveShadowsByDefault"); if (Compat.SpeedTreeImporterEditsMeasured) SetB("enableShadowReceiving", value); else Unsupported("receiveShadowsByDefault"); }
        }

        public bool useLightProbesByDefault
        {
            get { CheckImporterState("get_useLightProbesByDefault"); return B("enableLightProbes", true); }
            set { CheckImporterState("set_useLightProbesByDefault"); if (Compat.SpeedTreeImporterEditsMeasured) SetB("enableLightProbes", value); else Unsupported("useLightProbesByDefault"); }
        }

        public int reflectionProbeUsagesByDefault
        {
            get { CheckImporterState("get_reflectionProbeUsagesByDefault"); return I("reflectionProbeEnumValue", (int)ReflectionProbeUsage.BlendProbes); }
            set { CheckImporterState("set_reflectionProbeUsagesByDefault"); if (Compat.SpeedTreeImporterEditsMeasured) SetI("reflectionProbeEnumValue", value); else Unsupported("reflectionProbeUsagesByDefault"); }
        }

        public int bestWindQuality
        {
            get { CheckImporterState("get_bestWindQuality"); return I("bestWindQuality"); }
        }

        public int selectedWindQuality
        {
            get { CheckImporterState("get_selectedWindQuality"); return SelectedWindQuality; }
            set
            {
                CheckImporterState("set_selectedWindQuality");
                if (Compat.SpeedTreeImporterEditsMeasured) { SetI("selectedWindQuality", value); m_SelectedWindAssigned = true; }
                else Unsupported("selectedWindQuality");
            }
        }

        public bool generateRigidbody
        {
            get { CheckImporterState("get_generateRigidbody"); return B("generateRigidbody", true); }
            set { CheckImporterState("set_generateRigidbody"); if (Compat.SpeedTreeImporterEditsMeasured) SetB("generateRigidbody", value); else Unsupported("generateRigidbody"); }
        }

        public bool generateColliders
        {
            get { CheckImporterState("get_generateColliders"); return B("generateColliders", true); }
            set { CheckImporterState("set_generateColliders"); if (Compat.SpeedTreeImporterEditsMeasured) SetB("generateColliders", value); else Unsupported("generateColliders"); }
        }

        public bool hasBillboard
        {
            get { CheckImporterState("get_hasBillboard"); return B("hasBillboard"); }
        }

        public bool enableSmoothLODTransition
        {
            get { CheckImporterState("get_enableSmoothLODTransition"); return B("enableSmoothLODTransition", true); }
            set { CheckImporterState("set_enableSmoothLODTransition"); if (Compat.SpeedTreeImporterEditsMeasured) SetB("enableSmoothLODTransition", value); else Unsupported("enableSmoothLODTransition"); }
        }

        public bool animateCrossFading
        {
            get { CheckImporterState("get_animateCrossFading"); return B("animateCrossFading", true); }
            set { CheckImporterState("set_animateCrossFading"); if (Compat.SpeedTreeImporterEditsMeasured) SetB("animateCrossFading", value); else Unsupported("animateCrossFading"); }
        }

        public float billboardTransitionCrossFadeWidth
        {
            get { CheckImporterState("get_billboardTransitionCrossFadeWidth"); return F("billboardTransitionCrossFadeWidth", 0.25f); }
            set { CheckImporterState("set_billboardTransitionCrossFadeWidth"); if (Compat.SpeedTreeImporterEditsMeasured) SetF("billboardTransitionCrossFadeWidth", value); else Unsupported("billboardTransitionCrossFadeWidth"); }
        }

        public float fadeOutWidth
        {
            get { CheckImporterState("get_fadeOutWidth"); return F("fadeOutWidth", 0.25f); }
            set { CheckImporterState("set_fadeOutWidth"); if (Compat.SpeedTreeImporterEditsMeasured) SetF("fadeOutWidth", value); else Unsupported("fadeOutWidth"); }
        }

        public bool[] enableSettingOverride
        {
            get { CheckImporterState("get_enableSettingOverride"); return PerLevel(LevelOverrides); }
            set { CheckImporterState("set_enableSettingOverride"); SetPerLevel("enableSettingOverride", value, (l, v) => MetaSettings.SetBool(l, "enableSettingOverride", v)); }
        }

        public float[] LODHeights
        {
            get { CheckImporterState("get_LODHeights"); return PerLevel(l => (float)(l.Get("height")?.AsDouble(0) ?? 0)); }
            set { CheckImporterState("set_LODHeights"); SetPerLevel("LODHeights", value, (l, v) => MetaSettings.SetFloat(l, "height", v)); }
        }

        public bool[] castShadows
        {
            get { CheckImporterState("get_castShadows"); return PerLevel(l => LevelBool(l, "castShadows")); }
            set { CheckImporterState("set_castShadows"); SetPerLevel("castShadows", value, (l, v) => MetaSettings.SetBool(l, "castShadows", v)); }
        }

        public bool[] receiveShadows
        {
            get { CheckImporterState("get_receiveShadows"); return PerLevel(l => LevelBool(l, "receiveShadows")); }
            set { CheckImporterState("set_receiveShadows"); SetPerLevel("receiveShadows", value, (l, v) => MetaSettings.SetBool(l, "receiveShadows", v)); }
        }

        public bool[] useLightProbes
        {
            get { CheckImporterState("get_useLightProbes"); return PerLevel(l => LevelBool(l, "useLightProbes")); }
            set { CheckImporterState("set_useLightProbes"); SetPerLevel("useLightProbes", value, (l, v) => MetaSettings.SetBool(l, "useLightProbes", v)); }
        }

        public ReflectionProbeUsage[] reflectionProbeUsages
        {
            get { CheckImporterState("get_reflectionProbeUsages"); return PerLevel(l => (ReflectionProbeUsage)(int)(l.Get("reflectionProbeUsage")?.AsLong(0) ?? 0)); }
            set { CheckImporterState("set_reflectionProbeUsages"); SetPerLevel("reflectionProbeUsages", value, (l, v) => MetaSettings.SetInt(l, "reflectionProbeUsage", (int)v)); }
        }

        public bool[] enableBump
        {
            get { CheckImporterState("get_enableBump"); return PerLevel(l => LevelBool(l, "enableBump")); }
            set { CheckImporterState("set_enableBump"); SetPerLevel("enableBump", value, (l, v) => MetaSettings.SetBool(l, "enableBump", v)); }
        }

        public bool[] enableHue
        {
            get { CheckImporterState("get_enableHue"); return PerLevel(l => LevelBool(l, "enableHue")); }
            set { CheckImporterState("set_enableHue"); SetPerLevel("enableHue", value, (l, v) => MetaSettings.SetBool(l, "enableHue", v)); }
        }

        public bool[] enableSubsurface
        {
            get { CheckImporterState("get_enableSubsurface"); return PerLevel(l => LevelBool(l, "enableSubsurface")); }
            set { CheckImporterState("set_enableSubsurface"); SetPerLevel("enableSubsurface", value, (l, v) => MetaSettings.SetBool(l, "enableSubsurface", v)); }
        }

        public int[] windQualities
        {
            get { CheckImporterState("get_windQualities"); return PerLevel(l => (int)(l.Get("windQuality")?.AsLong(0) ?? 0)); }
            set { CheckImporterState("set_windQualities"); SetPerLevel("windQualities", value, (l, v) => MetaSettings.SetInt(l, "windQuality", v)); }
        }

        /// <summary>The level of detail settings the import uses: the level's own when it overrides
        /// them, else the tree-wide ones.</summary>
        internal readonly struct Level
        {
            internal readonly float Height;
            internal readonly bool CastShadows, ReceiveShadows, UseLightProbes, EnableBump, EnableHue, EnableSubsurface;
            internal readonly ReflectionProbeUsage ReflectionProbes;
            internal readonly int WindQuality;
            internal readonly bool Overrides;

            internal Level(SpeedTreeImporter importer, YNode level)
            {
                Height = (float)(level.Get("height")?.AsDouble(0) ?? 0);
                Overrides = LevelOverrides(level);
                // A level that does not override takes the tree's selected wind quality (equal to
                // every measured level's own).
                WindQuality = Overrides ? (int)(level.Get("windQuality")?.AsLong(0) ?? 0) : importer.SelectedWindQuality;
                if (Overrides)
                {
                    CastShadows = LevelBool(level, "castShadows");
                    ReceiveShadows = LevelBool(level, "receiveShadows");
                    UseLightProbes = LevelBool(level, "useLightProbes");
                    ReflectionProbes = (ReflectionProbeUsage)(int)(level.Get("reflectionProbeUsage")?.AsLong(0) ?? 0);
                    EnableBump = LevelBool(level, "enableBump");
                    EnableHue = LevelBool(level, "enableHue");
                    EnableSubsurface = LevelBool(level, "enableSubsurface");
                }
                else
                {
                    CastShadows = importer.B("enableShadowCasting", true);
                    ReceiveShadows = importer.B("enableShadowReceiving", true);
                    UseLightProbes = importer.B("enableLightProbes", true);
                    ReflectionProbes = (ReflectionProbeUsage)importer.I("reflectionProbeEnumValue", (int)ReflectionProbeUsage.BlendProbes);
                    EnableBump = importer.B("enableBumpMapping", true);
                    EnableHue = importer.B("enableHueVariation");
                    EnableSubsurface = importer.B("enableSubsurfaceScattering", true);
                }
            }
        }

        internal Level[] ImportLevels()
        {
            var levels = Levels;
            var result = new Level[levels.Length];
            for (int i = 0; i < result.Length; i++) result[i] = new Level(this, levels[i]);
            return result;
        }

        internal float ImportScale
        {
            get
            {
                if (MetaSettings.Find(m_Settings, "unitConversionEnumValue") == null) return F("scaleFactor", 1f);
                switch (I("unitConversionEnumValue"))
                {
                    case 0: return 1f;
                    case 1: return UnityEditor.SpeedTree.Importer.SpeedTreeConstants.kFeetToMetersRatio;
                    case 2: return UnityEditor.SpeedTree.Importer.SpeedTreeConstants.kCentimetersToMetersRatio;
                    case 3: return UnityEditor.SpeedTree.Importer.SpeedTreeConstants.kInchesToMetersRatio;
                    default: return F("scaleFactor", 1f);
                }
            }
        }

        /// <summary>The settings' file id kind: 0 class number counters, 1 names, 2 hierarchy paths.</summary>
        internal int FileIdType => I("fileIDType");
        internal int MotionVectorMode => I("motionVectorModeEnumValue", isV8 ? (int)MotionVectorGenerationMode.Object : -1);
    }
}
