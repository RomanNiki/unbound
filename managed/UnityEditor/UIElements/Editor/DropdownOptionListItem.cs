using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityEditor.UIElements
{
    /// <summary>Editor list item for dropdown options with text and sprite image bindings (matches
    /// the Unity 6000.0.71f1 Editor, tests/projects/scenepropuitk).</summary>
    internal partial class DropdownOptionListItem : BindableElement
    {
        public DropdownOptionListItem(string textPath, string imagePath)
        {
            Add(new TextField { bindingPath = textPath });
            Add(new ObjectField { objectType = typeof(Sprite), bindingPath = imagePath });
        }

        public DropdownOptionListItem() : this("", "") { }

        [Serializable]
        internal new partial class UxmlSerializedData : BindableElement.UxmlSerializedData
        {
            public override object CreateInstance() => new DropdownOptionListItem();

            public UxmlSerializedData() { }
        }
    }
}
