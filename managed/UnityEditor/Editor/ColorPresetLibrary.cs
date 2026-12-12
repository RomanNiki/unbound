using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityEditor
{
    internal abstract partial class PresetLibrary : ScriptableObject
    {
        public abstract int Count();
        public abstract object GetPreset(int index);
        public abstract void Add(object presetObject, string presetName);
        public abstract void Replace(int index, object newPresetObject);
        public abstract void Remove(int index);
        public abstract void Move(int index, int destIndex, bool insertAfterDestIndex);
        public abstract string GetName(int index);
        public abstract void SetName(int index, string name);

        protected PresetLibrary() { }
    }

    /// <summary>Built-in Editor color preset library asset (<c>.colors</c>, built-in MonoScript
    /// <c>fileID 12323</c> in Unity 6000.0.71f1).</summary>
    [ExcludeFromPreset]
    [AssetFileNameExtension("colors")]
    internal partial class ColorPresetLibrary : PresetLibrary
    {
        [SerializeField]
        List<ColorPreset> m_Presets = new List<ColorPreset>();

        public ColorPresetLibrary() { }

        public override int Count() => m_Presets.Count;

        public override object GetPreset(int index) => m_Presets[index].color;

        public override void Add(object presetObject, string presetName) =>
            m_Presets.Add(new ColorPreset((Color)presetObject, presetName));

        public override void Replace(int index, object newPresetObject) =>
            m_Presets[index].color = (Color)newPresetObject;

        public override void Remove(int index) => m_Presets.RemoveAt(index);

        public override void Move(int index, int destIndex, bool insertAfterDestIndex)
        {
            if (index == destIndex || index < 0 || index >= m_Presets.Count || destIndex < 0 || destIndex >= m_Presets.Count)
                return;
            var item = m_Presets[index];
            m_Presets.RemoveAt(index);
            if (destIndex > index) destIndex--;
            if (insertAfterDestIndex) destIndex++;
            m_Presets.Insert(Math.Clamp(destIndex, 0, m_Presets.Count), item);
        }

        public override string GetName(int index) => m_Presets[index].name;

        public override void SetName(int index, string presetName) => m_Presets[index].name = presetName;

        [Serializable]
        sealed class ColorPreset
        {
            [SerializeField] string m_Name;
            [SerializeField] Color m_Color;

            public ColorPreset() { }

            public ColorPreset(Color preset, string name)
            {
                m_Color = preset;
                m_Name = name;
            }

            public Color color { get => m_Color; set => m_Color = value; }
            public string name { get => m_Name; set => m_Name = value; }
        }
    }
}
