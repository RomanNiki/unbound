using System;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityEditor
{
    public enum TerrainDetailMeshRenderMode
    {
        VertexLit,
        Grass,
    }

    /// <summary>Base wizard for terrain dialogs, matching Unity 6000.0.71f1
    /// (<c>tests/projects/terrainwizardslayers</c>).</summary>
    public partial class TerrainWizard : ScriptableWizard
    {
        internal const int kMaxResolution = 4097;

        internal Terrain terrain;

        public TerrainWizard()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainWizard.ctor");
        }

        internal TerrainData terrainData
        {
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            get
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainWizard.terrainData");
                    return default;
                }
                if (terrain != null)
                    return terrain.terrainData;
                return null;
            }
        }

        internal bool TerrainDataIsPersistent
        {
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            get
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainWizard.TerrainDataIsPersistent");
                    return default;
                }
                return EditorUtility.IsPersistent(terrainData);
            }
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        internal virtual void OnWizardUpdate()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainWizard.OnWizardUpdate");
                return;
            }
            isValid = true;
            errorString = "";
            if (terrain == null || terrain.terrainData == null)
            {
                isValid = false;
                errorString = "Terrain does not exist";
            }
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public void ResetDefaults(Terrain terrain)
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainWizard.ResetDefaults");
                return;
            }
            this.terrain = terrain;
            OnWizardUpdate();
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        internal void FlushHeightmapModification()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainWizard.FlushHeightmapModification");
                return;
            }
            terrain.Flush();
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public static T DisplayTerrainWizard<T>(string title, string button) where T : TerrainWizard
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainWizard.DisplayTerrainWizard");
                return default;
            }
            var treeWizards = Resources.FindObjectsOfTypeAll<T>();
            if (treeWizards.Length > 0)
            {
                var wizard = treeWizards[0];
                wizard.titleContent = EditorGUIUtility.TextContent(title);
                wizard.createButtonName = button;
                wizard.otherButtonName = "";
                wizard.Focus();
                return wizard;
            }
            return DisplayWizard<T>(title, button);
        }
    }

    internal partial class DetailWizardSharedStyles
    {
        public readonly GUIStyle helpBoxBig;
        public readonly GUIContent noiseSeed;
        public readonly GUIContent noiseSpread;
        public readonly GUIContent detailDensity;
        public readonly GUIContent holeEdgePadding;
        public readonly GUIContent useDensityScaling;
        public readonly GUIContent alignToGround;
        public readonly GUIContent positionJitter;

        public DetailWizardSharedStyles()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.DetailWizardSharedStyles.ctor");
                return;
            }
            noiseSeed = EditorGUIUtility.TrTextContent("Noise Seed", "Specifies the random seed value for detail object placement.");
            noiseSpread = EditorGUIUtility.TrTextContent("Noise Spread", "Controls the spatial frequency of the noise pattern used to vary the scale and color of the detail objects.");
            detailDensity = EditorGUIUtility.TrTextContent("Detail density", "Controls detail density for this detail prototype, relative to it's size. Only enabled in \"Coverage\" detail scatter mode.");
            holeEdgePadding = EditorGUIUtility.TrTextContent("Hole Edge Padding (%)", "Controls how far away detail objects are from the edge of the hole area.\n\nSpecify this value as a percentage of the detail width, which determines the radius of the circular area around the detail object used for hole testing.");
            useDensityScaling = EditorGUIUtility.TrTextContent("Affected by Density Scale", "Toggles whether or not this detail prototype should be affected by the global density scaling setting in the Terrain settings.");
            alignToGround = EditorGUIUtility.TrTextContent("Align To Ground (%)", "Rotate detail axis to ground normal direction.");
            positionJitter = EditorGUIUtility.TrTextContent("Position Jitter (%)", "Controls the randomness of the detail distribution, from ordered to random. Only available when legacy distribution in Quality Settings is turned off.");
            helpBoxBig = new GUIStyle("HelpBox")
            {
                fontSize = EditorStyles.label.fontSize
            };
        }

        static DetailWizardSharedStyles s_Styles;

        public static DetailWizardSharedStyles Instance
        {
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            get
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.DetailWizardSharedStyles.Instance");
                    return default;
                }
                return s_Styles ??= new DetailWizardSharedStyles();
            }
        }

        internal static void ClearDomainState() => s_Styles = null;
    }

    /// <summary>Wizard for adding and editing mesh detail prototypes on a <see cref="Terrain"/>,
    /// matching Unity 6000.0.71f1 (<c>tests/projects/terrainwizardslayers</c>).</summary>
    public partial class TerrainDetailMeshWizard : TerrainWizard
    {
        GameObject m_DetailPrefab;
        float m_MinWidth;
        float m_MaxWidth;
        float m_MinHeight;
        float m_MaxHeight;
        int m_NoiseSeed;
        float m_NoiseSpread;
        float m_DetailDensity;
        float m_HoleEdgePadding;
        Color m_HealthyColor;
        Color m_DryColor;
        TerrainDetailMeshRenderMode m_RenderMode;
        bool m_UseInstancing;
        bool m_UseDensityScaling;
        float m_AlignToGround;
        float positionJitter;
        float m_TargetCoverage;
        int m_PrototypeIndex = -1;

        public TerrainDetailMeshWizard()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainDetailMeshWizard.ctor");
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public void OnEnable()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainDetailMeshWizard.OnEnable");
                return;
            }
            minSize = new Vector2(400, 400);
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public void ResetDefaults(Terrain terrain, int index)
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainDetailMeshWizard.ResetDefaults");
                return;
            }
            base.terrain = terrain;
            m_PrototypeIndex = index;
            DetailPrototype prototype;
            if (m_PrototypeIndex == -1)
            {
                prototype = new DetailPrototype()
                {
                    renderMode = DetailRenderMode.VertexLit,
                    noiseSeed = UnityEngine.Random.Range(1, int.MaxValue),
                    useInstancing = true,
                    useDensityScaling = true
                };
            }
            else
                prototype = base.terrain.terrainData.detailPrototypes[m_PrototypeIndex];

            m_DetailPrefab = prototype.prototype;
            m_MinWidth = prototype.minWidth;
            m_MaxWidth = prototype.maxWidth;
            m_MinHeight = prototype.minHeight;
            m_MaxHeight = prototype.maxHeight;
            m_NoiseSeed = prototype.noiseSeed;
            m_NoiseSpread = prototype.noiseSpread;
            m_DetailDensity = prototype.density;
            m_HoleEdgePadding = Mathf.Clamp01(prototype.holeEdgePadding) * 100.0f;
            m_HealthyColor = prototype.healthyColor;
            m_DryColor = prototype.dryColor;
            switch (prototype.renderMode)
            {
                case DetailRenderMode.GrassBillboard:
                    Debug.LogError("Detail meshes can't be rendered as billboards");
                    m_RenderMode = TerrainDetailMeshRenderMode.Grass;
                    break;
                case DetailRenderMode.Grass:
                    m_RenderMode = TerrainDetailMeshRenderMode.Grass;
                    break;
                case DetailRenderMode.VertexLit:
                    m_RenderMode = TerrainDetailMeshRenderMode.VertexLit;
                    break;
            }
            m_UseInstancing = prototype.useInstancing;
            m_UseDensityScaling = prototype.useDensityScaling;
            m_AlignToGround = Mathf.Clamp01(prototype.alignToGround) * 100.0f;
            positionJitter = Mathf.Clamp01(prototype.positionJitter) * 100.0f;
            m_TargetCoverage = prototype.targetCoverage;

            OnWizardUpdate();
        }

        DetailRenderMode ComputeRenderMode()
            => m_RenderMode == TerrainDetailMeshRenderMode.Grass && !m_UseInstancing ? DetailRenderMode.Grass : DetailRenderMode.VertexLit;

        DetailPrototype MakePrototype()
        {
            return new DetailPrototype
            {
                prototype = m_DetailPrefab,
                prototypeTexture = null,
                minWidth = m_MinWidth,
                maxWidth = m_MaxWidth,
                minHeight = m_MinHeight,
                maxHeight = m_MaxHeight,
                noiseSeed = m_NoiseSeed,
                noiseSpread = m_NoiseSpread,
                holeEdgePadding = m_HoleEdgePadding / 100.0f,
                density = m_DetailDensity,
                healthyColor = m_HealthyColor,
                dryColor = m_DryColor,
                renderMode = ComputeRenderMode(),
                usePrototypeMesh = true,
                useInstancing = m_UseInstancing,
                useDensityScaling = m_UseDensityScaling,
                alignToGround = m_AlignToGround / 100.0f,
                positionJitter = positionJitter / 100.0f,
                targetCoverage = m_TargetCoverage
            };
        }

        void DoApply()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured || terrainData == null)
                return;

            DetailPrototype[] prototypes = terrainData.detailPrototypes;
            if (m_PrototypeIndex == -1)
            {
                DetailPrototype[] newarray = new DetailPrototype[prototypes.Length + 1];
                Array.Copy(prototypes, 0, newarray, 0, prototypes.Length);
                m_PrototypeIndex = prototypes.Length;
                prototypes = newarray;
            }
            prototypes[m_PrototypeIndex] = MakePrototype();

            terrainData.detailPrototypes = prototypes;
            EditorUtility.SetDirty(terrainData);
        }

        void OnWizardCreate()
        {
            DoApply();
        }

        void OnWizardOtherButton()
        {
            DoApply();
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        internal override void OnWizardUpdate()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainDetailMeshWizard.OnWizardUpdate");
                return;
            }
            base.OnWizardUpdate();

            if (!isValid)
                return;

            if (!MakePrototype().Validate(out var errorMessage))
            {
                errorString = errorMessage;
                isValid = false;
            }
            else if (m_PrototypeIndex != -1)
            {
                DoApply();
            }
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        protected override bool DrawWizardGUI()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainDetailMeshWizard.DrawWizardGUI");
                return default;
            }
            EditorGUI.BeginChangeCheck();

            m_DetailPrefab = EditorGUILayout.ObjectField("Detail Prefab", m_DetailPrefab, typeof(GameObject), !TerrainDataIsPersistent) as GameObject;
            GUI.enabled = terrainData.detailScatterMode == DetailScatterMode.CoverageMode;
            GUI.enabled = true;
            m_AlignToGround = EditorGUILayout.Slider(DetailWizardSharedStyles.Instance.alignToGround, m_AlignToGround, 0, 100);
            GUI.enabled = !QualitySettings.useLegacyDetailDistribution;
            positionJitter = EditorGUILayout.Slider(DetailWizardSharedStyles.Instance.positionJitter, positionJitter, 0, 100);
            GUI.enabled = true;
            m_MinWidth = EditorGUILayout.FloatField("Min Width", m_MinWidth);
            m_MaxWidth = EditorGUILayout.FloatField("Max Width", m_MaxWidth);
            m_MinHeight = EditorGUILayout.FloatField("Min Height", m_MinHeight);
            m_MaxHeight = EditorGUILayout.FloatField("Max Height", m_MaxHeight);
            m_NoiseSeed = EditorGUILayout.IntField(DetailWizardSharedStyles.Instance.noiseSeed, m_NoiseSeed);
            m_NoiseSpread = EditorGUILayout.FloatField(DetailWizardSharedStyles.Instance.noiseSpread, m_NoiseSpread);
            m_HoleEdgePadding = EditorGUILayout.Slider(DetailWizardSharedStyles.Instance.holeEdgePadding, m_HoleEdgePadding, 0, 100);

            GUI.enabled = terrainData.detailScatterMode == DetailScatterMode.CoverageMode;
            m_DetailDensity = EditorGUILayout.Slider(DetailWizardSharedStyles.Instance.detailDensity, m_DetailDensity, 0, 5);
            GUI.enabled = true;

            if (!m_UseInstancing)
            {
                m_HealthyColor = EditorGUILayout.ColorField("Healthy Color", m_HealthyColor);
                m_DryColor = EditorGUILayout.ColorField("Dry Color", m_DryColor);
            }

            if (m_UseInstancing)
            {
                EditorGUI.BeginDisabled(true);
                EditorGUILayout.EnumPopup("Render Mode", TerrainDetailMeshRenderMode.VertexLit);
                EditorGUI.EndDisabled();
            }
            else
                m_RenderMode = (TerrainDetailMeshRenderMode)EditorGUILayout.EnumPopup("Render Mode", m_RenderMode);

            m_UseInstancing = EditorGUILayout.Toggle("Use GPU Instancing", m_UseInstancing);
            if (m_UseInstancing)
                EditorGUILayout.HelpBox("Using GPU Instancing would enable using the Material you set on the prefab.", MessageType.Info);

            m_UseDensityScaling = EditorGUILayout.Toggle(DetailWizardSharedStyles.Instance.useDensityScaling, m_UseDensityScaling);

            if (!DetailPrototype.IsModeSupportedByRenderPipeline(ComputeRenderMode(), m_UseInstancing, out var message))
                EditorGUILayout.LabelField(EditorGUIUtility.TempContent(message, EditorGUIUtility.GetHelpIcon(MessageType.Error)), DetailWizardSharedStyles.Instance.helpBoxBig);

            return EditorGUI.EndChangeCheck();
        }
    }

    /// <summary>Wizard for adding and editing texture/grass detail prototypes on a <see cref="Terrain"/>,
    /// matching Unity 6000.0.71f1 (<c>tests/projects/terrainwizardslayers</c>).</summary>
    public partial class TerrainDetailTextureWizard : TerrainWizard
    {
        Texture2D m_DetailTexture;
        float m_MinWidth;
        float m_MaxWidth;
        float m_MinHeight;
        float m_MaxHeight;
        int m_NoiseSeed;
        float m_NoiseSpread;
        float m_DetailDensity;
        float m_HoleEdgePadding;
        Color m_HealthyColor;
        Color m_DryColor;
        bool m_Billboard;
        bool m_UseDensityScaling;
        float m_AlignToGround;
        float m_PositionJitter;
        int m_PrototypeIndex = -1;

        public TerrainDetailTextureWizard()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainDetailTextureWizard.ctor");
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public void OnEnable()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainDetailTextureWizard.OnEnable");
                return;
            }
            minSize = new Vector2(400, 400);
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public void ResetDefaults(Terrain terrain, int index)
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainDetailTextureWizard.ResetDefaults");
                return;
            }
            base.terrain = terrain;

            m_PrototypeIndex = index;
            DetailPrototype prototype;
            if (m_PrototypeIndex == -1)
            {
                prototype = new DetailPrototype();
                prototype.noiseSeed = UnityEngine.Random.Range(1, int.MaxValue);
                prototype.renderMode = DetailRenderMode.GrassBillboard;
                prototype.useDensityScaling = true;
                if (GraphicsSettings.currentRenderPipeline != null && GraphicsSettings.GetDefaultShader(DefaultShaderType.TerrainDetailGrassBillboard) == null)
                    prototype.renderMode = DetailRenderMode.Grass;
            }
            else
                prototype = base.terrain.terrainData.detailPrototypes[m_PrototypeIndex];

            m_DetailTexture = prototype.prototypeTexture;
            m_MinWidth = prototype.minWidth;
            m_MaxWidth = prototype.maxWidth;
            m_MinHeight = prototype.minHeight;
            m_MaxHeight = prototype.maxHeight;
            m_NoiseSeed = prototype.noiseSeed;
            m_NoiseSpread = prototype.noiseSpread;
            m_DetailDensity = prototype.density;
            m_HoleEdgePadding = Mathf.Clamp01(prototype.holeEdgePadding) * 100.0f;
            m_HealthyColor = prototype.healthyColor;
            m_DryColor = prototype.dryColor;
            m_Billboard = prototype.renderMode == DetailRenderMode.GrassBillboard;
            m_UseDensityScaling = prototype.useDensityScaling;
            m_AlignToGround = Mathf.Clamp01(prototype.alignToGround) * 100.0f;
            m_PositionJitter = Mathf.Clamp01(prototype.positionJitter) * 100.0f;

            OnWizardUpdate();
        }

        static DetailRenderMode ComputeRenderMode(bool billboard)
            => billboard ? DetailRenderMode.GrassBillboard : DetailRenderMode.Grass;

        DetailPrototype MakePrototype()
        {
            return new DetailPrototype
            {
                prototype = null,
                prototypeTexture = m_DetailTexture,
                minWidth = m_MinWidth,
                maxWidth = m_MaxWidth,
                minHeight = m_MinHeight,
                maxHeight = m_MaxHeight,
                noiseSeed = m_NoiseSeed,
                noiseSpread = m_NoiseSpread,
                density = m_DetailDensity,
                holeEdgePadding = m_HoleEdgePadding / 100.0f,
                healthyColor = m_HealthyColor,
                dryColor = m_DryColor,
                renderMode = ComputeRenderMode(m_Billboard),
                usePrototypeMesh = false,
                useInstancing = false,
                useDensityScaling = m_UseDensityScaling,
                alignToGround = m_AlignToGround / 100.0f,
                positionJitter = m_PositionJitter / 100.0f
            };
        }

        void DoApply()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured || terrainData == null)
                return;

            DetailPrototype[] prototypes = terrainData.detailPrototypes;
            if (m_PrototypeIndex == -1)
            {
                DetailPrototype[] newarray = new DetailPrototype[prototypes.Length + 1];
                Array.Copy(prototypes, 0, newarray, 0, prototypes.Length);
                m_PrototypeIndex = prototypes.Length;
                prototypes = newarray;
            }
            prototypes[m_PrototypeIndex] = MakePrototype();

            terrainData.detailPrototypes = prototypes;
            EditorUtility.SetDirty(terrainData);
        }

        void OnWizardCreate()
        {
            DoApply();
        }

        void OnWizardOtherButton()
        {
            DoApply();
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        internal override void OnWizardUpdate()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainDetailTextureWizard.OnWizardUpdate");
                return;
            }
            m_MinHeight = Mathf.Max(0f, m_MinHeight);
            m_MaxHeight = Mathf.Max(m_MinHeight, m_MaxHeight);
            m_MinWidth = Mathf.Max(0f, m_MinWidth);
            m_MaxWidth = Mathf.Max(m_MinWidth, m_MaxWidth);

            base.OnWizardUpdate();

            if (!isValid)
                return;

            if (!MakePrototype().Validate(out var errorMessage))
            {
                errorString = errorMessage;
                isValid = false;
            }
            else if (m_PrototypeIndex != -1)
            {
                DoApply();
            }
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        protected override bool DrawWizardGUI()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainDetailTextureWizard.DrawWizardGUI");
                return default;
            }
            EditorGUI.BeginChangeCheck();

            Rect r = EditorGUILayout.GetControlRect(true, EditorGUIUtility.singleLineHeight);
            m_DetailTexture = EditorGUI.ObjectField(r, "Detail Texture", m_DetailTexture, typeof(Texture2D), !TerrainDataIsPersistent) as Texture2D;

            m_AlignToGround = EditorGUILayout.Slider(DetailWizardSharedStyles.Instance.alignToGround, m_AlignToGround, 0, 100);
            m_PositionJitter = EditorGUILayout.Slider(DetailWizardSharedStyles.Instance.positionJitter, m_PositionJitter, 0, 100);
            m_MinWidth = EditorGUILayout.FloatField("Min Width", m_MinWidth);
            m_MaxWidth = EditorGUILayout.FloatField("Max Width", m_MaxWidth);
            m_MinHeight = EditorGUILayout.FloatField("Min Height", m_MinHeight);
            m_MaxHeight = EditorGUILayout.FloatField("Max Height", m_MaxHeight);
            m_NoiseSeed = EditorGUILayout.IntField(DetailWizardSharedStyles.Instance.noiseSeed, m_NoiseSeed);
            m_NoiseSpread = EditorGUILayout.FloatField(DetailWizardSharedStyles.Instance.noiseSpread, m_NoiseSpread);
            GUI.enabled = terrainData.detailScatterMode == DetailScatterMode.CoverageMode;
            m_DetailDensity = EditorGUILayout.Slider(DetailWizardSharedStyles.Instance.detailDensity, m_DetailDensity, 0, 5);
            GUI.enabled = true;
            m_HoleEdgePadding = EditorGUILayout.Slider(DetailWizardSharedStyles.Instance.holeEdgePadding, m_HoleEdgePadding, 0, 100);

            m_HealthyColor = EditorGUILayout.ColorField("Healthy Color", m_HealthyColor);
            m_DryColor = EditorGUILayout.ColorField("Dry Color", m_DryColor);

            m_Billboard = EditorGUILayout.Toggle("Billboard", m_Billboard);

            m_UseDensityScaling = EditorGUILayout.Toggle(DetailWizardSharedStyles.Instance.useDensityScaling, m_UseDensityScaling);

            if (!DetailPrototype.IsModeSupportedByRenderPipeline(ComputeRenderMode(m_Billboard), false, out var message))
                EditorGUILayout.LabelField(EditorGUIUtility.TempContent(message, EditorGUIUtility.GetHelpIcon(MessageType.Error)), DetailWizardSharedStyles.Instance.helpBoxBig);

            return EditorGUI.EndChangeCheck();
        }
    }
}
