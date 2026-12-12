using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Unbound.UIElements;
using UnityEngine.UIElements;

// The public API that custom controls use to take their values from UXML: the [UxmlElement] and
// [UxmlAttribute] declarations with their converters, and the older UxmlFactory/UxmlTraits classes
// with their typed attribute descriptions. Unbound's builder (VisualTreeAsset.cs) and value reader
// (UxmlAttributeValues.cs) give them their effect.

namespace UnityEngine.UIElements
{
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public partial class UxmlObjectAttribute : Attribute
    {
        public UxmlObjectAttribute() { }
    }

    /// <summary>Gives the attribute values of one UXML element by name.</summary>
    public partial interface IUxmlAttributes
    {
        bool TryGetAttributeValue(string attributeName, out string value);
    }

    [global::System.@ObsoleteAttribute("IUxmlFactory is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
    public partial interface IBaseUxmlFactory
    {
        bool AcceptsAttributeBag(IUxmlAttributes bag, CreationContext cc);
        string uxmlName { get; }
        string uxmlNamespace { get; }
        string uxmlQualifiedName { get; }
        Type uxmlType { get; }
        bool canHaveAnyAttribute { get; }
        IEnumerable<UxmlAttributeDescription> uxmlAttributesDescription { get; }
        IEnumerable<UxmlChildElementDescription> uxmlChildElementsDescription { get; }
        string substituteForTypeName { get; }
        string substituteForTypeNamespace { get; }
        string substituteForTypeQualifiedName { get; }
    }

    [global::System.@ObsoleteAttribute("IUxmlFactory is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
    public partial interface IUxmlFactory : IBaseUxmlFactory
    {
        VisualElement Create(IUxmlAttributes bag, CreationContext cc);
    }

    internal partial interface IUxmlAssetAttributeDescription
    {
        Type assetType { get; }
    }

    /// <summary>What an element is being created for: the document cloned and the element it is
    /// cloned into.</summary>
    public partial struct CreationContext : IEquatable<CreationContext>
    {
        public static readonly CreationContext Default;

        internal CreationContext(VisualTreeAsset vta) : this((Dictionary<string, VisualElement>)null, vta, null) { }

        internal CreationContext(Dictionary<string, VisualElement> slotInsertionPoints, VisualTreeAsset vta, VisualElement target)
        {
            this.slotInsertionPoints = slotInsertionPoints;
            visualTreeAsset = vta;
            this.target = target;
            uaScope = null;
        }

        /// <summary>The context of an element cloned with the overrides and slots of
        /// <paramref name="scope"/>.</summary>
        internal CreationContext(Unbound.UIElements.UxmlCloneScope scope, VisualTreeAsset vta, VisualElement target)
            : this(scope.Slots, vta, target)
        {
            uaScope = scope;
        }

        /// <summary>The overrides and slots of the template instances the element is cloned for
        /// (null outside a clone).</summary>
        internal Unbound.UIElements.UxmlCloneScope uaScope { get; private set; }

        public VisualElement target { get; private set; }

        public VisualTreeAsset visualTreeAsset { get; private set; }

        public Dictionary<string, VisualElement> slotInsertionPoints { get; private set; }

        public override bool Equals(object obj) => obj is CreationContext other && Equals(other);

        public bool Equals(CreationContext other) =>
            ReferenceEquals(target, other.target) && ReferenceEquals(visualTreeAsset, other.visualTreeAsset)
            && ReferenceEquals(slotInsertionPoints, other.slotInsertionPoints);

        public override int GetHashCode() => HashCode.Combine(target, visualTreeAsset, slotInsertionPoints);

        public static bool operator ==(CreationContext context1, CreationContext context2) => context1.Equals(context2);

        public static bool operator !=(CreationContext context1, CreationContext context2) => !context1.Equals(context2);
    }

    // ------------------------------------------------------------------ UxmlElement / UxmlAttribute

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public partial class UxmlElementAttribute : Attribute
    {
        public readonly string name;
        public string libraryPath;
        internal readonly Type[] supportedChildTypes;

        public UxmlElementAttribute() : this(null) { }

        public UxmlElementAttribute(string uxmlName) => name = uxmlName;

        public UxmlElementAttribute(string uxmlName, params Type[] supportedTypes)
        {
            name = uxmlName;
            supportedChildTypes = supportedTypes;
        }
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    public partial class UxmlAttributeAttribute : Attribute
    {
        public string name;
        public string[] obsoleteNames;

        public UxmlAttributeAttribute() : this(null) { }

        public UxmlAttributeAttribute(string name) => this.name = name;

        public UxmlAttributeAttribute(string name, params string[] obsoleteNames)
        {
            this.name = name;
            this.obsoleteNames = obsoleteNames;
        }
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    public partial class UxmlTypeReferenceAttribute : PropertyAttribute
    {
        public Type baseType;

        public UxmlTypeReferenceAttribute() { }

        public UxmlTypeReferenceAttribute(Type baseType) => this.baseType = baseType;
    }

    // ------------------------------------------------------------------ attribute descriptions

    /// <summary>One attribute a UxmlTraits class reads: its name, the names it had before, and how
    /// its text is read from an element's attribute bag.</summary>
    public abstract partial class UxmlAttributeDescription
    {
        protected const string xmlSchemaNamespace = "http://www.w3.org/2001/XMLSchema";

        protected UxmlAttributeDescription()
        {
            if (Unbound.Runtime.Compat.DefaultConstructorStateMeasured) use = Use.Optional;
        }

        public string name { get; set; }

        public IEnumerable<string> obsoleteNames { get; set; }

        public string type { get; protected internal set; }

        public string typeNamespace { get; protected set; }

        public abstract string defaultValueAsString { get; }

        public UxmlAttributeDescription.Use use { get; set; }

        /// <summary>The values the attribute may take (an enum description lists its values), or null.</summary>
        public UxmlTypeRestriction restriction { get; set; }

        public enum Use
        {
            None = 0,
            Optional = 1,
            Prohibited = 2,
            Required = 3,
        }

        /// <summary>The attribute's text under its name or, failing that, the first of its obsolete
        /// names the bag has. Unbound's choice: the current name wins when both are present.</summary>
        internal bool TryGetValueFromBagAsString(IUxmlAttributes bag, CreationContext cc, out string value) =>
            TryGetValueFromBagAsString(bag, cc, out value, out _);

        /// <summary>The attribute's text and the document it is written in (asset references resolve
        /// against it): a template instance's override of the element's attribute (by the element's
        /// name, under the attribute's name or a former one) comes first, as in the Unity 6000.0.71f1
        /// Editor (tests/projects/uxmltemplates).</summary>
        internal bool TryGetValueFromBagAsString(IUxmlAttributes bag, CreationContext cc, out string value, out VisualTreeAsset sourceAsset)
        {
            value = null;
            sourceAsset = cc.visualTreeAsset;
            if (bag == null) return false;
            if (cc.uaScope != null && bag.TryGetAttributeValue("name", out var elementName)
                && cc.uaScope.TryGetOverride(elementName, name, obsoleteNames, out value, out var overrideSource))
            {
                sourceAsset = overrideSource;
                return true;
            }
            if (!string.IsNullOrEmpty(name) && bag.TryGetAttributeValue(name, out value)) return true;
            if (obsoleteNames != null)
            {
                foreach (var obsolete in obsoleteNames)
                    if (!string.IsNullOrEmpty(obsolete) && bag.TryGetAttributeValue(obsolete, out value)) return true;
            }
            value = null;
            return false;
        }

        protected bool TryGetValueFromBag<T>(IUxmlAttributes bag, CreationContext cc, Func<string, T, T> converterFunc, T defaultValue, ref T value)
        {
            if (!TryGetValueFromBagAsString(bag, cc, out var text)) return false;
            value = converterFunc != null ? converterFunc(text, defaultValue) : defaultValue;
            return true;
        }

        protected T GetValueFromBag<T>(IUxmlAttributes bag, CreationContext cc, Func<string, T, T> converterFunc, T defaultValue)
        {
            var value = defaultValue;
            TryGetValueFromBag(bag, cc, converterFunc, defaultValue, ref value);
            return value;
        }
    }

    public abstract partial class TypedUxmlAttributeDescription<T> : UxmlAttributeDescription
    {
        protected TypedUxmlAttributeDescription() { }

        public abstract T GetValueFromBag(IUxmlAttributes bag, CreationContext cc);

        public T defaultValue { get; set; }

        public override string defaultValueAsString => defaultValue == null ? "null" : defaultValue.ToString();
    }

    public partial class UxmlStringAttributeDescription : TypedUxmlAttributeDescription<string>
    {
        public UxmlStringAttributeDescription()
        {
            type = "string";
            typeNamespace = xmlSchemaNamespace;
            defaultValue = "";
        }

        public override string defaultValueAsString => defaultValue;

        public override string GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, (s, d) => s, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref string value) => TryGetValueFromBag(bag, cc, (s, d) => s, defaultValue, ref value);
    }

    public partial class UxmlFloatAttributeDescription : TypedUxmlAttributeDescription<float>
    {
        public UxmlFloatAttributeDescription()
        {
            type = "float";
            typeNamespace = xmlSchemaNamespace;
        }

        public override string defaultValueAsString => Unbound.MonoNumberFormat.Format(defaultValue, "G", CultureInfo.InvariantCulture);

        public override float GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, Read, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref float value) => TryGetValueFromBag(bag, cc, Read, defaultValue, ref value);

        float Read(string text, float fallback) => UxmlAttributeValues.ReadTyped(this, text, fallback);
    }

    public partial class UxmlDoubleAttributeDescription : TypedUxmlAttributeDescription<double>
    {
        public UxmlDoubleAttributeDescription()
        {
            type = "double";
            typeNamespace = xmlSchemaNamespace;
        }

        public override string defaultValueAsString => Unbound.MonoNumberFormat.Format(defaultValue, "G", CultureInfo.InvariantCulture);

        public override double GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, Read, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref double value) => TryGetValueFromBag(bag, cc, Read, defaultValue, ref value);

        double Read(string text, double fallback) => UxmlAttributeValues.ReadTyped(this, text, fallback);
    }

    public partial class UxmlIntAttributeDescription : TypedUxmlAttributeDescription<int>
    {
        public UxmlIntAttributeDescription()
        {
            type = "int";
            typeNamespace = xmlSchemaNamespace;
        }

        public override string defaultValueAsString => defaultValue.ToString(CultureInfo.InvariantCulture);

        public override int GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, Read, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref int value) => TryGetValueFromBag(bag, cc, Read, defaultValue, ref value);

        int Read(string text, int fallback) => UxmlAttributeValues.ReadTyped(this, text, fallback);
    }

    public partial class UxmlLongAttributeDescription : TypedUxmlAttributeDescription<long>
    {
        public UxmlLongAttributeDescription()
        {
            type = "long";
            typeNamespace = xmlSchemaNamespace;
        }

        public override string defaultValueAsString => defaultValue.ToString(CultureInfo.InvariantCulture);

        public override long GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, Read, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref long value) => TryGetValueFromBag(bag, cc, Read, defaultValue, ref value);

        long Read(string text, long fallback) => UxmlAttributeValues.ReadTyped(this, text, fallback);
    }

    public partial class UxmlUnsignedIntAttributeDescription : TypedUxmlAttributeDescription<uint>
    {
        public UxmlUnsignedIntAttributeDescription()
        {
            type = "unsignedInt";
            typeNamespace = xmlSchemaNamespace;
        }

        public override string defaultValueAsString => defaultValue.ToString(CultureInfo.InvariantCulture);

        public override uint GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, Read, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref uint value) => TryGetValueFromBag(bag, cc, Read, defaultValue, ref value);

        uint Read(string text, uint fallback) => UxmlAttributeValues.ReadTyped(this, text, fallback);
    }

    public partial class UxmlUnsignedLongAttributeDescription : TypedUxmlAttributeDescription<ulong>
    {
        public UxmlUnsignedLongAttributeDescription()
        {
            type = "unsignedLong";
            typeNamespace = xmlSchemaNamespace;
        }

        public override string defaultValueAsString => defaultValue.ToString(CultureInfo.InvariantCulture);

        public override ulong GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, Read, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref ulong value) => TryGetValueFromBag(bag, cc, Read, defaultValue, ref value);

        ulong Read(string text, ulong fallback) => UxmlAttributeValues.ReadTyped(this, text, fallback);
    }

    public partial class UxmlBoolAttributeDescription : TypedUxmlAttributeDescription<bool>
    {
        public UxmlBoolAttributeDescription()
        {
            type = "boolean";
            typeNamespace = xmlSchemaNamespace;
        }

        public override string defaultValueAsString => defaultValue ? "true" : "false";

        public override bool GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, Read, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref bool value) => TryGetValueFromBag(bag, cc, Read, defaultValue, ref value);

        bool Read(string text, bool fallback) => UxmlAttributeValues.ReadTyped(this, text, fallback);
    }

    public partial class UxmlColorAttributeDescription : TypedUxmlAttributeDescription<Color>
    {
        public UxmlColorAttributeDescription()
        {
            if (Unbound.Runtime.Compat.DefaultConstructorStateMeasured) defaultValue = Color.black;
            type = "string";
            typeNamespace = xmlSchemaNamespace;
        }

        public override string defaultValueAsString => Unbound.Runtime.Compat.DefaultConstructorStateMeasured
            ? defaultValue.ToString() : "#" + ColorUtility.ToHtmlStringRGBA(defaultValue);

        public override Color GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, Read, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref Color value) => TryGetValueFromBag(bag, cc, Read, defaultValue, ref value);

        Color Read(string text, Color fallback) => UxmlAttributeValues.ReadTyped(this, text, fallback);
    }

    public partial class UxmlHash128AttributeDescription : TypedUxmlAttributeDescription<Hash128>
    {
        public UxmlHash128AttributeDescription()
        {
            type = "string";
            typeNamespace = xmlSchemaNamespace;
        }

        public override string defaultValueAsString => defaultValue.ToString();

        public override Hash128 GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, Read, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref Hash128 value) => TryGetValueFromBag(bag, cc, Read, defaultValue, ref value);

        Hash128 Read(string text, Hash128 fallback) => UxmlAttributeValues.ReadTyped(this, text, fallback);
    }

    public partial class UxmlEnumAttributeDescription<T> : TypedUxmlAttributeDescription<T> where T : struct, IConvertible
    {
        public UxmlEnumAttributeDescription()
        {
            type = "string";
            typeNamespace = xmlSchemaNamespace;
            var values = new List<string>();
            foreach (T value in Enum.GetValues(typeof(T))) values.Add(value.ToString(CultureInfo.InvariantCulture));
            restriction = new UxmlEnumeration { values = values };
        }

        public override string defaultValueAsString => defaultValue.ToString();

        public override T GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, Read, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref T value) => TryGetValueFromBag(bag, cc, Read, defaultValue, ref value);

        T Read(string text, T fallback) => UxmlAttributeValues.ReadTyped(this, text, fallback);
    }

    public partial class UxmlTypeAttributeDescription<TBase> : TypedUxmlAttributeDescription<Type>
    {
        public UxmlTypeAttributeDescription()
        {
            type = "string";
            typeNamespace = xmlSchemaNamespace;
        }

        public override string defaultValueAsString => defaultValue == null ? "null" : defaultValue.FullName;

        public override Type GetValueFromBag(IUxmlAttributes bag, CreationContext cc) => GetValueFromBag(bag, cc, Read, defaultValue);

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, ref Type value) => TryGetValueFromBag(bag, cc, Read, defaultValue, ref value);

        Type Read(string text, Type fallback) => UxmlAttributeValues.ReadTypeName(this, text, typeof(TBase), fallback);
    }

    /// <summary>An attribute naming an asset by its UXML url (`project://database/...`, `/Assets/...`
    /// or relative to the document).</summary>
    public partial class UxmlAssetAttributeDescription<T> : TypedUxmlAttributeDescription<T>, IUxmlAssetAttributeDescription where T : Object
    {
        public UxmlAssetAttributeDescription()
        {
            type = "string";
            typeNamespace = xmlSchemaNamespace;
        }

        public override string defaultValueAsString => defaultValue == null ? "null" : defaultValue.name;

        Type IUxmlAssetAttributeDescription.assetType => typeof(T);

        public override T GetValueFromBag(IUxmlAttributes bag, CreationContext cc)
        {
            TryGetValueFromBag(bag, cc, out var value);
            return value;
        }

        public bool TryGetValueFromBag(IUxmlAttributes bag, CreationContext cc, out T value)
        {
            value = defaultValue;
            if (!TryGetValueFromBagAsString(bag, cc, out var text, out var source)) return false;
            value = UxmlAttributeValues.ReadAsset(this, text, source, typeof(T)) as T;
            return true;
        }
    }

    /// <summary>A restriction on an attribute's values.</summary>
    public abstract partial class UxmlTypeRestriction : IEquatable<UxmlTypeRestriction>
    {
        protected UxmlTypeRestriction() { }

        public virtual bool Equals(UxmlTypeRestriction other) => ReferenceEquals(this, other);
    }

    /// <summary>The values an attribute may take; two enumerations are equal when they hold the same
    /// values in any order.</summary>
    public partial class UxmlEnumeration : UxmlTypeRestriction
    {
        List<string> m_Values = new List<string>();

        public UxmlEnumeration() { }

        public IEnumerable<string> values
        {
            get => m_Values;
            set => m_Values = new List<string>(value);
        }

        public override bool Equals(UxmlTypeRestriction other)
        {
            if (!(other is UxmlEnumeration enumeration)) return false;
            foreach (var value in m_Values)
                if (!enumeration.m_Values.Contains(value)) return false;
            return m_Values.Count == enumeration.m_Values.Count;
        }
    }

    /// <summary>A kind of element allowed as a child.</summary>
    public partial class UxmlChildElementDescription
    {
        public UxmlChildElementDescription(Type t)
        {
            if (t == null) throw new ArgumentNullException(nameof(t));
            elementName = t.Name;
            elementNamespace = t.Namespace ?? "";
        }

        public string elementName { get; protected set; }

        public string elementNamespace { get; protected set; }
    }

    // ------------------------------------------------------------------ UxmlTraits / UxmlFactory

    [global::System.@ObsoleteAttribute("BaseUxmlTraits is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
    public abstract partial class BaseUxmlTraits
    {
        // Unbound does not validate attributes against the declared ones: every traits class accepts
        // any attribute unless it says otherwise.
        protected BaseUxmlTraits() => canHaveAnyAttribute = true;

        public bool canHaveAnyAttribute { get; protected set; }

        /// <summary>The descriptions held by this traits object's fields and properties, base classes
        /// included (Unbound reads them by reflection).</summary>
        public virtual IEnumerable<UxmlAttributeDescription> uxmlAttributesDescription => UxmlAttributeValues.DescriptionsOf(this);

        [Unbound.EditorFaithful("Base traits describe no children; Unity 6000.0.71f1, tests/projects/uxmlbaseapi")]
        public virtual IEnumerable<UxmlChildElementDescription> uxmlChildElementsDescription => Array.Empty<UxmlChildElementDescription>();
    }

    [global::System.@ObsoleteAttribute("UxmlTraits is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
    public abstract partial class UxmlTraits : BaseUxmlTraits
    {
        protected UxmlTraits() { }

        [Unbound.EditorFaithful("Base initialization leaves elements unchanged and accepts null arguments; Unity 6000.0.71f1, tests/projects/uxmlbaseapi")]
        public virtual void Init(VisualElement ve, IUxmlAttributes bag, CreationContext cc) { }
    }

    [global::System.@ObsoleteAttribute("BaseUxmlFactory<TCreatedType, TTraits> is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
    public abstract partial class BaseUxmlFactory<TCreatedType, TTraits> where TCreatedType : new() where TTraits : BaseUxmlTraits, new()
    {
        internal TTraits m_Traits;

        protected BaseUxmlFactory() => m_Traits = new TTraits();

        [Unbound.EditorFaithful("Base factories accept every attribute bag, including null; Unity 6000.0.71f1, tests/projects/uxmlbaseapi")]
        public virtual bool AcceptsAttributeBag(IUxmlAttributes bag, CreationContext cc) => true;

        public virtual string uxmlName => typeof(TCreatedType).Name;

        public virtual string uxmlNamespace => typeof(TCreatedType).Namespace ?? string.Empty;

        public virtual string uxmlQualifiedName => typeof(TCreatedType).FullName;

        public virtual Type uxmlType => typeof(TCreatedType);

        public bool canHaveAnyAttribute => m_Traits.canHaveAnyAttribute;

        // Factories expose their traits' schema, including custom overrides and inherited descriptions
        // (Unity 6000.0.71f1, tests/projects/uxmlbaseapi).
        public virtual IEnumerable<UxmlAttributeDescription> uxmlAttributesDescription => m_Traits.uxmlAttributesDescription;

        public virtual IEnumerable<UxmlChildElementDescription> uxmlChildElementsDescription => m_Traits.uxmlChildElementsDescription;

        public virtual string substituteForTypeName => typeof(TCreatedType) != typeof(VisualElement) ? nameof(VisualElement) : string.Empty;

        public virtual string substituteForTypeNamespace => typeof(TCreatedType) != typeof(VisualElement) ? typeof(VisualElement).Namespace : string.Empty;

        public virtual string substituteForTypeQualifiedName => typeof(TCreatedType) != typeof(VisualElement) ? typeof(VisualElement).FullName : string.Empty;
    }

    [global::System.@ObsoleteAttribute("UxmlFactory<TCreatedType, TTraits> is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
    public partial class UxmlFactory<TCreatedType, TTraits> : BaseUxmlFactory<TCreatedType, TTraits>, IUxmlFactory, IBaseUxmlFactory where TCreatedType : VisualElement, new() where TTraits : UxmlTraits, new()
    {
        public UxmlFactory() { }

        /// <summary>Creates the element and initializes it through the traits' Init.</summary>
        public virtual VisualElement Create(IUxmlAttributes bag, CreationContext cc)
        {
            var element = new TCreatedType();
            m_Traits.Init(element, bag, cc);
            return element;
        }
    }

    [global::System.@ObsoleteAttribute("UxmlFactory<TCreatedType> is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
    public partial class UxmlFactory<TCreatedType> : UxmlFactory<TCreatedType, VisualElement.UxmlTraits> where TCreatedType : VisualElement, new()
    {
        public UxmlFactory() { }
    }

    public partial class VisualElement
    {
        [global::System.@ObsoleteAttribute("UxmlFactory is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
        public partial class UxmlFactory : UxmlFactory<VisualElement, VisualElement.UxmlTraits>
        {
            public UxmlFactory() { }
        }

        /// <summary>
        /// The attributes every element reads through the deprecated factory path. As in the Unity
        /// 6000.0.71f1 Editor (tests/projects/uxmllegacy), Init sets each property from its attribute
        /// or, when the attribute is absent, from the description's default: an element's own
        /// constructor state does not survive it. Traits of derived elements change the focus
        /// defaults. `class`, `content-container` and `style` are described here and applied by the
        /// UXML builder.
        /// </summary>
        [global::System.@ObsoleteAttribute("UxmlTraits is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
        public partial class UxmlTraits : UnityEngine.UIElements.UxmlTraits
        {
            protected UxmlStringAttributeDescription m_Name = new UxmlStringAttributeDescription { name = "name" };
            readonly UxmlBoolAttributeDescription m_EnabledSelf = new UxmlBoolAttributeDescription { name = "enabled", defaultValue = true };
            readonly UxmlStringAttributeDescription m_ViewDataKey = new UxmlStringAttributeDescription { name = "view-data-key" };
            protected UxmlEnumAttributeDescription<PickingMode> m_PickingMode = new UxmlEnumAttributeDescription<PickingMode> { name = "picking-mode", obsoleteNames = new[] { "pickingMode" } };
            readonly UxmlStringAttributeDescription m_Tooltip = new UxmlStringAttributeDescription { name = "tooltip" };
            readonly UxmlEnumAttributeDescription<UsageHints> m_UsageHints = new UxmlEnumAttributeDescription<UsageHints> { name = "usage-hints" };

            // The former focus attribute: when present it sets the tab index and focusability,
            // which the attributes below then set again.
            protected UxmlIntAttributeDescription focusIndex { get; set; } = new UxmlIntAttributeDescription { name = null, obsoleteNames = new[] { "focus-index", "focusIndex" }, defaultValue = -1 };

            readonly UxmlIntAttributeDescription m_TabIndex = new UxmlIntAttributeDescription { name = "tabindex", defaultValue = 0 };

            protected UxmlBoolAttributeDescription focusable { get; set; } = new UxmlBoolAttributeDescription { name = "focusable", defaultValue = false };

            readonly UxmlStringAttributeDescription m_Class = new UxmlStringAttributeDescription { name = "class" };
            readonly UxmlStringAttributeDescription m_ContentContainer = new UxmlStringAttributeDescription { name = "content-container", obsoleteNames = new[] { "contentContainer" } };
            readonly UxmlStringAttributeDescription m_Style = new UxmlStringAttributeDescription { name = "style" };
            readonly UxmlAssetAttributeDescription<Object> m_DataSource = new UxmlAssetAttributeDescription<Object> { name = "data-source" };
            readonly UxmlStringAttributeDescription m_DataSourcePath = new UxmlStringAttributeDescription { name = "data-source-path" };
            readonly UxmlTypeAttributeDescription<object> m_DataSourceType = new UxmlTypeAttributeDescription<object> { name = "data-source-type" };

            public UxmlTraits() { }

            public override IEnumerable<UxmlChildElementDescription> uxmlChildElementsDescription
            {
                get { yield return new UxmlChildElementDescription(typeof(VisualElement)); }
            }

            public override void Init(VisualElement ve, IUxmlAttributes bag, CreationContext cc)
            {
                base.Init(ve, bag, cc);
                if (ve == null) throw new ArgumentNullException(nameof(ve));
                ve.name = m_Name.GetValueFromBag(bag, cc);
                ve.SetEnabled(m_EnabledSelf.GetValueFromBag(bag, cc));
                ve.viewDataKey = m_ViewDataKey.GetValueFromBag(bag, cc);
                ve.pickingMode = m_PickingMode.GetValueFromBag(bag, cc);
                ve.usageHints = m_UsageHints.GetValueFromBag(bag, cc);
                ve.tooltip = m_Tooltip.GetValueFromBag(bag, cc);
                int index = 0;
                if (focusIndex.TryGetValueFromBag(bag, cc, ref index))
                {
                    ve.tabIndex = index >= 0 ? index : 0;
                    ve.focusable = index >= 0;
                }
                ve.tabIndex = m_TabIndex.GetValueFromBag(bag, cc);
                ve.focusable = focusable.GetValueFromBag(bag, cc);
                ve.dataSource = m_DataSource.GetValueFromBag(bag, cc);
                ve.dataSourcePath = new Unity.Properties.PropertyPath(m_DataSourcePath.GetValueFromBag(bag, cc));
                ve.dataSourceType = m_DataSourceType.GetValueFromBag(bag, cc);
            }
        }
    }

    public partial class BindableElement
    {
        [global::System.@ObsoleteAttribute("UxmlFactory is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
        public partial class UxmlFactory : UxmlFactory<BindableElement, BindableElement.UxmlTraits>
        {
            public UxmlFactory() { }
        }

        [global::System.@ObsoleteAttribute("UxmlTraits is deprecated and will be removed. Use UxmlElementAttribute instead.", false)]
        public partial class UxmlTraits : VisualElement.UxmlTraits
        {
            readonly UxmlStringAttributeDescription m_PropertyPath = new UxmlStringAttributeDescription { name = "binding-path" };

            public UxmlTraits() { }

            public override void Init(VisualElement ve, IUxmlAttributes bag, CreationContext cc)
            {
                base.Init(ve, bag, cc);
                // An empty path leaves the element's own (tests/projects/uxmllegacy, bindable*).
                var path = m_PropertyPath.GetValueFromBag(bag, cc);
                if (!string.IsNullOrEmpty(path) && ve is IBindable bindable) bindable.bindingPath = path;
            }
        }
    }
}
