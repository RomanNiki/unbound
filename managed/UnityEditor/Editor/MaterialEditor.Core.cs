using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    public partial class MaterialEditor
    {
        public const int kMiniTextureFieldLabelIndentLevel = 2;
        const float kSpacingUnderTexture = 6f;
        const float kSpaceBetweenFlexibleAreaAndField = 5f;

        static readonly List<MaterialEditor> s_MaterialEditors = new List<MaterialEditor>(4);

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            for (int i = s_MaterialEditors.Count - 1; i >= 0; i--)
            {
                var ed = s_MaterialEditors[i];
                if (ed == null || GameDomain.BelongsTo(ed.GetType(), oldContext))
                {
                    s_MaterialEditors.RemoveAt(i);
                    continue;
                }
                if (ed.m_CustomShaderGUI != null && GameDomain.BelongsTo(ed.m_CustomShaderGUI.GetType(), oldContext))
                {
                    ed.m_CustomShaderGUI = null;
                    ed.m_CustomEditorClassName = "";
                }
            }
        }
        Shader m_Shader;
        ShaderGUI m_CustomShaderGUI;
        string m_CustomEditorClassName;
        Renderer[] m_RenderersForAnimationMode;

        struct AnimatedCheckData
        {
            public MaterialProperty property;
            public Rect totalPosition;
            public Color color;
            public AnimatedCheckData(MaterialProperty property, Rect totalPosition, Color color)
            {
                this.property = property;
                this.totalPosition = totalPosition;
                this.color = color;
            }
        }

        static readonly Stack<AnimatedCheckData> s_AnimatedCheckStack = new Stack<AnimatedCheckData>();

        internal delegate void MaterialPropertyCallbackFunction(GenericMenu menu, MaterialProperty property, Renderer[] renderers);
        internal static MaterialPropertyCallbackFunction contextualPropertyMenu;

        Renderer rendererForAnimationMode =>
            m_RenderersForAnimationMode != null && m_RenderersForAnimationMode.Length > 0 ? m_RenderersForAnimationMode[0] : null;

        public ShaderGUI customShaderGUI
        {
            [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
            get
            {
                if (!Compat.EditorMaterialEditorMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MaterialEditor.customShaderGUI");
                    return default;
                }
                return m_CustomShaderGUI;
            }
        }

        internal override string targetTitle
        {
            [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
            get
            {
                if (!Compat.EditorMaterialEditorMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MaterialEditor.targetTitle");
                    return default;
                }
                var allTargets = m_Targets;
                var typeName = GetVariantCount(allTargets) == allTargets.Length ? "Material Variant" : "Material";
                return (!m_AllowMultiObjectAccess || allTargets.Length == 1)
                    ? target.name + " (" + typeName + ")"
                    : allTargets.Length + " " + typeName + "s";
            }
        }

        public virtual void OnEnable()
        {
            if (!Compat.EditorMaterialEditorMeasured) return;
            if (!target) return;
            m_Shader = (target as Material)?.shader;
            m_CustomEditorClassName = "";
            CreateCustomShaderEditorIfNeeded(m_Shader);
            s_MaterialEditors.Add(this);
            Undo.undoRedoEvent += UndoRedoPerformed;
            PropertiesChanged();
        }

        [global::System.Obsolete("MaterialEditor.UndoRedoPerformed() has been deprecated. Use MaterialEditor.UndoRedoPerformed(in UndoRedoInfo) instead", false)]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public virtual void UndoRedoPerformed()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.UndoRedoPerformed");
                return;
            }
            UpdateAllOpenMaterialEditors();
            PropertiesChanged();
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public virtual void UndoRedoPerformed(in UndoRedoInfo info)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.UndoRedoPerformed");
                return;
            }
            UpdateAllOpenMaterialEditors();
            PropertiesChanged();
        }

        public virtual void OnDisable()
        {
            if (!Compat.EditorMaterialEditorMeasured) return;
            s_MaterialEditors.Remove(this);
            Undo.undoRedoEvent -= UndoRedoPerformed;
        }

        void CreateCustomShaderEditorIfNeeded(Shader shader)
        {
            var customEditorName = ShaderUtil.GetCurrentCustomEditor(shader);
            if (string.IsNullOrEmpty(customEditorName))
            {
                m_CustomEditorClassName = "";
                m_CustomShaderGUI = null;
                return;
            }
            if (m_CustomEditorClassName == customEditorName)
                return;

            m_CustomEditorClassName = customEditorName;
            m_CustomShaderGUI = ShaderGUIUtility.CreateShaderGUI(m_CustomEditorClassName);
        }

        void DetectShaderEditorNeedsUpdate()
        {
            var material = target as Material;
            bool shaderChanged = material && material.shader != m_Shader;
            bool customEditorChanged = material && material.shader && m_CustomEditorClassName != ShaderUtil.GetCurrentCustomEditor(material.shader);
            if (shaderChanged || customEditorChanged)
            {
                CreateCustomShaderEditorIfNeeded(material.shader);
                if (shaderChanged)
                {
                    m_Shader = material.shader;
                    OnShaderChanged();
                }
                InspectorWindow.RepaintAllInspectors();
            }
        }

        void UpdateAllOpenMaterialEditors()
        {
            foreach (var materialEditor in s_MaterialEditors.ToArray())
                materialEditor.DetectShaderEditorNeedsUpdate();
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void SetShader(Shader shader)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.SetShader");
                return;
            }
            SetShader(shader, true);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void SetShader(Shader newShader, bool registerUndo)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.SetShader");
                return;
            }
            bool updateMaterialEditors = false;
            ShaderGUI customEditor = m_CustomShaderGUI;
            CreateCustomShaderEditorIfNeeded(newShader);
            m_Shader = newShader;
            if (customEditor != m_CustomShaderGUI)
            {
                if (customEditor != null)
                {
                    foreach (Material material in targets)
                        customEditor.OnClosed(material);
                }
                updateMaterialEditors = true;
            }

            foreach (Material material in targets)
            {
                Shader oldShader = material.shader;
                Undo.RecordObject(material, "Assign shader");

                BeginNoApplyMaterialPropertyDrawers();
                try
                {
                    if (m_CustomShaderGUI != null)
                        m_CustomShaderGUI.AssignNewShaderToMaterial(material, oldShader, newShader);
                    else
                        material.shader = newShader;
                }
                finally
                {
                    EndNoApplyMaterialPropertyDrawers();
                }

                EditorMaterialUtility.ResetDefaultTextures(material, false);
                ApplyMaterialPropertyDrawers(material);
                if (m_CustomShaderGUI != null)
                    m_CustomShaderGUI.ValidateMaterial(material);
            }

            if (updateMaterialEditors)
                UpdateAllOpenMaterialEditors();
            else
                OnShaderChanged();
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void PropertiesChanged()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.PropertiesChanged");
                return;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        protected virtual void OnShaderChanged()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.OnShaderChanged");
                return;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static int GetVariantCount(Object[] targets)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetVariantCount");
                return default;
            }
            int count = 0;
            foreach (Material target in targets)
                count += target.isVariant ? 1 : 0;
            return count;
        }

        static MaterialSerializedProperty GetMaterialSerializedProperty(SerializedProperty property)
        {
            if (property.propertyPath == "m_LightmapFlags")
                return MaterialSerializedProperty.LightmapFlags;
            if (property.propertyPath == "m_EnableInstancingVariants")
                return MaterialSerializedProperty.EnableInstancingVariants;
            if (property.propertyPath == "m_DoubleSidedGI")
                return MaterialSerializedProperty.DoubleSidedGI;
            if (property.propertyPath == "m_CustomRenderQueue")
                return MaterialSerializedProperty.CustomRenderQueue;
            throw new ArgumentException(string.Format("The SerializedProperty '{0}' is not supported by BeginProperty.", property.propertyPath));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static void BeginProperty(MaterialSerializedProperty property, Object[] targets)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.BeginProperty");
                return;
            }
            MaterialProperty.BeginProperty(property, targets);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static void BeginProperty(Rect rect, MaterialSerializedProperty property, Object[] targets)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.BeginProperty");
                return;
            }
            MaterialProperty.BeginProperty(rect, null, property, targets);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static void BeginProperty(SerializedProperty property)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.BeginProperty");
                return;
            }
            MaterialProperty.BeginProperty(GetMaterialSerializedProperty(property), property.serializedObject.targetObjects);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static void BeginProperty(Rect rect, SerializedProperty property)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.BeginProperty");
                return;
            }
            MaterialProperty.BeginProperty(rect, null, GetMaterialSerializedProperty(property), property.serializedObject.targetObjects);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static void BeginProperty(MaterialProperty property)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.BeginProperty");
                return;
            }
            MaterialProperty.BeginProperty(property, property.targets);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static void BeginProperty(Rect rect, MaterialProperty property)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.BeginProperty");
                return;
            }
            MaterialProperty.BeginProperty(rect, property, 0, property.targets);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static void EndProperty()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.EndProperty");
                return;
            }
            MaterialProperty.EndProperty();
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void BeginAnimatedCheck(Rect totalPosition, MaterialProperty prop)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.BeginAnimatedCheck");
                return;
            }
            if (rendererForAnimationMode == null)
                return;
            s_AnimatedCheckStack.Push(new AnimatedCheckData(prop, totalPosition, GUI.backgroundColor));
            Stubs.Ignored("UnityEditor.MaterialEditor.BeginAnimatedCheck.AnimationMode", "Material animation color overrides are not implemented yet");
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void BeginAnimatedCheck(MaterialProperty prop)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.BeginAnimatedCheck");
                return;
            }
            BeginAnimatedCheck(Rect.zero, prop);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void EndAnimatedCheck()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.EndAnimatedCheck");
                return;
            }
            if (rendererForAnimationMode == null)
                return;
            var data = s_AnimatedCheckStack.Pop();
            if (Event.current != null && Event.current.type == EventType.ContextClick && data.totalPosition.Contains(Event.current.mousePosition))
            {
                if (contextualPropertyMenu != null)
                {
                    var pm = new GenericMenu();
                    contextualPropertyMenu(pm, data.property, m_RenderersForAnimationMode);
                    if (pm.GetItemCount() > 0)
                        pm.ShowAsContext();
                }
            }
            GUI.backgroundColor = data.color;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void RegisterPropertyChangeUndo(string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.RegisterPropertyChangeUndo");
                return;
            }
            Undo.RecordObjects(targets, "Modify " + label + " of " + targetTitle);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static string[] GetMaterialPropertyNames(Object[] mats)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetMaterialPropertyNames");
                return Array.Empty<string>();
            }
            if (mats == null) throw new ArgumentNullException("mats");
            if (Array.IndexOf(mats, null) >= 0) throw new ArgumentException("List of materials contains null");
            return ShaderUtil.GetMaterialPropertyNames(mats);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void SetDefaultGUIWidths()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.SetDefaultGUIWidths");
                return;
            }
            EditorGUIUtility.fieldWidth = EditorGUI.kObjectFieldThumbnailHeight;
            EditorGUIUtility.labelWidth = GUIClip.visibleRect.width - EditorGUIUtility.fieldWidth - 25f - EditorGUI.kIndentPerLevel;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public float GetPropertyHeight(MaterialProperty prop)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetPropertyHeight");
                return default;
            }
            return GetPropertyHeight(prop, prop.displayName);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public float GetPropertyHeight(MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetPropertyHeight");
                return default;
            }
            var shader = (target as Material)?.shader;
            if (shader != null && prop != null && prop.name != null)
            {
                int idx = shader.FindPropertyIndex(prop.name);
                if (idx >= 0 && shader.HasPropertyAttributes(idx))
                    Stubs.Ignored("UnityEditor.MaterialEditor.GetPropertyHeight.MaterialPropertyDrawer", "Custom MaterialPropertyDrawer heights are not implemented yet");
            }
            return GetDefaultPropertyHeight(prop);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static float GetDefaultPropertyHeight(MaterialProperty prop)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetDefaultPropertyHeight");
                return default;
            }
            if (prop.type == MaterialProperty.PropType.Vector)
                return EditorGUI.kStructHeaderLineHeight + EditorGUI.kSingleLineHeight;
            if (prop.type == MaterialProperty.PropType.Texture)
                return EditorGUI.kObjectFieldThumbnailHeight + kSpacingUnderTexture;
            return EditorGUI.kSingleLineHeight;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Rect GetTexturePropertyCustomArea(Rect position)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetTexturePropertyCustomArea");
                return default;
            }
            EditorGUI.indentLevel++;
            position.height = EditorGUI.kObjectFieldThumbnailHeight;
            Rect scaleOffsetRect = position;
            scaleOffsetRect.yMin += EditorGUI.kSingleLineHeight;
            scaleOffsetRect.xMax -= EditorGUIUtility.fieldWidth + 2f;
            scaleOffsetRect = EditorGUI.IndentedRect(scaleOffsetRect);
            EditorGUI.indentLevel--;
            return scaleOffsetRect;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static Rect GetRightAlignedFieldRect(Rect r)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetRightAlignedFieldRect");
                return default;
            }
            return new Rect(r.xMax - EditorGUIUtility.fieldWidth, r.y, EditorGUIUtility.fieldWidth, EditorGUIUtility.singleLineHeight);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static Rect GetLeftAlignedFieldRect(Rect r)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetLeftAlignedFieldRect");
                return default;
            }
            return new Rect(r.x + EditorGUIUtility.labelWidth, r.y, EditorGUIUtility.fieldWidth, EditorGUIUtility.singleLineHeight);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static Rect GetFlexibleRectBetweenLabelAndField(Rect r)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetFlexibleRectBetweenLabelAndField");
                return default;
            }
            return new Rect(r.x + EditorGUIUtility.labelWidth, r.y, r.width - EditorGUIUtility.labelWidth - EditorGUIUtility.fieldWidth - kSpaceBetweenFlexibleAreaAndField, EditorGUIUtility.singleLineHeight);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static Rect GetFlexibleRectBetweenFieldAndRightEdge(Rect r)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetFlexibleRectBetweenFieldAndRightEdge");
                return default;
            }
            Rect r2 = GetRectAfterLabelWidth(r);
            r2.xMin += EditorGUIUtility.fieldWidth + kSpaceBetweenFlexibleAreaAndField;
            return r2;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static Rect GetRectAfterLabelWidth(Rect r)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetRectAfterLabelWidth");
                return default;
            }
            return new Rect(r.x + EditorGUIUtility.labelWidth, r.y, r.width - EditorGUIUtility.labelWidth, EditorGUIUtility.singleLineHeight);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static Type GetTextureTypeFromDimension(TextureDimension dim)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetTextureTypeFromDimension");
                return default;
            }
            return dim switch
            {
                TextureDimension.Tex2D => typeof(Texture),
                TextureDimension.Cube => typeof(Cubemap),
                TextureDimension.Tex3D => typeof(Texture3D),
                TextureDimension.Tex2DArray => typeof(Texture2DArray),
                TextureDimension.CubeArray => typeof(CubemapArray),
                TextureDimension.Any => typeof(Texture),
                _ => null,
            };
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static void BeginNoApplyMaterialPropertyDrawers()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.BeginNoApplyMaterialPropertyDrawers");
                return;
            }
            EditorMaterialUtility.disableApplyMaterialPropertyDrawers = true;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static void EndNoApplyMaterialPropertyDrawers()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.EndNoApplyMaterialPropertyDrawers");
                return;
            }
            EditorMaterialUtility.disableApplyMaterialPropertyDrawers = false;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static void ApplyMaterialPropertyDrawers(Material material)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ApplyMaterialPropertyDrawers");
                return;
            }
            ApplyMaterialPropertyDrawers(new Object[] { material });
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static void ApplyMaterialPropertyDrawersFromNative(Material material)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ApplyMaterialPropertyDrawersFromNative");
                return;
            }
            ApplyMaterialPropertyDrawers(new Object[] { material });
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static void ApplyMaterialPropertyDrawers(Object[] targets)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ApplyMaterialPropertyDrawers");
                return;
            }
            if (EditorMaterialUtility.disableApplyMaterialPropertyDrawers) return;
            if (targets == null || targets.Length == 0) return;
            var target = targets[0] as Material;
            if (target == null || target.shader == null) return;
            var shader = target.shader;
            int count = shader.GetPropertyCount();
            for (int i = 0; i < count; i++)
            {
                if (shader.HasPropertyAttributes(i))
                {
                    Stubs.Ignored("UnityEditor.MaterialEditor.ApplyMaterialPropertyDrawers.MaterialPropertyDrawer", "Custom MaterialPropertyDrawer.Apply is not implemented yet");
                    break;
                }
            }
        }
    }
}
