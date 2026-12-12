using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unbound.Runtime;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Internal;
using UnityEngine.UIElements;
using Debug = UnityEngine.Debug;

// Editor UI Toolkit TagField and LayerField controls.
// Documented in Unity 6000.0 Scripting API ("TagField", "LayerField");
// matches the Unity 6000.0.71f1 Editor, tests/projects/uitkrest.

namespace UnityEditor.UIElements
{
    public partial class LayerField : PopupField<int>
    {
        [ExcludeFromDocs, Serializable]
        public new partial class UxmlSerializedData : BaseField<int>.UxmlSerializedData
        {
#pragma warning disable 649
            [UxmlAttribute("value")]
            [SerializeField, LayerDecorator] int layer;
            [SerializeField, UxmlIgnore, HideInInspector] UxmlAttributeFlags layer_UxmlAttributeFlags;
#pragma warning restore 649

            public UxmlSerializedData() { }

            [Conditional("UNITY_EDITOR")]
            public new static void Register()
            {
                BaseField<int>.UxmlSerializedData.Register();
                UxmlDescriptionCache.RegisterType(typeof(UxmlSerializedData), new[]
                {
                    new UxmlAttributeNames(nameof(layer), "value", null),
                });
            }

            public override object CreateInstance() => new LayerField();

            public override void Deserialize(object obj)
            {
                base.Deserialize(obj);
                if (ShouldWriteAttributeValue(layer_UxmlAttributeFlags))
                    ((LayerField)obj).SetValueWithoutNotify(layer);
            }
        }

        [Obsolete("UxmlFactory is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
        public new partial class UxmlFactory : UxmlFactory<LayerField, UxmlTraits>
        {
            public UxmlFactory() { }
        }

        [Obsolete("UxmlTraits is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
        public new partial class UxmlTraits : BaseField<int>.UxmlTraits
        {
            readonly UxmlIntAttributeDescription m_Value = new UxmlIntAttributeDescription { name = "value" };

            public UxmlTraits() { }

            public override void Init(VisualElement ve, IUxmlAttributes bag, CreationContext cc)
            {
                base.Init(ve, bag, cc);
                ((LayerField)ve).SetValueWithoutNotify(m_Value.GetValueFromBag(bag, cc));
            }
        }

        public new static readonly string ussClassName = "unity-layer-field";
        public new static readonly string labelUssClassName = ussClassName + "__label";
        public new static readonly string inputUssClassName = ussClassName + "__input";

        internal int layer
        {
            get => value;
            set => this.value = value;
        }

        internal override string GetValueToDisplay() => InternalEditorUtility.GetLayerName(rawValue);

        public override int value
        {
            get => base.value;
            set
            {
                if (m_Choices.Contains(value))
                    base.value = value;
            }
        }

        public override Func<int, string> formatSelectedValueCallback
        {
            get => null;
            set
            {
                if (value != null)
                    Debug.LogWarning(L10n.Tr("LayerField doesn't support the formatting of the selected value."));
                m_FormatSelectedValueCallback = null;
            }
        }

        public override Func<int, string> formatListItemCallback
        {
            get => null;
            set
            {
                if (value != null)
                    Debug.LogWarning(L10n.Tr("LayerField doesn't support the formatting of the list items."));
                m_FormatListItemCallback = null;
            }
        }

        public override void SetValueWithoutNotify(int newValue)
        {
            if (m_Choices.Contains(newValue))
                base.SetValueWithoutNotify(newValue);
        }

        static List<int> InitializeLayers()
        {
            var listOfIndex = new List<int>();
            for (int i = 0; i < 32; i++)
            {
                if (InternalEditorUtility.GetLayerName(i).Length != 0)
                    listOfIndex.Add(i);
            }
            return listOfIndex;
        }

        public LayerField(string label) : base(label, InitializeLayers(), 0)
        {
            AddToClassList(ussClassName);
            labelElement.AddToClassList(labelUssClassName);
            visualInput.AddToClassList(inputUssClassName);
            SetValueWithoutNotify(0);
        }

        public LayerField() : this(null) { }

        public LayerField(int defaultValue) : this(null, defaultValue)
        {
            SetValueWithoutNotify(defaultValue);
        }

        public LayerField(string label, int defaultValue) : this(label)
        {
            SetValueWithoutNotify(defaultValue);
        }

        internal override void AddMenuItems(IGenericMenu menu)
        {
            if (menu == null)
                throw new ArgumentNullException(nameof(menu));

            choices = InitializeLayers();
            string[] layerList = InternalEditorUtility.GetLayersWithId();
            int count = Math.Min(layerList.Length, m_Choices.Count);
            for (int i = 0; i < count; i++)
            {
                string item = layerList[i];
                int menuItemIndex = m_Choices[i];
                bool isSelected = menuItemIndex == value && !showMixedValue;
                menu.AddItem(item, isSelected, () => value = menuItemIndex);
            }
            menu.AddSeparator(string.Empty);
            menu.AddItem(L10n.Tr("Add Layer..."), false, OpenLayerInspector);
        }

        static void OpenLayerInspector() =>
            Stubs.Ignored("UnityEditor.TagManagerInspector", "the Tag Manager is not shown: Unbound has no editor windows");
    }

    public partial class TagField : PopupField<string>
    {
        [ExcludeFromDocs, Serializable]
        public new partial class UxmlSerializedData : BaseField<string>.UxmlSerializedData
        {
#pragma warning disable 649
            [TagFieldValueDecorator]
            [UxmlAttribute("value")]
            [SerializeField] string overrideValue;
            [SerializeField, UxmlIgnore, HideInInspector] UxmlAttributeFlags overrideValue_UxmlAttributeFlags;
#pragma warning restore 649

            public UxmlSerializedData() { }

            [Conditional("UNITY_EDITOR")]
            public new static void Register()
            {
                BaseField<string>.UxmlSerializedData.Register();
                UxmlDescriptionCache.RegisterType(typeof(UxmlSerializedData), new[]
                {
                    new UxmlAttributeNames(nameof(overrideValue), "value", null),
                });
            }

            public override object CreateInstance() => new TagField();

            public override void Deserialize(object obj)
            {
                base.Deserialize(obj);
                if (ShouldWriteAttributeValue(overrideValue_UxmlAttributeFlags))
                    ((TagField)obj).overrideValue = overrideValue;
            }
        }

        [Obsolete("UxmlFactory is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
        public new partial class UxmlFactory : UxmlFactory<TagField, UxmlTraits>
        {
            public UxmlFactory() { }
        }

        [Obsolete("UxmlTraits is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
        public new partial class UxmlTraits : BaseField<string>.UxmlTraits
        {
            readonly UxmlStringAttributeDescription m_Value = new UxmlStringAttributeDescription { name = "value" };

            public UxmlTraits() { }

            public override void Init(VisualElement ve, IUxmlAttributes bag, CreationContext cc)
            {
                base.Init(ve, bag, cc);
                ((TagField)ve).SetValueWithoutNotify(m_Value.GetValueFromBag(bag, cc));
            }
        }

        public new static readonly string ussClassName = "unity-tag-field";
        public new static readonly string labelUssClassName = ussClassName + "__label";
        public new static readonly string inputUssClassName = ussClassName + "__input";

        internal override string GetValueToDisplay() => rawValue;

        internal string overrideValue
        {
            get => rawValue;
            set
            {
                if (string.IsNullOrEmpty(value))
                    rawValue = value;
                else
                    this.value = value;
            }
        }

        public override string value
        {
            get => base.value;
            set
            {
                if (m_Choices.Contains(value))
                    base.value = value;
            }
        }

        public override void SetValueWithoutNotify(string newValue)
        {
            if (m_Choices.Contains(newValue))
                base.SetValueWithoutNotify(newValue);
        }

        public override Func<string, string> formatSelectedValueCallback
        {
            get => null;
            set
            {
                if (value != null)
                    Debug.LogWarning(L10n.Tr("TagField doesn't support the formatting of the selected value."));
                m_FormatSelectedValueCallback = null;
            }
        }

        public override Func<string, string> formatListItemCallback
        {
            get => null;
            set
            {
                if (value != null)
                    Debug.LogWarning(L10n.Tr("TagField doesn't support the formatting of the list items."));
                m_FormatListItemCallback = null;
            }
        }

        static List<string> InitializeTags() => new List<string>(InternalEditorUtility.tags);

        public TagField() : this(null) { }

        public TagField(string label, string defaultValue = null) : base(label)
        {
            AddToClassList(ussClassName);
            labelElement.AddToClassList(labelUssClassName);
            visualInput.AddToClassList(inputUssClassName);
            choices = InitializeTags();
            if (defaultValue != null)
                SetValueWithoutNotify(defaultValue);
        }

        internal override void AddMenuItems(IGenericMenu menu)
        {
            if (menu == null)
                throw new ArgumentNullException(nameof(menu));

            choices = InitializeTags();
            foreach (string menuItem in choices)
            {
                string chosen = menuItem;
                bool isSelected = chosen == value && !showMixedValue;
                menu.AddItem(chosen, isSelected, () => value = chosen);
            }
            menu.AddSeparator(string.Empty);
            menu.AddItem(L10n.Tr("Add Tag..."), false, OpenTagInspector);
        }

        static void OpenTagInspector() =>
            Stubs.Ignored("UnityEditor.TagManagerInspector", "the Tag Manager is not shown: Unbound has no editor windows");
    }
}
