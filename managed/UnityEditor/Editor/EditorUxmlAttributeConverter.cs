using System;
using System.Globalization;
using UnityEngine.UIElements;

namespace UnityEditor.UIElements
{
    internal partial interface IUxmlAttributeConverter
    {
        object FromString(string value, CreationContext cc);
        string ToString(object value, VisualTreeAsset visualTreeAsset);
    }

    /// <summary>Reads a [UxmlAttribute] of type <typeparamref name="T"/> from its UXML text. Unbound
    /// finds the non-abstract converters of the game's assemblies when it first needs one.</summary>
    public abstract partial class UxmlAttributeConverter<T> : IUxmlAttributeConverter
    {
        protected UxmlAttributeConverter() { }

        public abstract T FromString(string value);

        public virtual string ToString(T value) => Convert.ToString(value, CultureInfo.InvariantCulture);

        object IUxmlAttributeConverter.FromString(string value, CreationContext cc) => FromString(value);

        string IUxmlAttributeConverter.ToString(object value, VisualTreeAsset visualTreeAsset) => ToString((T)value);
    }
}
