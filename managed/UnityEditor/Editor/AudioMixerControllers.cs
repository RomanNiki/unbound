using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Audio;

namespace UnityEditor
{
    public abstract partial class IAudioEffectPlugin
    {
        public abstract bool SetFloatParameter(string name, float value);
        public abstract bool GetFloatParameter(string name, out float value);
        public abstract bool GetFloatParameterInfo(string name, out float minRange, out float maxRange, out float defaultValue);
        public abstract bool GetFloatBuffer(string name, out float[] data, int numsamples);
        public abstract int GetSampleRate();
        public abstract bool IsPluginEditableAndEnabled();
        protected IAudioEffectPlugin() { }
    }
}

namespace UnityEditor.Audio
{
    /// <summary>Editor representation of an AudioMixer asset (<c>classID: 241</c>).</summary>
    [global::UnityEngine.ExcludeFromPresetAttribute]
    [ClassId(241)]
    internal sealed partial class AudioMixerController : AudioMixer
    {
        public AudioMixerController() { }

        public AudioMixerGroupController masterGroup
        {
            get => m_MasterGroup as AudioMixerGroupController;
            set => m_MasterGroup = value;
        }

        public AudioMixerSnapshot startSnapshot
        {
            get => m_StartSnapshot;
            set => m_StartSnapshot = value;
        }

        public AudioMixerSnapshotController TargetSnapshot
        {
            get => m_TargetSnapshot as AudioMixerSnapshotController;
            set => m_TargetSnapshot = value;
        }

        public AudioMixerSnapshotController[] snapshots
        {
            get
            {
                var list = new List<AudioMixerSnapshotController>(m_Snapshots.Count);
                foreach (var s in m_Snapshots)
                    if (s is AudioMixerSnapshotController sc) list.Add(sc);
                return list.ToArray();
            }
            set
            {
                m_Snapshots.Clear();
                if (value != null)
                    foreach (var s in value)
                        if (s != null) m_Snapshots.Add(s);
            }
        }

        public int numExposedParameters => m_Exposed.Count;
    }

    /// <summary>Editor representation of an AudioMixerGroup (<c>classID: 243</c>).</summary>
    [global::UnityEngine.ExcludeFromPresetAttribute]
    [ClassId(243)]
    internal partial class AudioMixerGroupController : AudioMixerGroup
    {
        internal AudioMixerGroupController() { }
        public AudioMixerGroupController(AudioMixer owner) => m_Mixer = owner;

        public GUID groupID => string.IsNullOrEmpty(m_GroupId) ? default : new GUID(m_GroupId);
        public AudioMixerController controller => m_Mixer as AudioMixerController;

        public AudioMixerGroupController[] children
        {
            get
            {
                var list = new List<AudioMixerGroupController>(m_Children.Count);
                foreach (var c in m_Children)
                    if (c is AudioMixerGroupController gc) list.Add(gc);
                return list.ToArray();
            }
            set
            {
                m_Children.Clear();
                if (value != null)
                    foreach (var c in value)
                        if (c != null) m_Children.Add(c);
            }
        }

        public AudioMixerEffectController[] effects
        {
            get
            {
                var list = new List<AudioMixerEffectController>(m_Effects.Count);
                foreach (var e in m_Effects)
                    if (e?.Owner is AudioMixerEffectController ec) list.Add(ec);
                return list.ToArray();
            }
            set
            {
                m_Effects.Clear();
                if (value != null)
                    foreach (var e in value)
                        if (e != null) m_Effects.Add(e.Data);
            }
        }

        public bool mute { get => m_Mute; set => m_Mute = value; }
        public bool solo { get => m_Solo; set => m_Solo = value; }
        public bool bypassEffects { get => m_BypassEffects; set => m_BypassEffects = value; }

        /// <summary>Matches the Unity 6000.0.71f1 Editor: returns the group's <see cref="Object.name"/>.</summary>
        public string GetDisplayString() => name;

        /// <summary>Matches the Unity 6000.0.71f1 Editor: returns the group's <see cref="Object.name"/>
        /// rather than <see cref="Object.ToString"/>'s type-qualified format.</summary>
        public override string ToString() => name;
    }

    /// <summary>Editor representation of an AudioMixerSnapshot (<c>classID: 245</c>).</summary>
    [global::UnityEngine.HelpURLAttribute("class-AudioMixer")]
    [ClassId(245)]
    internal partial class AudioMixerSnapshotController : AudioMixerSnapshot
    {
        internal AudioMixerSnapshotController() { }
        public AudioMixerSnapshotController(AudioMixer owner) => m_Mixer = owner;

        public GUID snapshotID => string.IsNullOrEmpty(m_SnapshotId) ? default : new GUID(m_SnapshotId);
    }

    /// <summary>Parameter metadata for an AudioMixer effect (<see cref="MixerEffectDefinitions"/>).</summary>
    internal partial struct MixerParameterDefinition
    {
        public string name;
        public string description;
        public string units;
        public float displayScale;
        public float displayExponent;
        public float minRange;
        public float maxRange;
        public float defaultValue;
    }

    /// <summary>An effect of a mixer group (<c>classID: 244</c>): wraps runtime
    /// <see cref="AudioMixerEffectData"/> while preserving Unity's exact <c>UnityEngine.Object</c>
    /// inheritance for Editor API compatibility.</summary>
    [ClassId(244)]
    internal partial class AudioMixerEffectController : UnityEngine.Object
    {
        internal readonly AudioMixerEffectData Data;

        internal string m_EffectName { get => Data.m_EffectName; set => Data.m_EffectName = value; }
        internal string m_EffectId { get => Data.m_EffectId; set => Data.m_EffectId = value; }
        internal bool m_Bypass { get => Data.m_Bypass; set => Data.m_Bypass = value; }
        internal bool m_EnableWetMix { get => Data.m_EnableWetMix; set => Data.m_EnableWetMix = value; }
        internal string m_MixLevelGuid { get => Data.m_MixLevelGuid; set => Data.m_MixLevelGuid = value; }
        internal AudioMixerEffectController m_SendTarget
        {
            get => Data.m_SendTarget?.Owner as AudioMixerEffectController;
            set => Data.m_SendTarget = value?.Data;
        }
        internal Dictionary<string, string> m_ParameterGuids => Data.m_ParameterGuids;
        internal List<string> m_Parameters => Data.m_Parameters;

        internal AudioMixerEffectController() => Data = new AudioMixerEffectData(this);
        public AudioMixerEffectController(string name)
        {
            Data = new AudioMixerEffectData(this) { m_EffectName = name };
            m_Name = name;
        }

        public GUID effectID => string.IsNullOrEmpty(m_EffectId) ? default : new GUID(m_EffectId);
        public string effectName => m_EffectName;
        public AudioMixerEffectController sendTarget { get => m_SendTarget; set => m_SendTarget = value; }
        public bool enableWetMix { get => m_EnableWetMix; set => m_EnableWetMix = value; }
        public bool bypass { get => m_Bypass; set => m_Bypass = value; }

        public bool IsSend() => Data.IsSend();
        public bool IsReceive() => Data.IsReceive();
        public bool IsDuckVolume() => Data.IsDuckVolume();
        public bool IsAttenuation() => Data.IsAttenuation();

        internal string Parameter(string name) => Data.Parameter(name);
        internal void ReadSerialized(YNode body, IReferenceResolver resolver) => Data.ReadSerialized(body, resolver);

        /// <summary>Invokes the native plugin's <c>getfloatbuffer</c> callback on this effect's
        /// live instance in <paramref name="controller"/>. Matches the Unity 6000.0.71f1 Editor
        /// (<c>tests/projects/audionativedsp</c> <c>getfloatbuf.*</c>).</summary>
        public bool GetFloatBuffer(AudioMixerController controller, string name, out float[] data, int numsamples)
        {
            data = new float[Math.Max(0, numsamples)];
            if (!Compat.AudioSpatializerPluginsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Audio.AudioMixerEffectController.GetFloatBuffer");
                return false;
            }
            if (controller == null || string.IsNullOrEmpty(name)) return false;
            controller.Build();
            var group = controller.FindEffectGroup(Data);
            if (group == null) return false;
            ulong handle = group.Handle;
            return AudioBackend.Current.GetMixerEffectFloatBuffer(handle, m_EffectId, name, data);
        }
    }

    /// <summary>Public bridge passed to custom <see cref="IAudioEffectPluginGUI"/> inspectors.</summary>
    public partial class AudioMixerEffectPlugin : IAudioEffectPlugin
    {
        internal AudioMixerController m_Controller;
        internal AudioMixerEffectController m_Effect;
        internal MixerParameterDefinition[] m_ParamDefs;

        public AudioMixerEffectPlugin() { }

        public override bool SetFloatParameter(string name, float value)
        {
            if (m_Controller == null || m_Effect == null || string.IsNullOrEmpty(name)) return false;
            var guid = m_Effect.Parameter(name);
            if (guid == null) return false;
            m_Controller.Build();
            m_Controller.m_PendingClears.Remove(guid);
            m_Controller.m_Overrides[guid] = value;
            return true;
        }

        public override bool GetFloatParameter(string name, out float value)
        {
            value = 0f;
            if (m_Controller == null || m_Effect == null || string.IsNullOrEmpty(name)) return false;
            var guid = m_Effect.Parameter(name);
            if (guid == null) return false;
            m_Controller.Build();
            value = m_Controller.Value(guid);
            return true;
        }

        public override bool GetFloatParameterInfo(string name, out float minRange, out float maxRange, out float defaultValue)
        {
            minRange = 0f; maxRange = 0f; defaultValue = 0f;
            if (m_ParamDefs == null || string.IsNullOrEmpty(name)) return false;
            for (int i = 0; i < m_ParamDefs.Length; i++)
            {
                if (m_ParamDefs[i].name == name)
                {
                    minRange = m_ParamDefs[i].minRange;
                    maxRange = m_ParamDefs[i].maxRange;
                    defaultValue = m_ParamDefs[i].defaultValue;
                    return true;
                }
            }
            return false;
        }

        /// <summary>Calls <see cref="AudioMixerEffectController.GetFloatBuffer"/> and returns
        /// <c>true</c>, matching the Unity 6000.0.71f1 Editor
        /// (<c>tests/projects/audionativedsp</c> <c>getfloatbuf.plugin_*</c>).</summary>
        public override bool GetFloatBuffer(string name, out float[] data, int numsamples)
        {
            if (!Compat.AudioSpatializerPluginsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Audio.AudioMixerEffectPlugin.GetFloatBuffer");
                data = new float[Math.Max(0, numsamples)];
                return false;
            }
            if (m_Effect == null)
            {
                data = new float[Math.Max(0, numsamples)];
                return true;
            }
            m_Effect.GetFloatBuffer(m_Controller, name, out data, numsamples);
            return true;
        }

        public override int GetSampleRate() => AudioSettings.outputSampleRate;

        public override bool IsPluginEditableAndEnabled() => m_Controller != null && m_Effect != null && !m_Effect.m_Bypass;
    }

    /// <summary>AudioMixer effect registration and metadata queries, matching Unity 6000.0.71f1
    /// (<c>tests/projects/audionativedsp</c> <c>mixer.def.*</c>).</summary>
    internal sealed partial class MixerEffectDefinitions
    {
        public static string[] GetAudioEffectNames()
        {
            if (!Compat.AudioSpatializerPluginsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Audio.MixerEffectDefinitions.GetAudioEffectNames");
                return Array.Empty<string>();
            }
            return AudioBackend.Current.MixerEffectNames();
        }

        public static MixerParameterDefinition[] GetAudioEffectParameterDesc(string effectName)
        {
            if (!Compat.AudioSpatializerPluginsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Audio.MixerEffectDefinitions.GetAudioEffectParameterDesc");
                return null;
            }
            var defs = AudioBackend.Current.MixerEffectParams(effectName);
            if (defs == null) return null;
            var result = new MixerParameterDefinition[defs.Length];
            for (int i = 0; i < defs.Length; i++)
            {
                result[i] = new MixerParameterDefinition
                {
                    name = defs[i].Name,
                    description = defs[i].Description,
                    units = defs[i].Units,
                    displayScale = defs[i].DisplayScale,
                    displayExponent = defs[i].DisplayExponent,
                    minRange = defs[i].MinRange,
                    maxRange = defs[i].MaxRange,
                    defaultValue = defs[i].DefaultValue,
                };
            }
            return result;
        }

        public static bool EffectCanBeSidechainTarget(AudioMixerEffectController effect)
        {
            if (!Compat.AudioSpatializerPluginsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Audio.MixerEffectDefinitions.EffectCanBeSidechainTarget");
                return false;
            }
            if (effect == null) return false;
            return AudioBackend.Current.MixerEffectCanBeSidechainTarget(effect.m_EffectName);
        }
    }
}
