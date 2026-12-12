using System;
using Unbound.Runtime;
using UnityEditor.Audio;
using UnityEngine.Audio;
using Xunit;

namespace UnityEngine.Tests
{
    public sealed class AudioPerformanceTests : IDisposable
    {
        sealed class FilterReadProbe : MonoBehaviour
        {
            void OnAudioFilterRead(float[] data, int channels) { }
        }

        readonly VirtualAudioBackend m_Backend = new VirtualAudioBackend();

        public AudioPerformanceTests()
        {
            Time.ResetForPlayMode();
            AudioSystem.ResetForTests();
            AudioBackend.Use(m_Backend);
        }

        public void Dispose()
        {
            AudioSystem.ResetForTests();
            Time.ResetForPlayMode();
        }

        static (AudioMixer mixer, AudioMixerGroup master, AudioMixerGroup sfx, AudioMixerGroup music, AudioMixerEffectController atten) CreateMixer()
        {
            var mixer = new AudioMixer { m_Name = "PerfMixer" };
            var master = new AudioMixerGroup { m_Name = "Master", m_Mixer = mixer, m_VolumeGuid = "vol_master" };
            var sfx = new AudioMixerGroup { m_Name = "SFX", m_Mixer = mixer, m_Parent = master, m_VolumeGuid = "vol_sfx" };
            var music = new AudioMixerGroup { m_Name = "Music", m_Mixer = mixer, m_Parent = master, m_VolumeGuid = "vol_music" };
            var masterAtten = new AudioMixerEffectController("Attenuation") { m_EffectId = "fx_master_atten" };
            var sfxAtten = new AudioMixerEffectController("Attenuation") { m_EffectId = "fx_sfx_atten" };
            var musicAtten = new AudioMixerEffectController("Attenuation") { m_EffectId = "fx_music_atten" };
            var lp = new AudioMixerEffectController("Lowpass") { m_EffectId = "fx_sfx_lp" };
            lp.m_ParameterGuids["Cutoff freq"] = "lp_cutoff";
            lp.m_Parameters.Add("lp_cutoff");

            master.m_Effects.Add(masterAtten.Data);
            master.m_Children.Add(sfx);
            master.m_Children.Add(music);
            sfx.m_Effects.Add(sfxAtten.Data);
            sfx.m_Effects.Add(lp.Data);
            music.m_Effects.Add(musicAtten.Data);
            mixer.m_MasterGroup = master;
            mixer.m_Exposed["SfxVolume"] = "vol_sfx";
            mixer.m_Exposed["SfxCutoff"] = "lp_cutoff";

            var snap = new AudioMixerSnapshot { m_Name = "Default", m_Mixer = mixer };
            snap.m_Values["vol_master"] = 0f;
            snap.m_Values["vol_sfx"] = -3f;
            snap.m_Values["vol_music"] = 0f;
            snap.m_Values["lp_cutoff"] = 5000f;
            mixer.m_Snapshots.Add(snap);
            mixer.m_StartSnapshot = snap;
            mixer.Build();
            AudioSystem.Add(mixer);
            return (mixer, master, sfx, music, sfxAtten);
        }

        [Fact]
        public void UpdateAudio_SteadyState_ZeroManagedAllocations_WithMixersSourcesAndFilters()
        {
            var (_, master, sfx, _, _) = CreateMixer();
            var listenerGo = new GameObject("Listener");
            listenerGo.AddComponent<AudioListener>();

            var clip = AudioClip.Create("Tone", 48000, 2, 48000, false);
            var sources = new AudioSource[100];
            for (int i = 0; i < sources.Length; i++)
            {
                var go = new GameObject("Src");
                go.transform.position = new Vector3(i * 1.5f, 0f, 0f);
                var src = go.AddComponent<AudioSource>();
                src.clip = clip;
                src.loop = true;
                src.spatialBlend = 1f;
                src.outputAudioMixerGroup = (i & 1) == 0 ? master : sfx;
                if (i < 4) go.AddComponent<FilterReadProbe>();
                src.Play();
                sources[i] = src;
            }

            Time.s_RealDeltaTime = 1.0 / 60.0;
            Time.s_FrameDeltaTime = 1.0 / 60.0;

            // Warm up initial registration, filter delegate caches, and group sync state.
            for (int i = 0; i < 3; i++)
            {
                AudioSystem.AdvanceClock();
                AudioSystem.Update();
            }

            int groupUpdatesBefore = m_Backend.GroupUpdateCount;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 50; i++)
            {
                AudioSystem.AdvanceClock();
                AudioSystem.Update();
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(0L, allocated);
            Assert.Equal(groupUpdatesBefore, m_Backend.GroupUpdateCount);
        }

        [Fact]
        public void AudioMixerGroup_DirtyTracking_DetectsMutationsAndSkipsSteadyFrames()
        {
            var (mixer, master, sfx, music, sfxAtten) = CreateMixer();
            var listenerGo = new GameObject("Listener");
            listenerGo.AddComponent<AudioListener>();
            var srcGo = new GameObject("Source");
            var src = srcGo.AddComponent<AudioSource>();
            src.outputAudioMixerGroup = sfx;

            AudioSystem.Update();
            int afterInitial = m_Backend.GroupUpdateCount;

            // Steady frames skip redundant group updates.
            AudioSystem.Update();
            AudioSystem.Update();
            Assert.Equal(afterInitial, m_Backend.GroupUpdateCount);

            // SetFloat triggers update on next frame, then returns to steady.
            Assert.True(mixer.SetFloat("SfxVolume", -12f));
            AudioSystem.Update();
            int afterSetFloat = m_Backend.GroupUpdateCount;
            Assert.True(afterSetFloat > afterInitial);
            AudioSystem.Update();
            Assert.Equal(afterSetFloat, m_Backend.GroupUpdateCount);

            // Effect parameter change triggers update.
            Assert.True(mixer.SetFloat("SfxCutoff", 1200f));
            AudioSystem.Update();
            int afterCutoff = m_Backend.GroupUpdateCount;
            Assert.True(afterCutoff > afterSetFloat);

            // Direct mute / bypass mutations trigger update.
            sfx.m_Mute = true;
            AudioSystem.Update();
            int afterMute = m_Backend.GroupUpdateCount;
            Assert.True(afterMute > afterCutoff);
            sfx.m_Mute = false;
            AudioSystem.Update();
            int afterUnmute = m_Backend.GroupUpdateCount;
            Assert.True(afterUnmute > afterMute);

            sfxAtten.m_Bypass = true;
            AudioSystem.Update();
            int afterBypass = m_Backend.GroupUpdateCount;
            Assert.True(afterBypass > afterUnmute);

            // ClearFloat triggers update.
            Assert.True(mixer.ClearFloat("SfxVolume"));
            AudioSystem.Update();
            int afterClear = m_Backend.GroupUpdateCount;
            Assert.True(afterClear > afterBypass);

            // AudioSettings reset invalidates cached sync generation.
            AudioSystem.OnReset();
            AudioSystem.Update();
            Assert.True(m_Backend.GroupUpdateCount > afterClear);

            // Snapshot transition triggers updates while interpolating, then returns to steady.
            var quiet = new AudioMixerSnapshot { m_Name = "Quiet", m_Mixer = mixer };
            quiet.m_Values["vol_master"] = 0f;
            quiet.m_Values["vol_sfx"] = -20f;
            quiet.m_Values["lp_cutoff"] = 1000f;
            mixer.m_Snapshots.Add(quiet);
            quiet.TransitionTo(0.1f);
            Time.BeginFrame(0.05);
            Time.BeginFrame(0.05);
            int beforeTrans = m_Backend.GroupUpdateCount;
            AudioSystem.Update();
            int midTrans = m_Backend.GroupUpdateCount;
            Assert.True(midTrans > beforeTrans);
            Time.BeginFrame(0.05);
            AudioSystem.Update();
            int endTrans = m_Backend.GroupUpdateCount;
            Assert.True(endTrans > midTrans);
            Time.BeginFrame(0.05);
            AudioSystem.Update();
            Assert.Equal(endTrans, m_Backend.GroupUpdateCount);

            // Solo (muting sibling sfx), bypassEffects, observeOutput, and outputAudioMixerGroup rerouting trigger updates.
            music.m_Solo = true;
            AudioSystem.Update();
            int afterSolo = m_Backend.GroupUpdateCount;
            Assert.True(afterSolo > endTrans);
            music.m_Solo = false;
            AudioSystem.Update();

            sfx.m_BypassEffects = true;
            AudioSystem.Update();
            int afterGroupBypass = m_Backend.GroupUpdateCount;
            Assert.True(afterGroupBypass > afterSolo);

            sfx.m_ObserveOutput = true;
            AudioSystem.Update();
            int afterObserve = m_Backend.GroupUpdateCount;
            Assert.True(afterObserve > afterGroupBypass);

            var busMixer = new AudioMixer { m_Name = "BusMixer" };
            var busMaster = new AudioMixerGroup { m_Name = "BusMaster", m_Mixer = busMixer, m_VolumeGuid = "bus_vol" };
            busMaster.m_Effects.Add(new AudioMixerEffectController("Attenuation") { m_EffectId = "bus_atten" }.Data);
            busMixer.m_MasterGroup = busMaster;
            busMixer.Build();
            mixer.outputAudioMixerGroup = busMaster;
            AudioSystem.Update();
            Assert.True(m_Backend.GroupUpdateCount > afterObserve);

            // A failing backend or DspConfiguration validation must not leave the group marked clean.
            sfx.m_BypassEffects = false;
            AudioSystem.Update();
            int cleanCount = m_Backend.GroupUpdateCount;
            AudioSystem.Update();
            Assert.Equal(cleanCount, m_Backend.GroupUpdateCount);

            // ForceSync (via PushGroup) clears m_HasSyncedState before UpdateGroup, so even with
            // unchanged fields the next AudioSystem.Update() retries syncing.
            m_Backend.FailNextGroupUpdate = true;
            Assert.Throws<InvalidOperationException>(() => AudioSystem.PushGroup(sfx));
            int afterPushFail = m_Backend.GroupUpdateCount;
            AudioSystem.Update();
            Assert.Equal(afterPushFail + 1, m_Backend.GroupUpdateCount);

            int beforeFail = m_Backend.GroupUpdateCount;
            var badEffect = new AudioMixerEffectController("UnsupportedEffect") { m_EffectId = "fx_bad" };
            sfx.m_Effects.Add(badEffect.Data);
            Assert.Throws<NotSupportedException>(() => AudioSystem.Update());
            Assert.Throws<NotSupportedException>(() => AudioSystem.PushGroup(sfx));
            Assert.Throws<NotSupportedException>(() => AudioSystem.Update());
            Assert.True(m_Backend.GroupUpdateCount > beforeFail);
            sfx.m_Effects.Remove(badEffect.Data);
            int beforeRecover = m_Backend.GroupUpdateCount;
            AudioSystem.Update();
            int afterRecover = m_Backend.GroupUpdateCount;
            Assert.True(afterRecover > beforeRecover);
            AudioSystem.Update();
            Assert.Equal(afterRecover, m_Backend.GroupUpdateCount);
        }

        sealed class OrderedFilterReadProbe : MonoBehaviour
        {
            public System.Collections.Generic.List<int> Log;
            public int Tag;
            void OnAudioFilterRead(float[] data, int channels) => Log?.Add(Tag);
        }

        sealed class SecondFilterReadProbe : MonoBehaviour
        {
            public System.Collections.Generic.List<int> Log;
            public int Tag;
            void OnAudioFilterRead(float[] data, int channels) => Log?.Add(Tag);
        }

        [Fact]
        public unsafe void AudioFilters_DetectsAddDisableEnableRemoveAndReorderAfterSteadyFrames()
        {
            var listenerGo = new GameObject("Listener");
            var listener = listenerGo.AddComponent<AudioListener>();
            var srcGo = new GameObject("Source");
            var src = srcGo.AddComponent<AudioSource>();
            var orderLog = new System.Collections.Generic.List<int>();

            // Steady frames with no filter scripts.
            AudioSystem.Update();
            AudioSystem.Update();
            Assert.False(src.m_HasFilter);
            Assert.Equal(0, m_Backend.LastFrame.Flags & AudioFrameFlags.ListenerFilter);
            Assert.Equal(0u, AudioFilters.ListenerPlan);

            // Add filter scripts to source and listener.
            var sf1 = srcGo.AddComponent<FilterReadProbe>();
            var lf1 = listenerGo.AddComponent<OrderedFilterReadProbe>();
            lf1.Log = orderLog;
            lf1.Tag = 1;
            AudioSystem.Update();
            Assert.True(src.m_HasFilter);
            Assert.NotEqual(0, m_Backend.LastFrame.Flags & AudioFrameFlags.ListenerFilter);
            uint plan1 = AudioFilters.ListenerPlan;
            if (Compat.AudioListenerChainMeasured) Assert.NotEqual(0u, plan1);

            // Steady frame keeps the same listener plan without reallocating.
            AudioSystem.Update();
            Assert.Equal(plan1, AudioFilters.ListenerPlan);

            // Disable scripts -> removed from active filters.
            sf1.enabled = false;
            lf1.enabled = false;
            AudioSystem.Update();
            Assert.False(src.m_HasFilter);
            Assert.Equal(0, m_Backend.LastFrame.Flags & AudioFrameFlags.ListenerFilter);
            Assert.Equal(0u, AudioFilters.ListenerPlan);

            // Re-enable and add a second script, then reorder.
            sf1.enabled = true;
            lf1.enabled = true;
            var lf2 = listenerGo.AddComponent<SecondFilterReadProbe>();
            lf2.Log = orderLog;
            lf2.Tag = 2;
            AudioSystem.Update();
            Assert.True(src.m_HasFilter);
            Assert.NotEqual(0, m_Backend.LastFrame.Flags & AudioFrameFlags.ListenerFilter);
            uint plan2 = AudioFilters.ListenerPlan;
            if (Compat.AudioListenerChainMeasured) Assert.NotEqual(0u, plan2);

            float* scratch = stackalloc float[4];
            orderLog.Clear();
            AudioFilters.Dispatch(AudioCallbackKind.ListenerFilter, plan2, scratch, 2, 2, 0);
            Assert.Equal(new[] { 1, 2 }, orderLog);

            int i1 = listenerGo.m_Components.IndexOf(lf1);
            int i2 = listenerGo.m_Components.IndexOf(lf2);
            (listenerGo.m_Components[i1], listenerGo.m_Components[i2]) = (listenerGo.m_Components[i2], listenerGo.m_Components[i1]);
            AudioSystem.Update();
            uint plan3 = AudioFilters.ListenerPlan;
            if (Compat.AudioListenerChainMeasured) Assert.NotEqual(plan2, plan3);

            orderLog.Clear();
            AudioFilters.Dispatch(AudioCallbackKind.ListenerFilter, plan3, scratch, 2, 2, 0);
            Assert.Equal(new[] { 2, 1 }, orderLog);

            // Remove both listener scripts -> plan clears.
            listenerGo.m_Components.Remove(lf1);
            listenerGo.m_Components.Remove(lf2);
            AudioSystem.Update();
            Assert.Equal(0, m_Backend.LastFrame.Flags & AudioFrameFlags.ListenerFilter);
            Assert.Equal(0u, AudioFilters.ListenerPlan);
        }

        [Fact]
        public void UpdateAudio_NoListenerWarningFiresOnceAndRearmsAfterListenerRemoval()
        {
            var warnings = 0;
            Application.LogCallback handler = (msg, _, type) =>
            {
                if (type == LogType.Warning && msg.Contains("There are no audio listeners")) warnings++;
            };
            Application.logMessageReceived += handler;
            try
            {
                var clip = AudioClip.Create("Tone", 48000, 1, 48000, false);
                var srcGo = new GameObject("Source");
                var src = srcGo.AddComponent<AudioSource>();
                src.clip = clip;
                src.loop = true;
                src.Play();

                // Warns once while playing with no listener.
                AudioSystem.Update();
                AudioSystem.Update();
                Assert.Equal(1, warnings);

                // Adding a listener clears the warning latch; removing it re-arms the warning.
                var listenerGo = new GameObject("Listener");
                var listener = listenerGo.AddComponent<AudioListener>();
                AudioSystem.Update();
                Assert.Equal(1, warnings);

                listener.enabled = false;
                AudioSystem.Update();
                AudioSystem.Update();
                Assert.Equal(2, warnings);
            }
            finally
            {
                Application.logMessageReceived -= handler;
            }
        }

        [Fact]
        public void LazySourceHandle_PreservesIsVirtualStateForUnplayedClipSources()
        {
            m_Backend.EnableLazySourceHandle = true;
            var listenerGo = new GameObject("Listener");
            listenerGo.AddComponent<AudioListener>();
            var clip = AudioClip.Create("Tone", 48000, 1, 48000, false);

            var srcGo = new GameObject("IdleSource");
            var src = srcGo.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.clip = clip;

            // Before the first audio frame, no native source exists yet.
            Assert.Equal(0UL, src.m_Handle);
            Assert.False(src.isVirtual);

            // After Update(), the lazy path still defers handle creation while matching Unity's
            // isVirtual == true for an unplayed source with a loaded clip (tests/projects/mixersuspend).
            AudioSystem.Update();
            Assert.Equal(0UL, src.m_Handle);
            Assert.True(src.isVirtual);
            Assert.False(src.isPlaying);

            // Disabling keeps the last flushed clip's isVirtual state, matching an eager handle.
            src.enabled = false;
            Assert.True(src.isVirtual);
            src.enabled = true;

            // Clearing the clip updates isVirtual on the next audio frame.
            src.clip = null;
            Assert.True(src.isVirtual);
            AudioSystem.Update();
            Assert.Equal(0UL, src.m_Handle);
            Assert.False(src.isVirtual);

            // Reassigning the clip and materializing Handle before Flush() still preserves isVirtual
            // until a packet is sent, and Play() flushes the clip and transitions out of virtual.
            src.clip = clip;
            AudioSystem.Update();
            Assert.Equal(0UL, src.m_Handle);
            Assert.True(src.isVirtual);

            _ = src.Handle;
            Assert.NotEqual(0UL, src.m_Handle);
            Assert.True(src.isVirtual);

            src.Play();
            Assert.NotEqual(0UL, src.m_Handle);
            Assert.True(src.isPlaying);
            Assert.False(src.isVirtual);
        }
    }
}
