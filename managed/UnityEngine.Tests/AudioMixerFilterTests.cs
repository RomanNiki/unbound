using System;
using System.Text.Json;
using UnityEditor.Audio;
using UnityEngine.Audio;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    public class AudioMixerFilterTests : IDisposable
    {
        // The effect DSP is measured on this release (Compat); tests of other releases set theirs.
        readonly string m_Release = ProjectInfo.UnityVersion;
        public AudioMixerFilterTests()
        {
            ProjectInfo.UnityVersion = "6000.0.71f1";
            AudioSystem.ResetForTests();
            AudioBackend.Use(new VirtualAudioBackend());
        }
        public void Dispose()
        {
            AudioSystem.ResetForTests();
            ProjectInfo.UnityVersion = m_Release;
        }

        static AudioMixerEffectController UseEffect(AudioMixer mixer, AudioMixerEffectController effect, string name, string[] parameters)
        {
            effect.m_EffectName = name; effect.m_ParameterGuids.Clear();
            foreach (string parameter in parameters)
            {
                effect.m_ParameterGuids[parameter] = parameter; mixer.m_Exposed[parameter] = parameter;
            }
            return effect;
        }

        static (AudioMixer, AudioMixerGroup, AudioMixerEffectController) Fixture()
        {
            var mixer = new AudioMixer();
            var group = new AudioMixerGroup { m_Mixer = mixer, m_Name = "Master", m_VolumeGuid = "volume" };
            var effect = new AudioMixerEffectController { m_EffectName = "Lowpass", m_EffectId = "filter" };
            effect.m_ParameterGuids["Cutoff freq"] = "cutoff";
            effect.m_ParameterGuids["Resonance"] = "resonance";
            group.m_Effects.Add(effect);
            mixer.m_MasterGroup = group;
            mixer.m_Exposed["Cutoff"] = "cutoff";
            mixer.m_Exposed["Resonance"] = "resonance";
            return (mixer, group, effect);
        }

        [Theory]
        [InlineData("6000.0.71f1", true)]
        [InlineData("6000.3.0f1", false)]
        public void ActivatingAMixerSubmitsSilentSiblingGroups(string release, bool eager)
        {
            ProjectInfo.UnityVersion = release;
            var backend = new VirtualAudioBackend();
            AudioBackend.Use(backend);
            var mixer = new AudioMixer();
            var master = new AudioMixerGroup { m_Mixer = mixer, m_Name = "Master" };
            var active = new AudioMixerGroup { m_Mixer = mixer, m_Name = "Active" };
            var silent = new AudioMixerGroup { m_Mixer = mixer, m_Name = "Silent", m_VolumeGuid = "silentVolume" };
            master.m_Children.Add(active); master.m_Children.Add(silent);
            mixer.m_MasterGroup = master;
            mixer.m_Exposed["SilentVolume"] = "silentVolume";
            var snapshot = new AudioMixerSnapshot { m_Mixer = mixer };
            snapshot.m_Values["silentVolume"] = -6f;
            mixer.m_StartSnapshot = snapshot;
            ulong activeHandle = active.Handle;
            Assert.NotEqual(0UL, activeHandle);
            Assert.Equal(eager, silent.m_Handle != 0);
            if (eager)
            {
                ulong silentHandle = silent.m_Handle;
                Assert.Equal(AudioMixer.DecibelsToGain(-6f), backend.GroupGain(silentHandle));
                mixer.SetFloat("SilentVolume", -12f);
                AudioSystem.Update();
                Assert.Equal(AudioMixer.DecibelsToGain(-12f), backend.GroupGain(silentHandle));
                Assert.Equal(silentHandle, silent.Handle);
                Assert.Equal(activeHandle, active.Handle);
            }
        }

        [Fact]
        public void SnapshotStartsAtTheSubmittedOverrideAndClearRevealsItsProgress()
        {
            var (mixer, _, _) = Fixture();
            mixer.m_Exposed["Volume"] = "volume";
            mixer.updateMode = AudioMixerUpdateMode.UnscaledTime;
            Assert.True(mixer.SetFloat("Volume", -3f));
            mixer.Tick(0f, 0f);
            var target = new AudioMixerSnapshot { m_Mixer = mixer };
            target.m_Values["volume"] = -12f;
            target.TransitionTo(1f);
            mixer.Tick(0f, 0.5f);
            Assert.True(mixer.GetFloat("Volume", out float value));
            Assert.Equal(-3f, value);
            Assert.True(mixer.ClearFloat("Volume"));
            mixer.Tick(0f, 0.125f);
            Assert.True(mixer.GetFloat("Volume", out value));
            Assert.Equal(-8.625f, value);
        }

        [Fact]
        public void SnapshotProgressAccumulatesNormalizedFrameDurationsForEveryParameter()
        {
            var (mixer, _, _) = Fixture();
            var start = new AudioMixerSnapshot { m_Mixer = mixer };
            var target = new AudioMixerSnapshot { m_Mixer = mixer };
            mixer.m_Exposed["Control"] = "control";
            start.m_Values["control"] = .75f; target.m_Values["control"] = 1.5f;
            start.TransitionTo(0f); mixer.Tick(0f, 0f);
            target.TransitionTo(4f * (1024f / 44100f));
            float delta = 0.0232199468f;
            foreach (float expected in new[] { .93749994f, 1.12499988f, 1.31249976f, 1.49999976f, 1.5f })
            {
                mixer.Tick(delta, 100f);
                Assert.True(mixer.GetFloat("Control", out var actual));
                Assert.Equal(expected, actual);
            }
            // A different duration and changing steps exercise the shared scheduler outside
            // the audio-buffer fixture; pausing and interrupted targets keep their meanings.
            target = new AudioMixerSnapshot { m_Mixer = mixer };
            target.m_Values["control"] = 3f;
            target.TransitionTo(.7f);
            float progress = 0f;
            foreach (float step in new[] { .13f, 0f, .19f, .07f })
            {
                progress += step / .7f;
                mixer.Tick(step, 100f);
                mixer.GetFloat("Control", out var actual);
                Assert.Equal(1.5f + (3f - 1.5f) * progress, actual);
            }
        }

        [Fact]
        public void InitialSnapshotUsesTheMeasuredEditorSelectionWithStartFallback()
        {
            foreach (var release in new[] { "6000.0.71f1", "6000.1.0f1" })
            foreach (bool selected in new[] { false, true })
            {
                ProjectInfo.UnityVersion = release;
                var (mixer, _, _) = Fixture();
                mixer.m_StartSnapshot = new AudioMixerSnapshot { m_Mixer = mixer };
                mixer.m_StartSnapshot.m_Values["cutoff"] = 1000;
                if (selected)
                {
                    mixer.m_TargetSnapshot = new AudioMixerSnapshot { m_Mixer = mixer };
                    mixer.m_TargetSnapshot.m_Values["cutoff"] = 2000;
                }
                Assert.True(mixer.GetFloat("Cutoff", out var value));
                Assert.Equal(selected && release == "6000.0.71f1" ? 2000 : 1000, value);
                mixer.SetFloat("Cutoff", 3000);
                mixer.Build();
                Assert.True(mixer.GetFloat("Cutoff", out value));
                Assert.Equal(3000, value);
            }
        }

        [Fact]
        public void NamedFilterParametersUseMeasuredDefaultsAndSnapshotOverrides()
        {
            var (mixer, group, effect) = Fixture();
            Assert.True(mixer.GetFloat("Cutoff", out float cutoff));
            Assert.Equal(5000f, cutoff);
            Assert.True(mixer.GetFloat("Resonance", out float resonance));
            Assert.Equal(1f, resonance);
            mixer.SetFloat("Cutoff", 1700f);
            using var payload = JsonDocument.Parse(group.DspConfigurationJson());
            var dsp = payload.RootElement.GetProperty("effects")[0];
            Assert.Equal("Lowpass", dsp.GetProperty("kind").GetString());
            Assert.Equal(1700f, dsp.GetProperty("cutoff").GetSingle());
            Assert.Equal("filter", dsp.GetProperty("id").GetString());
        }

        [Fact]
        public void GroupPayloadPreservesSerializedEffectOrderBypassAndAttenuation()
        {
            var (mixer, group, filter) = Fixture();
            group.m_Effects.Insert(0, new AudioMixerEffectController { m_EffectName = "Attenuation", m_EffectId = "level" });
            group.m_BypassEffects = true;
            var snapshot = new AudioMixerSnapshot { m_Mixer = mixer };
            snapshot.m_Values["volume"] = -6;
            mixer.m_StartSnapshot = snapshot;
            using var payload = JsonDocument.Parse(group.DspConfigurationJson());
            var root = payload.RootElement;
            Assert.True(root.GetProperty("bypass").GetBoolean());
            Assert.Equal("Attenuation", root.GetProperty("effects")[0].GetProperty("kind").GetString());
            Assert.Equal(0.5010594725608826f, root.GetProperty("effects")[0].GetProperty("gain").GetSingle());
            Assert.Equal("Lowpass", root.GetProperty("effects")[1].GetProperty("kind").GetString());
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public void AttenuationSubmissionDependsOnChainPositionEvenWhenTheFollowingEffectIsBypassed(bool effectBypass, bool groupBypass)
        {
            var (_, group, filter) = Fixture();
            var attenuation = new AudioMixerEffectController { m_EffectName = "Attenuation", m_EffectId = "level" };
            group.m_Effects.Insert(0, attenuation);
            filter.m_Bypass = effectBypass; group.m_BypassEffects = groupBypass;
            foreach (bool trailing in new[] { false, true })
            {
                if (trailing) { group.m_Effects.Remove(attenuation); group.m_Effects.Add(attenuation); }
                using var payload = JsonDocument.Parse(group.DspConfigurationJson());
                var dsp = payload.RootElement.GetProperty("effects")[trailing ? 1 : 0];
                Assert.Equal(trailing, dsp.GetProperty("gainImmediate").GetBoolean());
                Assert.Equal(!trailing, dsp.GetProperty("gainRampMeasured").GetBoolean());
            }
        }

        [Fact]
        public void ClearFloatGetterRestoresTheSnapshotWhileDspChangesOnTheNextAudioUpdate()
        {
            var (mixer, _, _) = Fixture();
            var snapshot = new AudioMixerSnapshot { m_Mixer = mixer };
            snapshot.m_Values["cutoff"] = 1000;
            snapshot.TransitionTo(0);
            mixer.GetFloat("Cutoff", out var value);
            Assert.Equal(5000, value);
            mixer.Tick(0, 0);
            mixer.GetFloat("Cutoff", out value);
            Assert.Equal(1000, value);
            mixer.SetFloat("Cutoff", 4000);
            Assert.True(mixer.ClearFloat("Cutoff"));
            mixer.GetFloat("Cutoff", out value);
            // Unity 6000.0 GetFloat contract and audiodistortion's independent captures.
            Assert.Equal(1000, value);
            Assert.Equal(4000, mixer.Value("cutoff"));
            mixer.Tick(0, 0);
            mixer.GetFloat("Cutoff", out value);
            Assert.Equal(1000, value);
        }

        [Fact]
        public void ClearFloatRetainsSubmittedOverrideUntilTheNextAudioUpdate()
        {
            var (mixer, _, _) = Fixture();
            var snapshot = new AudioMixerSnapshot { m_Mixer = mixer };
            snapshot.m_Values["cutoff"] = 1000;
            snapshot.TransitionTo(0);
            mixer.Tick(0, 0);
            mixer.SetFloat("Cutoff", 4000);
            mixer.Tick(0, 0);
            Assert.True(mixer.ClearFloat("Cutoff"));
            Assert.True(mixer.GetFloat("Cutoff", out var value));
            // mixerfilters rate-48000/rate-44100: set_lp.cutoff.8, before submission.
            Assert.Equal(4000, value);
            mixer.Tick(0, 0);
            Assert.True(mixer.GetFloat("Cutoff", out value));
            Assert.Equal(1000, value);
        }

        [Fact]
        public void ClearOfAnAppliedOverrideRetainsItsValueUntilTheAudioUpdate()
        {
            var (mixer, _, _) = Fixture();
            mixer.SetFloat("Cutoff", 4000);
            mixer.Tick(0, 0);
            Assert.True(mixer.ClearFloat("Cutoff"));
            for (int i = 0; i < 3; i++)
            {
                Assert.True(mixer.GetFloat("Cutoff", out var value));
                Assert.Equal(4000, value);
            }
            Assert.True(mixer.ClearFloat("Cutoff"));
            Assert.True(mixer.SetFloat("Cutoff", 6000));
            Assert.True(mixer.GetFloat("Cutoff", out var set));
            Assert.Equal(6000, set);
            Assert.True(mixer.ClearFloat("Cutoff"));
            Assert.True(mixer.GetFloat("Cutoff", out var cleared));
            Assert.Equal(4000, cleared);
            mixer.Tick(0, 0);
            Assert.True(mixer.GetFloat("Cutoff", out var applied));
            Assert.Equal(5000, applied);
        }

        [Fact]
        public void ClearingAnAppliedOverrideResumesTheCurrentSnapshot()
        {
            var (mixer, _, _) = Fixture();
            mixer.SetFloat("Cutoff", 4000);
            mixer.Tick(0, 0);
            var snapshot = new AudioMixerSnapshot { m_Mixer = mixer };
            snapshot.m_Values["cutoff"] = 2000;
            snapshot.TransitionTo(0);
            mixer.Tick(0, 0);
            Assert.True(mixer.GetFloat("Cutoff", out var overridden));
            Assert.Equal(4000, overridden);
            Assert.True(mixer.ClearFloat("Cutoff"));
            Assert.True(mixer.GetFloat("Cutoff", out var clearing));
            Assert.Equal(4000, clearing);
            mixer.Tick(0, 0);
            Assert.True(mixer.GetFloat("Cutoff", out var restored));
            Assert.Equal(2000, restored);
            mixer.SetFloat("Cutoff", 6000);
            mixer.ClearFloat("Cutoff");
            mixer.GetFloat("Cutoff", out var unapplied);
            Assert.Equal(2000, unapplied);
        }

        [Fact]
        public unsafe void GroupObservationDoesNotModifyTheProductionBuffer()
        {
            var (_, group, _) = Fixture();
            float* samples = stackalloc float[] { 1, 2, 3, 4 };
            int observed = 0;
            AudioFilters.ObserveGroup(group, (buffer, channels) => {
                Assert.Equal(2, channels); Assert.Equal(4, buffer.Length);
                observed++; buffer[0] = 999;
            });
            try
            {
                AudioFilters.Dispatch(AudioCallbackKind.GroupOutput, group.m_Handle, samples, 2, 2, 0);
                Assert.Equal(1, observed);
                Assert.Equal(1, samples[0]);
                Assert.Equal(4, samples[3]);
            }
            finally { AudioFilters.ObserveGroup(group, null); }
        }

        [Fact]
        public void EchoDefaultsAndExposedValuesMatchTheNativeStereoMatrix()
        {
            var (mixer, group, effect) = Fixture();
            effect.m_EffectName = "Echo";
            effect.m_ParameterGuids.Clear(); mixer.m_Exposed.Clear();
            string[] names = { "Delay", "Decay", "Max channels", "Drymix", "Wetmix" };
            float[] defaults = { 500, 0, 0, 1, 1 };
            float[] updates = { 40.125f, 0.25f, 0, 0.25f, 0.5f };
            for (int i = 0; i < names.Length; i++)
            {
                effect.m_ParameterGuids[names[i]] = names[i];
                mixer.m_Exposed[names[i]] = names[i];
            }
            for (int i = 0; i < names.Length; i++)
            {
                Assert.True(mixer.GetFloat(names[i], out float value));
                Assert.Equal(defaults[i], value);
                Assert.True(mixer.SetFloat(names[i], updates[i]));
                Assert.True(mixer.GetFloat(names[i], out value));
                Assert.Equal(updates[i], value);
            }
            using var payload = JsonDocument.Parse(group.DspConfigurationJson());
            var dsp = payload.RootElement.GetProperty("effects")[0];
            string[] fields = { "delay", "decay", "maxChannels", "dryMix", "wetMix" };
            Assert.Equal("Echo", dsp.GetProperty("kind").GetString());
            for (int i = 0; i < fields.Length; i++) Assert.Equal(updates[i], dsp.GetProperty(fields[i]).GetSingle());
            effect.m_EnableWetMix = true;
            Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
        }

        [Fact]
        public void SfxReverbSendsEditorDefaultsOverridesAndItsWetMix()
        {
            var (mixer, group, effect) = Fixture();
            effect.m_EffectName = "SFX Reverb";
            effect.m_ParameterGuids.Clear(); mixer.m_Exposed.Clear();
            foreach (var name in AudioMixerEffectController.SfxReverbParameters) effect.m_ParameterGuids[name] = name;
            mixer.m_Exposed["Room"] = "Room";
            Assert.True(mixer.GetFloat("Room", out float room));
            Assert.Equal(-10000f, room);
            Assert.True(mixer.SetFloat("Room", -600f));
            using (var payload = JsonDocument.Parse(group.DspConfigurationJson()))
            {
                var dsp = payload.RootElement.GetProperty("effects")[0];
                Assert.Equal("SFX Reverb", dsp.GetProperty("kind").GetString());
                var sfx = dsp.GetProperty("sfx");
                Assert.Equal(-600f, sfx.GetProperty("room").GetSingle());
                Assert.Equal(0f, sfx.GetProperty("roomLf").GetSingle());
                Assert.Equal(0.02f, sfx.GetProperty("reflectDelay").GetSingle());
                Assert.Equal(250f, sfx.GetProperty("lfReference").GetSingle());
                Assert.Equal(JsonValueKind.Null, dsp.GetProperty("mixLevel").ValueKind);
            }
            effect.m_EnableWetMix = true; effect.m_MixLevelGuid = "wet";
            mixer.m_Exposed["Wet"] = "wet";
            Assert.True(mixer.SetFloat("Wet", -6f));
            using (var payload = JsonDocument.Parse(group.DspConfigurationJson()))
            {
                var dsp = payload.RootElement.GetProperty("effects")[0];
                Assert.Equal(AudioMixer.DspGain(-6f), dsp.GetProperty("mixLevel").GetSingle());
                Assert.True(dsp.GetProperty("mixAudible").GetBoolean());
            }
            Assert.True(mixer.SetFloat("Wet", -70f));
            using (var payload = JsonDocument.Parse(group.DspConfigurationJson()))
                Assert.False(payload.RootElement.GetProperty("effects")[0].GetProperty("mixAudible").GetBoolean());
            foreach (float db in new[] { 3f, 6f, 30f })
            {
                Assert.True(mixer.SetFloat("Wet", db));
                using var payload = JsonDocument.Parse(group.DspConfigurationJson());
                Assert.Equal(AudioMixer.DspGain(db, 30f), payload.RootElement.GetProperty("effects")[0].GetProperty("mixLevel").GetSingle());
            }
            Assert.True(mixer.SetFloat("Wet", 31f));
            Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
            Assert.True(mixer.SetFloat("Wet", 3f));
            ProjectInfo.UnityVersion = "6000.1.0f1";
            Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
        }

        [Fact]
        public void SidechainOwnershipLookupCoversEveryGroupWithoutUpdateAllocations()
        {
            var (mixer, master, target) = Fixture();
            target.m_EffectName = "Receive";
            var sender = new AudioMixerGroup { m_Mixer = mixer, m_Name = "Voice" };
            var send = new AudioMixerEffectController { m_EffectName = "Send", m_SendTarget = target };
            sender.m_Effects.Add(send); master.m_Children.Add(sender);
            mixer.Build();
            Assert.Same(master, mixer.FindEffectGroup(target));
            Assert.Same(sender, mixer.FindEffectGroup(send));
            Assert.Null(mixer.FindEffectGroup(new AudioMixerEffectController()));
            sender.ValidateSidechains();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) sender.ValidateSidechains();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, allocated);
            // Parameter changes and display names do not change ownership or require a rebuild.
            master.m_Name = "Output"; sender.m_Name = "New voice name";
            Assert.Same(master, mixer.FindEffectGroup(target));
            Assert.Same(sender, mixer.FindEffectGroup(send));
        }

        [Fact]
        public void CrossMixerSendTargetsFailOnBothBackendsWithoutDroppingTheTarget()
        {
            var (sender, group, send) = Fixture();
            var (receiver, _, target) = Fixture();
            send.m_EffectName = "Send"; send.m_SendTarget = target;
            receiver.outputAudioMixerGroup = group;
            foreach (Action submit in new Action[] { () => group.DspConfigurationJson(), () => AudioBackend.Current.UpdateGroup(group) })
                Assert.Contains("outside their mixer", Assert.Throws<NotSupportedException>(submit).Message);
            Assert.Same(target, send.m_SendTarget);
            send.m_SendTarget = null;
            group.DspConfigurationJson(); AudioBackend.Current.UpdateGroup(group);
        }

        [Theory]
        [InlineData("Send")]
        [InlineData("Receive")]
        [InlineData("Duck Volume")]
        public void SidechainAcceptanceIsSharedAndReleaseSpecific(string kind)
        {
            var (_, group, effect) = Fixture(); effect.m_EffectName = kind;
            foreach (Action submit in new Action[] { () => group.DspConfigurationJson(), () => AudioBackend.Current.UpdateGroup(group) })
            {
                ProjectInfo.UnityVersion = "6000.3.0f1";
                Assert.Contains("6000.0.71f1", Assert.Throws<NotSupportedException>(submit).Message);
                // Every release of the measured family builds the chain (6000.0.67f1 threw here).
                foreach (var release in new[] { "6000.0.71f1", "6000.0.67f1", "6000.0.0f1" })
                {
                    ProjectInfo.UnityVersion = release;
                    effect.m_EnableWetMix = true;
                    Assert.Contains("wet mixing", Assert.Throws<NotSupportedException>(submit).Message);
                    effect.m_EnableWetMix = false;
                    submit();
                }
            }
        }

        [Theory]
        [InlineData("Send", "level")]
        [InlineData("Duck Volume", "Threshold")]
        [InlineData("Duck Volume", "Ratio")]
        [InlineData("Duck Volume", "Attack Time")]
        [InlineData("Duck Volume", "Release Time")]
        [InlineData("Duck Volume", "Make-up Gain")]
        [InlineData("Duck Volume", "Knee")]
        [InlineData("Duck Volume", "Sidechain Mix")]
        public void UnscaledSidechainSnapshotsAdvanceWhileScaledTimeIsPaused(string kind, string parameter)
        {
            var (mixer, _, effect) = Fixture();
            mixer.updateMode = AudioMixerUpdateMode.UnscaledTime;
            UseEffect(mixer, effect, kind, kind == "Send" ? Array.Empty<string>() : AudioMixerEffectController.DuckParameters);
            if (kind == "Send") { effect.m_MixLevelGuid = parameter; mixer.m_Exposed[parameter] = parameter; }
            mixer.Build();
            float initial = mixer.Value(parameter);
            float change = parameter == "Sidechain Mix" ? -0.25f : 1f;
            var target = new AudioMixerSnapshot { m_Mixer = mixer };
            target.m_Values[parameter] = initial + change;
            target.TransitionTo(1f);
            mixer.Tick(0f, 0.25f);
            Assert.Equal(initial + change * 0.25f, mixer.Value(parameter), 6);
            // Re-selecting the same target keeps the original start and accumulated progress.
            target.TransitionTo(2f);
            mixer.Tick(0f, 0.5f);
            Assert.Equal(initial + change * 0.5f, mixer.Value(parameter), 6);
            mixer.updateMode = AudioMixerUpdateMode.Normal;
            mixer.Tick(0f, 0.75f);
            Assert.Equal(initial + change * 0.5f, mixer.Value(parameter), 6);
            mixer.updateMode = AudioMixerUpdateMode.UnscaledTime;
            Assert.True(mixer.SetFloat(parameter, initial));
            mixer.Tick(0f, 0.25f);
            Assert.Equal(initial, mixer.Value(parameter));
            Assert.True(mixer.ClearFloat(parameter));
            mixer.Tick(0f, 0.25f);
            Assert.Equal(initial + change * 0.75f, mixer.Value(parameter), 6);
            // Weighted calls select a fresh mix even when it contains the same snapshot.
            mixer.TransitionToSnapshots(new[] { target }, new[] { 1f }, 1f);
            mixer.Tick(0f, 0.5f);
            Assert.Equal(initial + change * 0.875f, mixer.Value(parameter), 6);
        }

        [Theory]
        [InlineData("Send", "send")]
        [InlineData("Duck Volume", "Threshold")]
        [InlineData("Duck Volume", "Ratio")]
        [InlineData("Duck Volume", "Attack Time")]
        [InlineData("Duck Volume", "Release Time")]
        [InlineData("Duck Volume", "Make-up Gain")]
        [InlineData("Duck Volume", "Knee")]
        [InlineData("Duck Volume", "Sidechain Mix")]
        public void LinearSidechainSnapshotsUseScaledTimeAndKeepExposedOwnership(string kind, string parameter)
        {
            var (mixer, _, effect) = Fixture();
            UseEffect(mixer, effect, kind, kind == "Send" ? Array.Empty<string>() : AudioMixerEffectController.DuckParameters);
            if (kind == "Send") { effect.m_MixLevelGuid = parameter; mixer.m_Exposed[parameter] = parameter; }
            mixer.Build();
            float initial = mixer.Value(parameter);
            float change = parameter == "Sidechain Mix" ? -0.25f : 1f;
            var start = new AudioMixerSnapshot { m_Mixer = mixer };
            var target = new AudioMixerSnapshot { m_Mixer = mixer };
            start.m_Values[parameter] = initial;
            target.m_Values[parameter] = initial + change;
            mixer.TransitionToSnapshots(new[] { start, target }, new[] { 1f, 3f }, 1f);
            mixer.Tick(0f, 0.5f);
            Assert.Equal(initial, mixer.Value(parameter));
            mixer.Tick(0.5f, 0.5f);
            Assert.Equal(initial + change * 0.375f, mixer.Value(parameter), 6);
            mixer.updateMode = AudioMixerUpdateMode.UnscaledTime;
            Assert.Equal(AudioMixerUpdateMode.UnscaledTime, mixer.updateMode);
            Assert.True(mixer.SetFloat(parameter, initial));
            mixer.Tick(0f, 0f);
            Assert.Equal(initial, mixer.Value(parameter));
            Assert.True(mixer.ClearFloat(parameter));
            mixer.Tick(0.5f, 0.5f);
            Assert.Equal(initial + change * 0.75f, mixer.Value(parameter), 6);
        }

        [Theory]
        [InlineData("6000.0.71f1", -1)]
        [InlineData("6000.0.71f1", 6)]
        [InlineData("6000.0.71f1", 99)]
        [InlineData("6000.3.0f1", 0)]
        public void UnmeasuredSidechainTransitionProfilesFailBeforeChangingTheSnapshot(string release, int transition)
        {
            ProjectInfo.UnityVersion = release;
            var (mixer, _, effect) = Fixture();
            UseEffect(mixer, effect, "Duck Volume", AudioMixerEffectController.DuckParameters);
            mixer.Build();
            var target = new AudioMixerSnapshot { m_Mixer = mixer };
            target.m_Values["Threshold"] = -25f;
            target.m_TransitionTypes["Threshold"] = transition;
            Assert.Throws<NotSupportedException>(() => target.TransitionTo(1f));
            mixer.Tick(1f, 1f);
            Assert.Equal(-10f, mixer.Value("Threshold"));
        }

        [Theory]
        [InlineData(1, -6.5f)]
        [InlineData(2, -5f)]
        [InlineData(3, -12f)]
        [InlineData(4, -20f)]
        [InlineData(5, -4f)]
        public void SnapshotCurvesApplyToScalarParametersAndKeepExposedOwnership(int curve, float expected)
        {
            foreach (string kind in new[] { "Send", "Duck Volume", "Attenuation" })
            {
                var (mixer, group, effect) = Fixture();
                UseEffect(mixer, effect, kind, kind == "Duck Volume" ? AudioMixerEffectController.DuckParameters : Array.Empty<string>());
                string parameter = kind == "Send" ? "send" : kind == "Duck Volume" ? "Threshold" : "volume";
                if (kind == "Send") effect.m_MixLevelGuid = parameter;
                mixer.m_Exposed["Change"] = parameter;
                var start = new AudioMixerSnapshot { m_Mixer = mixer };
                start.m_Values[parameter] = -4f;
                start.TransitionTo(0f); mixer.Tick(0f, 0f);
                var target = new AudioMixerSnapshot { m_Mixer = mixer };
                target.m_Values[parameter] = -20f;
                target.m_TransitionTypes[parameter] = curve;
                mixer.SetFloat("Change", -4f);
                target.TransitionTo(2f);
                mixer.Tick(0.5f, 100f);
                Assert.Equal(-4f, mixer.Value(parameter));
                Assert.True(mixer.ClearFloat("Change"));
                mixer.Tick(0f, 100f);
                Assert.Equal(expected, mixer.Value(parameter));
                Assert.NotNull(group.DspConfigurationJson());
                // No scaled time means no progress, including BrickwallStart at t == 0.
                mixer.ClearFloat("Change"); start.TransitionTo(0f); mixer.Tick(0f, 0f);
                target.TransitionTo(2f); mixer.Tick(0f, 100f);
                Assert.Equal(-4f, mixer.Value(parameter));
                mixer.Tick(2f, 0f);
                Assert.Equal(-20f, mixer.Value(parameter));
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public void WeightedSnapshotApiUsesLinearTimeEvenForOneTargetWithAnOverride(int curve)
        {
            foreach (string kind in new[] { "Send", "Duck Volume", "Attenuation" })
            foreach (bool single in new[] { false, true })
            {
                var (mixer, _, effect) = Fixture();
                UseEffect(mixer, effect, kind, kind == "Duck Volume" ? AudioMixerEffectController.DuckParameters : Array.Empty<string>());
                string parameter = kind == "Send" ? "send" : kind == "Duck Volume" ? "Threshold" : "volume";
                if (kind == "Send") effect.m_MixLevelGuid = parameter;
                var start = new AudioMixerSnapshot { m_Mixer = mixer };
                start.m_Values[parameter] = -4f;
                start.TransitionTo(0f); mixer.Tick(0f, 0f);
                var a = new AudioMixerSnapshot { m_Mixer = mixer };
                var b = new AudioMixerSnapshot { m_Mixer = mixer };
                a.m_Values[parameter] = -20f; b.m_Values[parameter] = -12f;
                a.m_TransitionTypes[parameter] = curve; b.m_TransitionTypes[parameter] = curve;
                mixer.TransitionToSnapshots(single ? new[] { a } : new[] { a, b }, single ? new[] { 1f } : new[] { 1f, 3f }, 2f);
                mixer.Tick(0.5f, 100f);
                Assert.Equal(single ? -8f : -6.5f, mixer.Value(parameter));
            }
        }

        [Theory]
        [InlineData("Ratio", 10f, 0.2f)]
        [InlineData("Ratio", 0.2f, 10f)]
        [InlineData("Attack Time", 10f, 0.01f)]
        public void SidechainTransitionsRetainRoundedParametersAndStayRenderable(string parameter, float from, float to)
        {
            var (mixer, group, effect) = Fixture();
            UseEffect(mixer, effect, "Duck Volume", AudioMixerEffectController.DuckParameters);
            var start = new AudioMixerSnapshot { m_Mixer = mixer };
            start.m_Values[parameter] = from;
            start.TransitionTo(0f);
            mixer.Tick(0f, 0f);
            var target = new AudioMixerSnapshot { m_Mixer = mixer };
            target.m_Values[parameter] = to;
            target.TransitionTo(1f);
            for (int i = 0; i < 4; i++)
            {
                mixer.Tick(0.25f, 0.25f);
                Assert.NotNull(group.DspConfigurationJson());
            }
            Assert.InRange(mixer.Value(parameter), to - 1e-6f, to + 1e-6f);
            if (parameter == "Ratio" && from == 10f)
                Assert.Equal(1045220544, BitConverter.SingleToInt32Bits(mixer.Value(parameter)));
            if (parameter == "Ratio" && to == 0.2f)
            {
                // Explicit values stay strict, including a clear not yet submitted to audio.
                Assert.True(mixer.SetFloat(parameter, mixer.Value(parameter)));
                Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
                Assert.True(mixer.ClearFloat(parameter));
                Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
                mixer.Tick(0f, 0f);
                Assert.NotNull(group.DspConfigurationJson());
                target = new AudioMixerSnapshot { m_Mixer = mixer };
                target.m_Values[parameter] = 0.1999f;
                target.TransitionTo(0f);
                mixer.Tick(0f, 0f);
                Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
            }
        }

        [Fact]
        public void WeightedSnapshotsWithIdenticalSidechainValuesCanChangeOnlyTheirFaders()
        {
            var (mixer, _, effect) = Fixture();
            UseEffect(mixer, effect, "Duck Volume", AudioMixerEffectController.DuckParameters);
            mixer.Build();
            var snapshots = new AudioMixerSnapshot[3];
            for (int i = 0; i < snapshots.Length; i++)
            {
                snapshots[i] = new AudioMixerSnapshot { m_Mixer = mixer };
                snapshots[i].m_Values["volume"] = -3f * i;
            }
            mixer.TransitionToSnapshots(snapshots, new[] { 0.11f, 0.29f, 0.63f }, 0.5f);
            mixer.Tick(0.1f, 0.1f);
            Assert.True(mixer.Value("volume") < 0f);
        }

        [Fact]
        public void SendsTargetADuckWithMeasuredDefaultsAndIgnoreBypass()
        {
            var (mixer, master, duck) = Fixture();
            duck.m_EffectName = "Duck Volume"; duck.m_EffectId = "duck";
            duck.m_ParameterGuids.Clear(); mixer.m_Exposed.Clear();
            foreach (var name in AudioMixerEffectController.DuckParameters) duck.m_ParameterGuids[name] = name;
            var send = new AudioMixerEffectController { m_EffectName = "Send", m_EffectId = "send", m_MixLevelGuid = "level", m_SendTarget = duck };
            var voice = new AudioMixerGroup { m_Mixer = mixer, m_Name = "Voice", m_VolumeGuid = "voice" };
            voice.m_Effects.Add(send);
            master.m_Children.Add(voice);
            mixer.m_Exposed["Release"] = "Release Time";
            mixer.m_Exposed["Send"] = "level";
            // Native's unset Release Time is 0.3 s (the Editor shows 0.1); a new Send is at -80 dB.
            Assert.True(mixer.GetFloat("Release", out float release));
            Assert.Equal(0.3f, release);
            Assert.True(mixer.GetFloat("Send", out float level));
            Assert.Equal(-80f, level);
            using (var payload = JsonDocument.Parse(voice.DspConfigurationJson()))
            {
                var dsp = payload.RootElement.GetProperty("effects")[0];
                Assert.Equal("duck", dsp.GetProperty("sendTarget").GetString());
                Assert.Equal(0f, dsp.GetProperty("sendLevel").GetSingle());
            }
            Assert.NotEqual(0UL, master.m_Handle); // the target's group is registered
            Assert.True(mixer.SetFloat("Send", -6f));
            send.m_Bypass = true; voice.m_BypassEffects = true;
            using (var payload = JsonDocument.Parse(voice.DspConfigurationJson()))
                Assert.Equal(AudioMixer.DspGain(-6f), payload.RootElement.GetProperty("effects")[0].GetProperty("sendLevel").GetSingle());
            duck.m_Bypass = true;
            using (var payload = JsonDocument.Parse(master.DspConfigurationJson()))
            {
                var config = payload.RootElement.GetProperty("effects")[0].GetProperty("duck");
                Assert.Equal(-10f, config.GetProperty("threshold").GetSingle());
                Assert.Equal(0.3f, config.GetProperty("releaseTime").GetSingle());
                Assert.Equal(1f, config.GetProperty("sidechainMix").GetSingle());
            }
            mixer.m_Exposed["Mix"] = "Sidechain Mix";
            Assert.True(mixer.SetFloat("Mix", 1.5f));
            Assert.Throws<NotSupportedException>(() => master.DspConfigurationJson());
            Assert.True(mixer.SetFloat("Mix", 0.5f));
            Assert.True(mixer.SetFloat("Send", 3f));
            Assert.Throws<NotSupportedException>(() => voice.DspConfigurationJson());
            duck.m_EnableWetMix = true;
            Assert.Throws<NotSupportedException>(() => master.DspConfigurationJson());
        }

        [Theory]
        [InlineData(8f, 35f, 10f, 35f)]
        [InlineData(500f, 35f, 200f, 35f)]
        [InlineData(8f, 10f, 10f, 20f)]
        [InlineData(8f, 1500f, 10f, 1000f)]
        public void CompressorTimesClampForDspAndKeepTheirExposedValues(float attack, float release, float expectedAttack, float expectedRelease)
        {
            var (mixer, group, effect) = Fixture();
            UseEffect(mixer, effect, "Compressor", AudioMixerEffectController.CompressorParameters);
            Assert.True(mixer.SetFloat("Attack", attack));
            Assert.True(mixer.SetFloat("Release", release));
            using var payload = JsonDocument.Parse(group.DspConfigurationJson());
            var config = payload.RootElement.GetProperty("effects")[0].GetProperty("compressor");
            Assert.Equal(expectedAttack, config.GetProperty("attack").GetSingle());
            Assert.True(mixer.GetFloat("Attack", out var rawAttack)); Assert.Equal(attack, rawAttack);
            Assert.Equal(expectedRelease, config.GetProperty("release").GetSingle());
            Assert.True(mixer.GetFloat("Release", out var rawRelease)); Assert.Equal(release, rawRelease);
            ProjectInfo.UnityVersion = "6000.3.0f1";
            Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
        }

        [Theory]
        [InlineData(float.NaN)]
        [InlineData(float.PositiveInfinity)]
        public void InvalidCompressorTimesStillFail(float value)
        {
            var (mixer, group, effect) = Fixture();
            UseEffect(mixer, effect, "Compressor", AudioMixerEffectController.CompressorParameters);
            Assert.True(mixer.SetFloat("Attack", value));
            Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
        }

        [Fact]
        public void CompressorParamEqAndSimpleFiltersSendMeasuredDefaults()
        {
            var (mixer, group, compressor) = Fixture();
            compressor.m_EffectName = "Compressor"; compressor.m_EffectId = "comp";
            compressor.m_ParameterGuids.Clear(); mixer.m_Exposed.Clear();
            foreach (var name in AudioMixerEffectController.CompressorParameters) compressor.m_ParameterGuids[name] = name;
            var eq = new AudioMixerEffectController { m_EffectName = "ParamEQ", m_EffectId = "eq" };
            eq.m_ParameterGuids["Frequency gain"] = "eqgain";
            var high = new AudioMixerEffectController { m_EffectName = "Highpass Simple", m_EffectId = "high" };
            high.m_ParameterGuids["Cutoff freq"] = "highcut";
            var low = new AudioMixerEffectController { m_EffectName = "Lowpass Simple", m_EffectId = "low" };
            group.m_Effects.Add(eq); group.m_Effects.Add(high); group.m_Effects.Add(low);
            mixer.m_Exposed["Threshold"] = "Threshold";
            mixer.m_Exposed["HighCut"] = "highcut";
            Assert.True(mixer.GetFloat("Threshold", out float threshold));
            Assert.Equal(0f, threshold);
            Assert.True(mixer.GetFloat("HighCut", out float highCut));
            Assert.Equal(1000f, highCut);
            Assert.True(mixer.SetFloat("Threshold", -20f));
            using (var payload = JsonDocument.Parse(group.DspConfigurationJson()))
            {
                var effects = payload.RootElement.GetProperty("effects");
                var config = effects[0].GetProperty("compressor");
                Assert.Equal(-20f, config.GetProperty("threshold").GetSingle());
                Assert.Equal(50f, config.GetProperty("attack").GetSingle());
                Assert.Equal(50f, config.GetProperty("release").GetSingle());
                Assert.Equal(0f, config.GetProperty("makeupGain").GetSingle());
                var peak = effects[1].GetProperty("eq");
                Assert.Equal(8000f, peak.GetProperty("center").GetSingle());
                Assert.Equal(1f, peak.GetProperty("octaves").GetSingle());
                Assert.Equal(1f, peak.GetProperty("gain").GetSingle());
                Assert.Equal(1000f, effects[2].GetProperty("cutoff").GetSingle());
                Assert.Equal(5000f, effects[3].GetProperty("cutoff").GetSingle());
            }
            // The Compressor clamps its DSP value; the exposed script value stays raw.
            Assert.True(mixer.SetFloat("Threshold", -70f));
            using (var payload = JsonDocument.Parse(group.DspConfigurationJson()))
                Assert.Equal(-60f, payload.RootElement.GetProperty("effects")[0].GetProperty("compressor").GetProperty("threshold").GetSingle());
            compressor.m_Bypass = true;
            using (var payload = JsonDocument.Parse(group.DspConfigurationJson()))
                Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("effects")[0].GetProperty("compressor").ValueKind);
            Assert.True(mixer.SetFloat("HighCut", 23000f));
            Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
            high.m_Bypass = true;
            group.DspConfigurationJson();
            compressor.m_EnableWetMix = true; compressor.m_Bypass = false;
            Assert.True(mixer.SetFloat("Threshold", -10f));
            Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
        }

        [Fact]
        public void DistortionExposedLevelKeepsRawValuesWhileDspClampsAndSlotWetMixes()
        {
            var (mixer, group, effect) = Fixture();
            effect.m_EffectName = "Distortion"; effect.m_ParameterGuids.Clear();
            effect.m_ParameterGuids["Level"] = "level"; mixer.m_Exposed["Level"] = "level";
            Assert.True(mixer.GetFloat("Level", out float initial)); Assert.Equal(0.5f, initial);
            foreach (float value in new[] { -1f, 0f, 0.37f, 1f, 2f })
            {
                Assert.True(mixer.SetFloat("Level", value));
                Assert.True(mixer.GetFloat("Level", out float raw)); Assert.Equal(value, raw);
                using var payload = JsonDocument.Parse(group.DspConfigurationJson());
                Assert.Equal(Mathf.Clamp01(value), payload.RootElement.GetProperty("effects")[0].GetProperty("distortion").GetSingle());
            }
            effect.m_EnableWetMix = true;
            group.DspConfigurationJson();
            effect.m_Bypass = true; group.DspConfigurationJson();
            effect.m_EnableWetMix = false; effect.m_Bypass = false;
            mixer.SetFloat("Level", float.NaN);
            Assert.Contains("finite", Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson()).Message);
        }

        [Fact]
        public void ChorusClampsDspKeepsExposedValuesAndAcceptsStaticSlotWetMixing()
        {
            var (mixer, group, effect) = Fixture();
            effect.m_EffectName = "Chorus"; effect.m_ParameterGuids.Clear();
            for (int i = 0; i < AudioMixerEffectController.ChorusParameters.Length; i++)
            {
                string name = AudioMixerEffectController.ChorusParameters[i];
                effect.m_ParameterGuids[name] = name; mixer.m_Exposed[name] = name;
            }
            Assert.True(mixer.GetFloat("Depth", out float depth)); Assert.Equal(0.03f, depth);
            Assert.True(mixer.SetFloat("Delay", -1f)); Assert.True(mixer.SetFloat("Rate", 200f));
            Assert.True(mixer.SetFloat("Wet mix tap 3", 200f));
            Assert.True(mixer.GetFloat("Delay", out float delay)); Assert.Equal(-1f, delay);
            using var payload = JsonDocument.Parse(group.DspConfigurationJson());
            var chorus = payload.RootElement.GetProperty("effects")[0].GetProperty("chorus");
            Assert.Equal(0f, chorus.GetProperty("delay").GetSingle());
            Assert.Equal(20f, chorus.GetProperty("rate").GetSingle());
            // Tap 3 keeps its exposed value and supplies the clamped surround tap.
            Assert.True(mixer.GetFloat("Wet mix tap 3", out float tap3)); Assert.Equal(200f, tap3);
            Assert.Equal(1f, chorus.GetProperty("wet3").GetSingle());
            effect.m_EnableWetMix = true;
            group.DspConfigurationJson();
            effect.m_Bypass = true; group.DspConfigurationJson();
            effect.m_Bypass = false; effect.m_EnableWetMix = false;
            mixer.SetFloat("Depth", float.NaN);
            Assert.Contains("finite", Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson()).Message);
        }

        [Fact]
        public void FlangeDefaultsRawSettersDspClampsAndStaticWetMixing()
        {
            var (mixer, group, effect) = Fixture();
            effect.m_EffectName = "Flange"; effect.m_ParameterGuids.Clear();
            foreach (string name in AudioMixerEffectController.FlangeParameters)
            {
                effect.m_ParameterGuids[name] = name; mixer.m_Exposed[name] = name;
            }
            foreach (var pair in new[] { ("Drymix", 0.45f), ("Wetmix", 0.55f), ("Depth", 1f), ("Rate", 0.1f) })
            {
                Assert.True(mixer.GetFloat(pair.Item1, out float value)); Assert.Equal(pair.Item2, value);
            }
            Assert.False(mixer.SetFloat("Feedback", 1f)); Assert.False(mixer.SetFloat("Delay", 20f));
            Assert.True(mixer.SetFloat("Depth", -1f)); Assert.True(mixer.SetFloat("Rate", 40f));
            Assert.True(mixer.SetFloat("Drymix", 2f)); Assert.True(mixer.SetFloat("Wetmix", -1f));
            Assert.True(mixer.GetFloat("Depth", out float raw)); Assert.Equal(-1f, raw);
            using var payload = JsonDocument.Parse(group.DspConfigurationJson());
            var flange = payload.RootElement.GetProperty("effects")[0].GetProperty("flange");
            Assert.Equal(0.01f, flange.GetProperty("depth").GetSingle());
            Assert.Equal(20f, flange.GetProperty("rate").GetSingle());
            Assert.Equal(1f, flange.GetProperty("dry").GetSingle());
            Assert.Equal(0f, flange.GetProperty("wet").GetSingle());
            effect.m_EnableWetMix = true;
            group.DspConfigurationJson();
            effect.m_Bypass = true; group.DspConfigurationJson();
            effect.m_Bypass = false; effect.m_EnableWetMix = false;
            mixer.SetFloat("Depth", float.NaN);
            Assert.Contains("finite", Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson()).Message);
            group.m_BypassEffects = true; group.DspConfigurationJson();
        }

        [Fact]
        public void NormalizeDefaultsRawSettersDspClampsAndStaticWetMixing()
        {
            var (mixer, group, effect) = Fixture();
            effect.m_EffectName = "Normalize"; effect.m_ParameterGuids.Clear();
            foreach (string name in AudioMixerEffectController.NormalizeParameters)
            {
                effect.m_ParameterGuids[name] = name; mixer.m_Exposed[name] = name;
            }
            foreach (var pair in new[] { ("Fade in time", 5000f), ("Lowest volume", 0.1f), ("Maximum amp", 20f) })
            {
                Assert.True(mixer.GetFloat(pair.Item1, out float value)); Assert.Equal(pair.Item2, value);
            }
            Assert.False(mixer.SetFloat("Missing", 1f));
            mixer.SetFloat("Fade in time", -1f); mixer.SetFloat("Lowest volume", 2f); mixer.SetFloat("Maximum amp", 200000f);
            Assert.True(mixer.GetFloat("Maximum amp", out float raw)); Assert.Equal(200000f, raw);
            using var payload = JsonDocument.Parse(group.DspConfigurationJson());
            var normalize = payload.RootElement.GetProperty("effects")[0].GetProperty("normalize");
            Assert.Equal(0f, normalize.GetProperty("fade").GetSingle());
            Assert.Equal(1f, normalize.GetProperty("lowest").GetSingle());
            Assert.Equal(100000f, normalize.GetProperty("maximum").GetSingle());
            effect.m_EnableWetMix = true;
            group.DspConfigurationJson();
            effect.m_Bypass = true; group.DspConfigurationJson();
            effect.m_Bypass = false; effect.m_EnableWetMix = false;
            mixer.SetFloat("Fade in time", float.NaN);
            Assert.Contains("finite", Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson()).Message);
            group.m_BypassEffects = true; group.DspConfigurationJson();
        }

        [Fact]
        public void PitchShifterKeepsRawValuesAndRejectsUnmeasuredContexts()
        {
            string release = ProjectInfo.UnityVersion;
            try
            {
                ProjectInfo.UnityVersion = "6000.0.71f1";
                var (mixer, group, effect) = Fixture();
                effect.m_EffectName = "Pitch Shifter"; effect.m_ParameterGuids.Clear();
                foreach (string name in AudioMixerEffectController.PitchShifterParameters)
                { effect.m_ParameterGuids[name] = name; mixer.m_Exposed[name] = name; }
                foreach (var pair in new[] { ("Pitch", 1f), ("FFT size", 1024f), ("Overlap", 4f), ("Max channels", 0f) })
                {
                    Assert.True(mixer.GetFloat(pair.Item1, out float value)); Assert.Equal(pair.Item2, value);
                }
                foreach (float raw in new[] { -1f, 0.5f, 0.75f, 1f, 1.5f, 2f, 3f })
                {
                    Assert.True(mixer.SetFloat("Pitch", raw));
                    Assert.True(mixer.GetFloat("Pitch", out float value)); Assert.Equal(raw, value);
                    using var payload = JsonDocument.Parse(group.DspConfigurationJson());
                    Assert.Equal(Mathf.Clamp(raw, 0.5f, 2f), payload.RootElement.GetProperty("effects")[0].GetProperty("pitchShifter").GetProperty("pitch").GetSingle());
                }
                foreach (var pair in new[] { (255f, 256), (256.5f, 512), (512.5f, 1024), (1024.5f, 2048), (2048.5f, 4096), (4097f, 4096) })
                {
                    mixer.SetFloat("FFT size", pair.Item1);
                    mixer.SetFloat("Overlap", 3.5f);
                    using var payload = JsonDocument.Parse(group.DspConfigurationJson());
                    Assert.Equal(pair.Item2, payload.RootElement.GetProperty("effects")[0].GetProperty("pitchShifter").GetProperty("fft_size").GetInt32());
                    Assert.True(mixer.GetFloat("FFT size", out float raw)); Assert.Equal(pair.Item1, raw);
                }
                // Max channels keeps its raw value; the DSP takes the clamped whole channel count.
                foreach (var pair in new[] { (1f, 1), (1.5f, 1), (2.5f, 2), (16f, 16), (17f, 16), (-1f, 0), (0f, 0) })
                {
                    mixer.SetFloat("Max channels", pair.Item1);
                    Assert.True(mixer.GetFloat("Max channels", out float raw)); Assert.Equal(pair.Item1, raw);
                    using var payload = JsonDocument.Parse(group.DspConfigurationJson());
                    Assert.Equal(pair.Item2, payload.RootElement.GetProperty("effects")[0].GetProperty("pitchShifter").GetProperty("max_channels").GetInt32());
                }
                mixer.SetFloat("Pitch", float.NaN);
                Assert.Contains("finite", Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson()).Message);
                mixer.SetFloat("Pitch", 1f); effect.m_EnableWetMix = true;
                group.DspConfigurationJson();
                effect.m_EnableWetMix = false;
                ProjectInfo.UnityVersion = "6000.3.0f1";
                Assert.Contains("6000.0.71f1", Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson()).Message);
                effect.m_Bypass = true; group.DspConfigurationJson();
            }
            finally { ProjectInfo.UnityVersion = release; }
        }

        [Theory]
        [InlineData("Chorus")]
        [InlineData("Flange")]
        [InlineData("Normalize")]
        [InlineData("Distortion")]
        [InlineData("Pitch Shifter")]
        public void MeasuredEffectsFailOnOtherReleasesUnlessBypassed(string name)
        {
            var (mixer, group, effect) = Fixture();
            var parameters = name == "Chorus" ? AudioMixerEffectController.ChorusParameters
                : name == "Flange" ? AudioMixerEffectController.FlangeParameters
                : name == "Normalize" ? AudioMixerEffectController.NormalizeParameters
                : name == "Pitch Shifter" ? AudioMixerEffectController.PitchShifterParameters
                : new[] { "Level" };
            UseEffect(mixer, effect, name, parameters);
            group.DspConfigurationJson();
            ProjectInfo.UnityVersion = "6000.3.0f1";
            var error = Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
            Assert.Contains("AudioMixer " + name + " is measured only for " + Compat.MeasuredFamilies, error.Message);
            effect.m_Bypass = true; group.DspConfigurationJson();
            effect.m_Bypass = false; group.m_BypassEffects = true; group.DspConfigurationJson();
        }

        [Theory]
        [InlineData("Normalize")]
        [InlineData("Pitch Shifter")]
        public void LayoutLimitedEffectsFailOnUnmeasuredOutputs(string name)
        {
            var (mixer, group, effect) = Fixture();
            UseEffect(mixer, effect, name, name == "Normalize" ? AudioMixerEffectController.NormalizeParameters : AudioMixerEffectController.PitchShifterParameters);
            var measured = AudioSettings.GetConfiguration();
            Assert.Equal(AudioSpeakerMode.Stereo, measured.speakerMode);
            group.DspConfigurationJson();
            bool pitch = name == "Pitch Shifter";
            var mono = measured; mono.speakerMode = AudioSpeakerMode.Mono; mono.dspBufferSize = 512;
            var quad = measured; quad.speakerMode = AudioSpeakerMode.Quad;
            var prologic = measured; prologic.speakerMode = AudioSpeakerMode.Prologic; prologic.dspBufferSize = 4096;
            var rate = measured; rate.sampleRate = 22050;
            var buffer = measured; buffer.dspBufferSize = 384;
            foreach (var config in pitch ? new[] { prologic, rate, buffer } : new[] { mono, prologic, rate, buffer })
            {
                Assert.True(AudioSettings.Reset(config));
                var error = Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
                Assert.Contains(pitch ? "measured only at 48000/44100 Hz with 256/512/1024/2048-frame mono, stereo, quad, 5.0, 5.1 or 7.1 output" : "measured only at 48000/44100 Hz with 1024-frame stereo output", error.Message);
                effect.m_Bypass = true; group.DspConfigurationJson(); effect.m_Bypass = false;
            }
            if (pitch)
                foreach (var mode in new[] { AudioSpeakerMode.Mono, AudioSpeakerMode.Quad, AudioSpeakerMode.Surround, AudioSpeakerMode.Mode5point1, AudioSpeakerMode.Mode7point1 })
                {
                    var layout = measured; layout.speakerMode = mode; layout.dspBufferSize = 512;
                    Assert.True(AudioSettings.Reset(layout));
                    group.DspConfigurationJson();
                }
            foreach (int frames in name == "Pitch Shifter" ? new[] { 256, 512, 1024, 2048 } : new[] { 1024 })
            {
                var supported = measured; supported.dspBufferSize = frames;
                Assert.True(AudioSettings.Reset(supported));
                group.DspConfigurationJson();
            }
            var other = measured; other.sampleRate = 44100;
            Assert.True(AudioSettings.Reset(other));
            group.DspConfigurationJson();
            // A stereo device runs a quad request in stereo, the measured layout; the
            // configuration keeps the request.
            Assert.True(AudioSettings.Reset(quad));
            Assert.Equal(AudioSpeakerMode.Quad, AudioSettings.GetConfiguration().speakerMode);
            Assert.Equal(AudioSpeakerMode.Stereo, AudioBackend.Current.ActiveSpeakerMode);
            group.DspConfigurationJson();
        }

        [Fact]
        public void TheVirtualDeviceIsAStereoDriver()
        {
            var measured = AudioSettings.GetConfiguration();
            Assert.Equal(AudioSpeakerMode.Stereo, AudioSettings.driverCapabilities);
            foreach (var (requested, active) in new[] {
                (AudioSpeakerMode.Mono, AudioSpeakerMode.Mono), (AudioSpeakerMode.Stereo, AudioSpeakerMode.Stereo),
                (AudioSpeakerMode.Mode7point1, AudioSpeakerMode.Stereo), (AudioSpeakerMode.Prologic, AudioSpeakerMode.Prologic) })
            {
                var config = measured; config.speakerMode = requested;
                Assert.True(AudioSettings.Reset(config));
                Assert.Equal(requested, AudioSettings.GetConfiguration().speakerMode);
                Assert.Equal(active, AudioBackend.Current.ActiveSpeakerMode);
            }
            Assert.True(AudioSettings.Reset(measured));
        }

        [Theory]
        [InlineData("6000.0.71f1", 4000f)]
        [InlineData("6000.3.0f1", 5000f)]
        [InlineData("not a release", 5000f)]
        public void ClearFloatGetterReadsTheSnapshotExceptAMeasuredSubmittedOverride(string release, float submittedRead)
        {
            var (mixer, _, _) = Fixture();
            ProjectInfo.UnityVersion = release;
            // Cleared before the audio update submits it: the documented snapshot value everywhere.
            mixer.SetFloat("Cutoff", 4000);
            Assert.True(mixer.ClearFloat("Cutoff"));
            Assert.True(mixer.GetFloat("Cutoff", out float value));
            Assert.Equal(5000f, value);
            // Cleared after submission: only the measured release keeps reading it until the update.
            mixer.SetFloat("Cutoff", 4000);
            mixer.Tick(0, 0);
            Assert.True(mixer.ClearFloat("Cutoff"));
            Assert.True(mixer.GetFloat("Cutoff", out value));
            Assert.Equal(submittedRead, value);
            mixer.Tick(0, 0);
            Assert.True(mixer.GetFloat("Cutoff", out value));
            Assert.Equal(5000f, value);
        }

        [Theory]
        [InlineData("Distortion")]
        [InlineData("Chorus")]
        [InlineData("Flange")]
        [InlineData("Normalize")]
        [InlineData("Pitch Shifter")]
        [InlineData("SFX Reverb")]
        public void MonoWetEffectsUseOnlyTheMeasuredReleaseAndSettings(string kind)
        {
            var (mixer, group, effect) = Fixture();
            var parameters = kind == "Chorus" ? AudioMixerEffectController.ChorusParameters
                : kind == "Flange" ? AudioMixerEffectController.FlangeParameters
                : kind == "Normalize" ? AudioMixerEffectController.NormalizeParameters
                : kind == "Pitch Shifter" ? AudioMixerEffectController.PitchShifterParameters
                : kind == "SFX Reverb" ? AudioMixerEffectController.SfxReverbParameters : new[] { "Level" };
            UseEffect(mixer, effect, kind, parameters);
            effect.m_EnableWetMix = true; effect.m_MixLevelGuid = "wet";
            mixer.m_Exposed["Wet"] = "wet"; mixer.SetFloat("Wet", 6f);
            var original = AudioSettings.GetConfiguration();
            foreach (int rate in new[] { 48000, 44100 })
            {
                var config = original; config.speakerMode = AudioSpeakerMode.Mono; config.sampleRate = rate;
                Assert.True(AudioSettings.Reset(config));
                Assert.Equal(AudioSpeakerMode.Mono, AudioSettings.GetConfiguration().speakerMode);
                group.DspConfigurationJson();
                ProjectInfo.UnityVersion = "6000.3.0f1";
                Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
                ProjectInfo.UnityVersion = "6000.0.71f1";
                config.dspBufferSize = 512;
                Assert.True(AudioSettings.Reset(config));
                Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
            }
            Assert.True(AudioSettings.Reset(original));
        }

        [Theory]
        [InlineData("Distortion")]
        [InlineData("Chorus")]
        [InlineData("Flange")]
        [InlineData("Normalize")]
        [InlineData("Pitch Shifter")]
        [InlineData("SFX Reverb")]
        public void PrologicFallbackUsesOnlyTheMeasuredReleaseAndSettings(string kind)
        {
            var (mixer, group, effect) = Fixture();
            var parameters = kind == "Chorus" ? AudioMixerEffectController.ChorusParameters
                : kind == "Flange" ? AudioMixerEffectController.FlangeParameters
                : kind == "Normalize" ? AudioMixerEffectController.NormalizeParameters
                : kind == "Pitch Shifter" ? AudioMixerEffectController.PitchShifterParameters
                : kind == "SFX Reverb" ? AudioMixerEffectController.SfxReverbParameters : new[] { "Level" };
            UseEffect(mixer, effect, kind, parameters);
            effect.m_EnableWetMix = true; effect.m_MixLevelGuid = "wet";
            mixer.m_Exposed["Wet"] = "wet"; mixer.SetFloat("Wet", 6f);
            var original = AudioSettings.GetConfiguration();
            foreach (int rate in new[] { 48000, 44100 })
            {
                var config = original; config.speakerMode = AudioSpeakerMode.Prologic; config.sampleRate = rate;
                Assert.True(AudioSettings.Reset(config));
                Assert.Equal(AudioSpeakerMode.Prologic, AudioSettings.GetConfiguration().speakerMode);
                group.DspConfigurationJson();
                ProjectInfo.UnityVersion = "6000.3.0f1";
                Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
                ProjectInfo.UnityVersion = "6000.0.71f1";
                config.dspBufferSize = 512;
                Assert.True(AudioSettings.Reset(config));
                Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
            }
            Assert.True(AudioSettings.Reset(original));
        }

        [Theory]
        [InlineData("Distortion")]
        [InlineData("Chorus")]
        [InlineData("Flange")]
        [InlineData("Normalize")]
        [InlineData("Pitch Shifter")]
        [InlineData("SFX Reverb")]
        public void WideOutputSettingsKeepMeasuredRatesBuffersAndLayouts(string kind)
        {
            var (mixer, group, effect) = Fixture();
            var parameters = kind == "Chorus" ? AudioMixerEffectController.ChorusParameters
                : kind == "Flange" ? AudioMixerEffectController.FlangeParameters
                : kind == "Normalize" ? AudioMixerEffectController.NormalizeParameters
                : kind == "Pitch Shifter" ? AudioMixerEffectController.PitchShifterParameters
                : kind == "SFX Reverb" ? AudioMixerEffectController.SfxReverbParameters : new[] { "Level" };
            UseEffect(mixer, effect, kind, parameters);
            effect.m_EnableWetMix = true; effect.m_MixLevelGuid = "wet";
            mixer.m_Exposed["Wet"] = "wet"; mixer.SetFloat("Wet", 6f);
            var original = AudioSettings.GetConfiguration();
            foreach (int rate in new[] { 32000, 44100, 48000, 96000 })
            foreach (int buffer in new[] { 32, 64, 128, 256, 340, 480, 512, 1024, 2048, 4096, 8192 })
            foreach (var mode in new[] { AudioSpeakerMode.Stereo, AudioSpeakerMode.Quad, AudioSpeakerMode.Surround, AudioSpeakerMode.Mode5point1, AudioSpeakerMode.Mode7point1 })
            {
                var config = original; config.sampleRate = rate; config.dspBufferSize = buffer; config.speakerMode = mode;
                Assert.True(AudioSettings.Reset(config));
                if ((rate == 32000 && buffer == 340) || (rate == 48000 && buffer == 256)) Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
                else { group.DspConfigurationJson(); AudioBackend.Current.UpdateGroup(group); }
            }
            foreach (var setting in new[] { (22050, 512), (88200, 256), (48000, 384) })
            {
                var config = original; config.sampleRate = setting.Item1; config.dspBufferSize = setting.Item2;
                Assert.True(AudioSettings.Reset(config));
                Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
            }
            foreach (var mode in new[] { AudioSpeakerMode.Mono, AudioSpeakerMode.Prologic })
            {
                var config = original; config.sampleRate = 96000; config.dspBufferSize = 2048; config.speakerMode = mode;
                Assert.True(AudioSettings.Reset(config));
                Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
            }
            Assert.True(AudioSettings.Reset(original));
        }

        [Fact]
        public void OutputBufferSelectionKeepsSmallRequestsAndAppliesMeasuredBounds()
        {
            // Unity 6000.0.71f1, audiopitch wide/configurations.json.
            var original = AudioSettings.GetConfiguration();
            string release = ProjectInfo.UnityVersion;
            try
            {
                ProjectInfo.UnityVersion = "6000.0.71f1";
                foreach (var pair in new[] { (0, 1024), (1, 1), (31, 31), (32, 32), (97, 97), (340, 340), (16384, 8192) })
                {
                    var config = original; config.dspBufferSize = pair.Item1;
                    Assert.True(AudioSettings.Reset(config));
                    Assert.Equal(pair.Item2, AudioSettings.GetConfiguration().dspBufferSize);
                    AudioSettings.GetDSPBufferSize(out int frames, out _);
                    Assert.Equal(pair.Item2, frames);
                }
                ProjectInfo.UnityVersion = "6000.1.0f1";
                var legacy = original; legacy.dspBufferSize = 16384;
                Assert.True(AudioSettings.Reset(legacy));
                Assert.Equal(16384, AudioSettings.GetConfiguration().dspBufferSize);
            }
            finally
            {
                ProjectInfo.UnityVersion = release;
                Assert.True(AudioSettings.Reset(original));
            }
        }

        [Theory]
        [InlineData("Distortion")]
        [InlineData("Chorus")]
        [InlineData("Flange")]
        [InlineData("Normalize")]
        [InlineData("Pitch Shifter")]
        public void StaticSlotWetUsesTheSameAcceptanceAndDbGainForBothBackends(string kind)
        {
            var (mixer, group, effect) = Fixture();
            effect.m_EffectName = kind;
            effect.m_EnableWetMix = true; effect.m_MixLevelGuid = "slotwet";
            mixer.m_Exposed["Wet"] = "slotwet";
            foreach (Action submit in new Action[] { () => group.DspConfigurationJson(), () => AudioBackend.Current.UpdateGroup(group) })
            {
                foreach (float db in new[] { -80f, -69.9f, -6f, 0f, 6f, 20f, 30f })
                {
                    Assert.True(mixer.SetFloat("Wet", db)); submit();
                    using var payload = JsonDocument.Parse(group.DspConfigurationJson());
                    var slot = payload.RootElement.GetProperty("effects")[0];
                    Assert.Equal(AudioMixer.DspGain(db, 30f), slot.GetProperty("mixLevel").GetSingle());
                    Assert.Equal(db > -70f, slot.GetProperty("mixAudible").GetBoolean());
                    Assert.True(slot.GetProperty("slotWetMeasured").GetBoolean());
                    Assert.True(mixer.GetFloat("Wet", out var raw)); Assert.Equal(db, raw);
                }
                mixer.SetFloat("Wet", 31f);
                Assert.Throws<NotSupportedException>(submit);
                mixer.SetFloat("Wet", -6f);
                ProjectInfo.UnityVersion = "6000.1.0f1";
                Assert.Contains("6000.0.71f1", Assert.Throws<NotSupportedException>(submit).Message);
                ProjectInfo.UnityVersion = "6000.0.71f1";
                var config = AudioSettings.GetConfiguration(); config.dspBufferSize = 384;
                AudioSettings.Reset(config);
                Assert.Contains("1024-frame stereo", Assert.Throws<NotSupportedException>(submit).Message);
                config.dspBufferSize = 1024; AudioSettings.Reset(config);
            }
        }

        [Fact]
        public void ActiveUnsupportedEffectsAndWetMixFailLoudly()
        {
            var (_, group, effect) = Fixture();
            effect.m_EffectName = "Unmeasured Effect";
            Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
            effect.m_Bypass = true;
            group.DspConfigurationJson();
            effect.m_Bypass = false; effect.m_EffectName = "Lowpass"; effect.m_EnableWetMix = true;
            Assert.Throws<NotSupportedException>(() => group.DspConfigurationJson());
        }
    }
}
