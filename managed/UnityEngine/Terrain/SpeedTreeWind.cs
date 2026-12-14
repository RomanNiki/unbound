using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>The wind configuration of a SpeedTree tree (its importer makes one). Each wind asset
    /// keeps one wind its trees draw with, from its creation until it is destroyed
    /// (<see cref="SpeedTreeWindSystem"/>): a SpeedTree 9 asset's <see cref="Wind"/>, a SpeedTree 8
    /// tree's asset's (version 0, the <see cref="Config8"/> of its file) <see cref="Wind8"/>.</summary>
    [ClassId(228)]
    [ExcludeFromPreset]
    public partial class SpeedTreeWindAsset : Object
    {
        int m_Version;
        internal SpeedTreeWindConfig9 Config;
        /// <summary>A SpeedTree 8 tree's wind configuration (null for SpeedTree 9).</summary>
        internal readonly SpeedTreeWindConfig8 Config8;
        internal readonly SpeedTreeWindState Wind = new SpeedTreeWindState();
        /// <summary>A SpeedTree 8 tree's wind (null for SpeedTree 9).</summary>
        internal readonly SpeedTree8WindState Wind8;
        internal System.Collections.Generic.Dictionary<int, object> m_SharedWindStaticProps;
        internal System.Collections.Generic.Dictionary<int, object> m_SharedWindMotionProps;
        internal int m_SharedWindStaticEpoch;
        internal int m_SharedWindMotionEpoch;
        internal DrawPropertyBuffer m_SharedWindStaticBuffer;
        internal DrawPropertyBuffer m_SharedWindMotionBuffer;
        internal int m_SharedWindStaticBufferEpoch;
        internal int m_SharedWindMotionBufferEpoch;
        internal int m_NativeWindIndex = -1;

        internal SpeedTreeWindAsset(int version, SpeedTreeWindConfig9 config)
        {
            m_Version = version;
            Config = config;
            SpeedTreeWindSystem.Register(this);
        }

        /// <summary>A SpeedTree 8 tree's wind asset: version 0 (the Unity 6000.0.71f1 Editor's
        /// for a .st file, SpeedTree8ImportTests).</summary>
        internal SpeedTreeWindAsset(SpeedTreeWindConfig8 config)
        {
            m_Version = 0;
            Config8 = config;
            Wind8 = new SpeedTree8WindState();
            SpeedTreeWindSystem.Register(this);
        }

        /// <summary>Whether the asset holds a SpeedTree 8 tree's wind.</summary>
        internal bool IsSpeedTree8 => Config8 != null;

        internal override void OnEngineDestroy()
        {
            base.OnEngineDestroy();
            SpeedTreeWindSystem.Unregister(this);
        }

        public int Version
        {
            get { ThrowIfUncreated(); return m_Version; }
            set { ThrowIfUncreated(); m_Version = value; }
        }
    }

    /// <summary>The wind parameters of a SpeedTree 9 tree (Unity 6000.0.71f1's layout).</summary>
    internal unsafe partial struct SpeedTreeWindConfig9
    {
        /// <summary>The release's defaults (the gust and response settings; curves and switches
        /// zero).</summary>
        public SpeedTreeWindConfig9()
        {
            strengthResponse = 5f;
            directionResponse = 2.5f;
            gustStrengthMin = 0.5f;
            gustStrengthMax = 1f;
            gustDurationMin = 1f;
            gustDurationMax = 4f;
            gustRiseScalar = 1f;
            gustFallScalar = 1f;
            branch1StretchLimit = 1f;
            branch2StretchLimit = 1f;
            importScale = 1f;
        }

        public float strengthResponse;
        public float directionResponse;
        public float gustFrequency;
        public float gustStrengthMin;
        public float gustStrengthMax;
        public float gustDurationMin;
        public float gustDurationMax;
        public float gustRiseScalar;
        public float gustFallScalar;
        public float branch1StretchLimit;
        public float branch2StretchLimit;
        public float sharedHeightStart;
        public fixed float bendShared[20];
        public fixed float oscillationShared[20];
        public fixed float speedShared[20];
        public fixed float turbulenceShared[20];
        public fixed float flexibilityShared[20];
        public float independenceShared;
        public fixed float bendBranch1[20];
        public fixed float oscillationBranch1[20];
        public fixed float speedBranch1[20];
        public fixed float turbulenceBranch1[20];
        public fixed float flexibilityBranch1[20];
        public float independenceBranch1;
        public fixed float bendBranch2[20];
        public fixed float oscillationBranch2[20];
        public fixed float speedBranch2[20];
        public fixed float turbulenceBranch2[20];
        public fixed float flexibilityBranch2[20];
        public float independenceBranch2;
        public fixed float planarRipple[20];
        public fixed float directionalRipple[20];
        public fixed float speedRipple[20];
        public fixed float flexibilityRipple[20];
        public float independenceRipple;
        public float shimmerRipple;
        public float treeExtentX;
        public float treeExtentY;
        public float treeExtentZ;
        public float windIndependence;
        public int doShared;
        public int doBranch1;
        public int doBranch2;
        public int doRipple;
        public int doShimmer;
        public int lodFade;
        public float importScale;

        /// <summary>Whether any wind part is on (shimmer goes with ripple).</summary>
        public readonly bool IsWindEnabled => doShared != 0 || doBranch1 != 0 || doBranch2 != 0 || doRipple != 0;
    }

    /// <summary>A tree's component: the SpeedTree 9 importer gives each level of detail one, with
    /// the tree's wind asset; its renderer draws with the asset's wind.</summary>
    [ClassId(193)]
    [ExcludeFromPreset]
    public sealed partial class Tree : Component
    {
        SpeedTreeWindAsset m_WindAsset;
        /// <summary>Whether the tree's renderer has been drawn while the world had wind (until
        /// then it draws with zero wind constants).</summary>
        internal bool m_DrawnWithWind;
        /// <summary>The tree's local wind (spherical zones reach it), if it has one.</summary>
        internal SpeedTreeWindSystem.LocalWind m_LocalWind;
        /// <summary>Reusable boxed <c>_Wind</c> vector for non-SpeedTree <see cref="Tree"/> components
        /// (updated in place via <see cref="System.Runtime.CompilerServices.Unsafe.Unbox{T}"/>).</summary>
        object m_SimpleWindBox;

        internal object SimpleWindBox() => m_SimpleWindBox ??= (object)Vector4.zero;

        public Tree() { }

        public SpeedTreeWindAsset windAsset
        {
            get => m_WindAsset;
            set
            {
                // A local wind belongs to the asset it started from.
                if (!ReferenceEquals(value, m_WindAsset))
                {
                    SpeedTreeWindSystem.Detach(this);
                    m_WindAsset = value;
                    SpeedTreeWindSystem.TreeWindAssetChanged();
                    return;
                }
                m_WindAsset = value;
            }
        }

        /// <summary>Whether the tree refers to a wind asset (Unity 6000.0.71f1,
        /// tests/projects/speedtree9wind; a reference to a destroyed asset still counts, which
        /// is unmeasured).</summary>
        public bool hasSpeedTreeWind => m_WindAsset is not null;

        internal override void OnEngineEnable() => SpeedTreeWindSystem.TreeEnabled(this);

        internal override void OnEngineDisable() => SpeedTreeWindSystem.TreeDisabled(this);

        /// <summary>A destroyed tree leaves its local wind (an inactive one gets no disable).</summary>
        internal override void OnEngineDestroy()
        {
            base.OnEngineDestroy();
            SpeedTreeWindSystem.Detach(this);
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            var wind = body.Ref("m_SpeedTreeWindAsset");
            m_WindAsset = wind.IsNull ? null : resolver.Resolve(wind, typeof(SpeedTreeWindAsset)) as SpeedTreeWindAsset;
        }

        internal override void CopyFrom(Component source, System.Func<Object, Object> remap) =>
            m_WindAsset = ((Tree)source).m_WindAsset;

        internal override void WriteSerialized(UnityYamlWriter.Writer w) => w.Ref("m_SpeedTreeWindAsset", m_WindAsset);
    }
}
