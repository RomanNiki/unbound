using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEditor.Audio;
using UnityEngine;
using UnityEngine.Audio;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Serial")]
    public sealed class AudioSpatializerPluginTests : IDisposable
    {
        readonly VirtualAudioBackend m_Backend;

        public AudioSpatializerPluginTests()
        {
            AudioSystem.ResetForTests();
            m_Backend = new VirtualAudioBackend();
            m_Backend.Project.SpatializerPlugin = "ProbeSpatializer";
            m_Backend.Project.AmbisonicDecoderPlugin = "ProbeAmbisonic";
            m_Backend.RegisterVirtualAudioPlugin("ProbeSpatializer", isSpatializer: true, isAmbisonic: false,
                (0f, 4f, 0.5f), (-1f, 1f, 0.125f));
            m_Backend.RegisterVirtualAudioPlugin("ProbeSpatializerAttn", isSpatializer: true, isAmbisonic: false,
                (0f, 2f, 0.4f), (0f, 2f, 0.8f));
            m_Backend.RegisterVirtualAudioPlugin("ProbeAmbisonic", isSpatializer: false, isAmbisonic: true,
                (0f, 4f, 0.75f), (-2f, 2f, 0.25f));
            m_Backend.RegisterVirtualAudioPlugin("ProbePlainEffect", isSpatializer: false, isAmbisonic: false,
                (0f, 1f, 1f));
            AudioBackend.Use(m_Backend);
        }

        public void Dispose()
        {
            AudioSystem.ResetForTests();
            AudioBackend.Use(null);
        }

        [Fact]
        public void SpatializerSelectionFiltersAndValidatesOnMeasuredRelease()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            int configEvents = 0;
            AudioSettings.AudioConfigurationChangeHandler handler = _ => configEvents++;
            AudioSettings.OnAudioConfigurationChanged += handler;
            try
            {
                var names = AudioSettings.GetSpatializerPluginNames();
                Assert.Equal(new[] { "ProbeSpatializer", "ProbeSpatializerAttn" }, names);
                Assert.Equal("ProbeSpatializer", AudioSettings.GetSpatializerPluginName());

                var exMissing = Assert.Throws<ArgumentException>(() => AudioSettings.SetSpatializerPluginName("Missing"));
                Assert.Equal("Invalid spatializer plugin name", exMissing.Message);
                Assert.Throws<ArgumentException>(() => AudioSettings.SetSpatializerPluginName("ProbeAmbisonic"));
                Assert.Throws<ArgumentException>(() => AudioSettings.SetSpatializerPluginName("ProbePlainEffect"));

                AudioSettings.SetSpatializerPluginName("");
                Assert.Equal("", AudioSettings.GetSpatializerPluginName());
                AudioSettings.SetSpatializerPluginName(null);
                Assert.Equal("", AudioSettings.GetSpatializerPluginName());
                AudioSettings.SetSpatializerPluginName("ProbeSpatializerAttn");
                Assert.Equal("ProbeSpatializerAttn", AudioSettings.GetSpatializerPluginName());
                Assert.Equal(0, configEvents);
            }
            finally
            {
                AudioSettings.OnAudioConfigurationChanged -= handler;
            }
        }

        [Fact]
        public void SpatializerFloatClampsAndPreservesInstanceAcrossPluginSwitchUntilToggle()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var go = new GameObject("SpatTest");
            var src = go.AddComponent<AudioSource>();

            Assert.False(src.GetSpatializerFloat(0, out float v));
            Assert.Equal(0f, v);
            Assert.False(src.SetSpatializerFloat(0, 1.25f));

            src.spatialize = true;
            Assert.True(src.GetSpatializerFloat(0, out v));
            Assert.Equal(0.5f, v);
            Assert.True(src.GetSpatializerFloat(1, out v));
            Assert.Equal(0.125f, v);
            Assert.False(src.GetSpatializerFloat(-1, out _));
            Assert.False(src.GetSpatializerFloat(2, out _));
            Assert.False(src.SetSpatializerFloat(-1, 1f));
            Assert.False(src.SetSpatializerFloat(2, 1f));

            // Clamps to [0, 4] on ProbeSpatializer param 0.
            Assert.True(src.SetSpatializerFloat(0, 10f));
            Assert.True(src.GetSpatializerFloat(0, out v));
            Assert.Equal(4f, v);

            // Switching AudioSettings spatializer keeps existing source DSP until spatialize toggles.
            AudioSettings.SetSpatializerPluginName("ProbeSpatializerAttn");
            Assert.True(src.GetSpatializerFloat(0, out v));
            Assert.Equal(4f, v);

            src.spatialize = false;
            src.spatialize = true;
            Assert.True(src.GetSpatializerFloat(0, out v));
            Assert.Equal(0.4f, v);
            Assert.True(src.GetSpatializerFloat(1, out v));
            Assert.Equal(0.8f, v);

            // Clearing spatializer keeps existing DSP until spatialize toggles.
            AudioSettings.SetSpatializerPluginName("");
            Assert.True(src.GetSpatializerFloat(0, out v));
            Assert.Equal(0.4f, v);

            src.spatialize = false;
            src.spatialize = true;
            Assert.False(src.GetSpatializerFloat(0, out v));
            Assert.Equal(0f, v);
            Assert.False(src.SetSpatializerFloat(0, 1f));

            Object.DestroyImmediate(go);
        }

        [Fact]
        public void AmbisonicDecoderFloatUsesUnsetSentinelAndPersistsValues()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var go = new GameObject("AmbiTest");
            var src = go.AddComponent<AudioSource>();

            // Unset returns false/0 even when ambisonic plugin is loaded.
            Assert.False(src.GetAmbisonicDecoderFloat(0, out float v));
            Assert.Equal(0f, v);
            Assert.False(src.GetAmbisonicDecoderFloat(-1, out _));
            Assert.False(src.GetAmbisonicDecoderFloat(2, out _));

            // Setting works with null clip; cached value is stored as given, while +Infinity/NaN act as unset.
            Assert.True(src.SetAmbisonicDecoderFloat(0, 1.5f));
            Assert.True(src.GetAmbisonicDecoderFloat(0, out v));
            Assert.Equal(1.5f, v);
            Assert.False(src.GetAmbisonicDecoderFloat(1, out v));
            Assert.Equal(0f, v);

            Assert.True(src.SetAmbisonicDecoderFloat(1, -0.5f));
            Assert.True(src.GetAmbisonicDecoderFloat(1, out v));
            Assert.Equal(-0.5f, v);

            Assert.True(src.SetAmbisonicDecoderFloat(0, float.PositiveInfinity));
            Assert.False(src.GetAmbisonicDecoderFloat(0, out v));
            Assert.Equal(0f, v);

            Object.DestroyImmediate(go);
        }

        [Fact]
        public void DestroyedAudioSourceThrowsOnSpatializerAndAmbisonicFloatApis()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var go = new GameObject("DestroyedSpat");
            var src = go.AddComponent<AudioSource>();
            src.spatialize = true;
            Object.DestroyImmediate(go);

            Assert.Throws<MissingReferenceException>(() => src.SetSpatializerFloat(0, 1f));
            Assert.Throws<MissingReferenceException>(() => src.GetSpatializerFloat(0, out _));
            Assert.Throws<MissingReferenceException>(() => src.SetAmbisonicDecoderFloat(0, 1f));
            Assert.Throws<MissingReferenceException>(() => src.GetAmbisonicDecoderFloat(0, out _));
        }

        [Fact]
        public void UnmeasuredReleaseKeepsLoudStubFallbacks()
        {
            using var pin = TestRelease.Pin(TestRelease.Unmeasured);
            Stubs.Forget("AudioSettings.GetSpatializerPluginNames");
            Stubs.Forget("AudioSource.SetSpatializerFloat");
            Stubs.Forget("AudioSource.GetSpatializerFloat");
            Stubs.Forget("AudioSource.SetAmbisonicDecoderFloat");
            Stubs.Forget("AudioSource.GetAmbisonicDecoderFloat");
            var logs = new List<string>();
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = new CaptureHandler(logs);
            try
            {
                var go = new GameObject("UnmeasuredSpat");
                var src = go.AddComponent<AudioSource>();
                src.spatialize = true;

                Assert.Empty(AudioSettings.GetSpatializerPluginNames());
                Assert.Throws<ArgumentException>(() => AudioSettings.SetSpatializerPluginName("ProbeSpatializer"));
                AudioSettings.SetSpatializerPluginName("");

                Assert.False(src.SetSpatializerFloat(0, 1f));
                Assert.False(src.GetSpatializerFloat(0, out float sv));
                Assert.Equal(0f, sv);
                Assert.False(src.SetAmbisonicDecoderFloat(0, 1f));
                Assert.False(src.GetAmbisonicDecoderFloat(0, out float av));
                Assert.Equal(0f, av);

                Assert.Contains(logs, l => l.Contains("AudioSettings.GetSpatializerPluginNames"));
                Assert.Contains(logs, l => l.Contains("AudioSource.SetSpatializerFloat"));
                Assert.Contains(logs, l => l.Contains("AudioSource.SetAmbisonicDecoderFloat"));

                Object.DestroyImmediate(go);
            }
            finally
            {
                Debug.unityLogger.logHandler = previous;
                Stubs.Forget("AudioSettings.GetSpatializerPluginNames");
                Stubs.Forget("AudioSource.SetSpatializerFloat");
                Stubs.Forget("AudioSource.GetSpatializerFloat");
                Stubs.Forget("AudioSource.SetAmbisonicDecoderFloat");
                Stubs.Forget("AudioSource.GetAmbisonicDecoderFloat");
            }
        }

        [Fact]
        public void BundleAudioClipReadAppendsAmbisonicSuffixForImporter()
        {
            const string file = "CAB-ambi-key-test";
            var bundle = new AssetBundle { m_NativeId = 777 };
            var resolver = new LoadedFile { Guid = "bundle:" + file };
            const string plainKey = "bundle:777/clip.resource:64:256:0";
            const string ambiKey = plainKey + AudioClip.AmbisonicKeySuffix;
            m_Backend.Assets[plainKey] = (new AudioClipInfo { Frames = 32, Channels = 2, Frequency = 48000 }, new float[64]);
            m_Backend.Assets[ambiKey] = (new AudioClipInfo { Frames = 16, Channels = 4, Frequency = 48000, Ambisonic = 1 }, new float[64]);

            AudioClip ambiClip = null, plainClip = null;
            BundleFiles.Register(bundle, file);
            try
            {
                ambiClip = (AudioClip)Activator.CreateInstance(typeof(AudioClip), nonPublic: true);
                Assert.True(AssetAdapters.TryRead(ambiClip, TestYaml.DocumentBody(@"
AudioClip:
  m_LoadType: 0
  m_Channels: 4
  m_Frequency: 48000
  m_Length: 0.01
  m_PreloadAudioData: 1
  m_LoadInBackground: 0
  m_Ambisonic: 1
  m_CompressionFormat: 0
  m_SubsoundIndex: 0
  m_Resource:
    m_Source: archive:/CAB-ambi-key-test/clip.resource
    m_Offset: 64
    m_Size: 256
"), resolver));
                Assert.True(ambiClip.ambisonic);
                Assert.Equal(AudioDataLoadState.Loaded, ambiClip.loadState);
                Assert.Equal(16, ambiClip.samples);

                plainClip = (AudioClip)Activator.CreateInstance(typeof(AudioClip), nonPublic: true);
                Assert.True(AssetAdapters.TryRead(plainClip, TestYaml.DocumentBody(@"
AudioClip:
  m_LoadType: 0
  m_Channels: 2
  m_Frequency: 48000
  m_Length: 0.01
  m_PreloadAudioData: 1
  m_LoadInBackground: 0
  m_Ambisonic: 0
  m_CompressionFormat: 0
  m_SubsoundIndex: 0
  m_Resource:
    m_Source: archive:/CAB-ambi-key-test/clip.resource
    m_Offset: 64
    m_Size: 256
"), resolver));
                Assert.False(plainClip.ambisonic);
                Assert.Equal(AudioDataLoadState.Loaded, plainClip.loadState);
                Assert.Equal(32, plainClip.samples);
            }
            finally
            {
                if (ambiClip != null) Object.DestroyImmediate(ambiClip);
                if (plainClip != null) Object.DestroyImmediate(plainClip);
                BundleFiles.Unregister(file, false);
            }
        }

        [Fact]
        public void NativeMixerEffectDefinitionsAndGetFloatBufferMatchMeasuredProfile()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            m_Backend.RegisterVirtualMixerPlugin(
                "ProbeGain",
                isSidechainTarget: false,
                new[]
                {
                    new NativeAudioParamDef { Name = "Gain", Description = "Linear gain", Units = "", DisplayScale = 1f, DisplayExponent = 1f, MinRange = 0f, MaxRange = 4f, DefaultValue = 0.5f },
                    new NativeAudioParamDef { Name = "Bias", Description = "DC bias", Units = "", DisplayScale = 1f, DisplayExponent = 1f, MinRange = -1f, MaxRange = 1f, DefaultValue = 0f },
                },
                (name, data) =>
                {
                    if (name == "Peak") { if (data.Length > 0) data[0] = 0.6f; if (data.Length > 1) data[1] = 0.75f; return false; }
                    if (name == "NonZero") { if (data.Length > 0) data[0] = 1.25f; return true; }
                    return true;
                });
            m_Backend.RegisterVirtualMixerPlugin("ProbeSidechain", isSidechainTarget: true, Array.Empty<NativeAudioParamDef>());
            m_Backend.RegisterVirtualMixerPlugin("ProbeNoBuf", isSidechainTarget: false, Array.Empty<NativeAudioParamDef>());

            var names = MixerEffectDefinitions.GetAudioEffectNames();
            Assert.Contains("ProbeGain", names);
            Assert.Contains("ProbeSidechain", names);
            Assert.Contains("ProbeNoBuf", names);
            Assert.DoesNotContain("ProbeSpatializer", names);
            Assert.DoesNotContain("ProbeAmbisonic", names);

            var desc = MixerEffectDefinitions.GetAudioEffectParameterDesc("ProbeGain");
            Assert.NotNull(desc);
            Assert.Equal(2, desc.Length);
            Assert.Equal("Gain", desc[0].name);
            Assert.Equal(0.5f, desc[0].defaultValue);
            Assert.Equal(4f, desc[0].maxRange);
            Assert.Null(MixerEffectDefinitions.GetAudioEffectParameterDesc("DoesNotExist"));

            var gainFx = new AudioMixerEffectController("ProbeGain") { m_EffectId = "fx-gain", m_EnableWetMix = true, m_MixLevelGuid = "wet" };
            gainFx.m_ParameterGuids["Gain"] = "p-gain";
            gainFx.m_ParameterGuids["Bias"] = "p-bias";
            var scFx = new AudioMixerEffectController("ProbeSidechain") { m_EffectId = "fx-sc" };
            var noBufFx = new AudioMixerEffectController("ProbeNoBuf") { m_EffectId = "fx-nobuf" };
            var duckFx = new AudioMixerEffectController("Duck Volume") { m_EffectId = "fx-duck" };

            Assert.False(MixerEffectDefinitions.EffectCanBeSidechainTarget(gainFx));
            Assert.True(MixerEffectDefinitions.EffectCanBeSidechainTarget(scFx));
            Assert.True(MixerEffectDefinitions.EffectCanBeSidechainTarget(duckFx));
            Assert.False(MixerEffectDefinitions.EffectCanBeSidechainTarget(null));

            var mixer = new AudioMixerController();
            var master = new AudioMixerGroupController(mixer) { m_Name = "Master" };
            var sendFx = new AudioMixerEffectController("Send") { m_EffectId = "fx-send", m_SendTarget = scFx, m_MixLevelGuid = "send-lvl" };
            master.m_Effects.Add(gainFx.Data);
            master.m_Effects.Add(sendFx.Data);
            master.m_Effects.Add(scFx.Data);
            master.m_Effects.Add(noBufFx.Data);
            mixer.m_MasterGroup = master;
            mixer.m_Exposed["Gain"] = "p-gain";
            mixer.Build();

            // Unset native parameter picks up native ParamDef default (0.5f); SetFloat preserves raw value.
            Assert.True(mixer.GetFloat("Gain", out float g0));
            Assert.Equal(0.5f, g0);
            Assert.True(mixer.SetFloat("Gain", 10f));
            Assert.True(mixer.GetFloat("Gain", out float gRaw));
            Assert.Equal(10f, gRaw);

            // DspConfiguration succeeds with native plugin, wet mix, and Send -> IS_SIDECHAIN_TARGET.
            _ = master.Handle;
            Assert.NotNull(master.DspConfigurationJson());

            // AudioMixerEffectController.GetFloatBuffer mirrors Unity 6000.0.71f1 return semantics.
            Assert.False(gainFx.GetFloatBuffer(mixer, "Peak", out float[] peak, 2));
            Assert.Equal(new[] { 0.6f, 0.75f }, peak);
            Assert.True(gainFx.GetFloatBuffer(mixer, "NonZero", out float[] nz, 2));
            Assert.Equal(1.25f, nz[0]);
            Assert.False(noBufFx.GetFloatBuffer(mixer, "Peak", out float[] nb, 2));
            Assert.Equal(new[] { 0f, 0f }, nb);

            // AudioMixerEffectPlugin.GetFloatBuffer always returns true on measured releases,
            // and SetFloatParameter cancels a pending ClearFloat from the same frame.
            var plugin = new AudioMixerEffectPlugin { m_Controller = mixer, m_Effect = gainFx, m_ParamDefs = desc };
            Assert.True(plugin.GetFloatBuffer("Peak", out float[] pPeak, 2));
            Assert.Equal(new[] { 0.6f, 0.75f }, pPeak);
            Assert.True(plugin.GetFloatBuffer("NonZero", out float[] pNz, 2));
            Assert.Equal(1.25f, pNz[0]);

            Assert.True(mixer.ClearFloat("Gain"));
            Assert.True(plugin.SetFloatParameter("Gain", 2.25f));
            mixer.Tick(0.016f, 0.016f);
            Assert.True(mixer.GetFloat("Gain", out float afterTick));
            Assert.Equal(2.25f, afterTick);
        }

        [Fact]
        public void NativeMixerEffectsAndDefinitionsFailLoudlyOnUnmeasuredRelease()
        {
            using var pin = TestRelease.Pin(TestRelease.Unmeasured);
            Stubs.Forget("UnityEditor.Audio.AudioMixerEffectPlugin.GetFloatBuffer");
            Stubs.Forget("UnityEditor.Audio.AudioMixerEffectController.GetFloatBuffer");
            Stubs.Forget("UnityEditor.Audio.MixerEffectDefinitions.GetAudioEffectNames");
            Stubs.Forget("UnityEditor.Audio.MixerEffectDefinitions.GetAudioEffectParameterDesc");
            Stubs.Forget("UnityEditor.Audio.MixerEffectDefinitions.EffectCanBeSidechainTarget");
            var logs = new List<string>();
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = new CaptureHandler(logs);
            try
            {
                m_Backend.RegisterVirtualMixerPlugin("ProbeGainUnmeasured", isSidechainTarget: false, Array.Empty<NativeAudioParamDef>());
                m_Backend.RegisterVirtualMixerPlugin("ProbeScUnmeasured", isSidechainTarget: true, Array.Empty<NativeAudioParamDef>());
                var mixer = new AudioMixerController();
                var master = new AudioMixerGroupController(mixer) { m_Name = "Master" };
                var fx = new AudioMixerEffectController("ProbeGainUnmeasured") { m_EffectId = "fx-unm" };
                master.m_Effects.Add(fx.Data);
                mixer.m_MasterGroup = master;
                mixer.Build();

                Assert.Throws<NotSupportedException>(() => master.DspConfigurationJson());
                Assert.Empty(MixerEffectDefinitions.GetAudioEffectNames());
                Assert.Null(MixerEffectDefinitions.GetAudioEffectParameterDesc("ProbeGainUnmeasured"));
                Assert.False(MixerEffectDefinitions.EffectCanBeSidechainTarget(fx));
                Assert.False(fx.GetFloatBuffer(mixer, "Peak", out float[] buf, 4));
                Assert.Equal(4, buf.Length);

                // AudioMixerEffectPlugin.GetFloatBuffer must emit Stubs.NotImplemented and return false
                // both with m_Effect == null and m_Effect != null.
                var pluginNull = new AudioMixerEffectPlugin { m_Controller = mixer, m_Effect = null };
                Assert.False(pluginNull.GetFloatBuffer("Peak", out float[] pNullBuf, 3));
                Assert.Equal(3, pNullBuf.Length);
                var pluginFx = new AudioMixerEffectPlugin { m_Controller = mixer, m_Effect = fx };
                Assert.False(pluginFx.GetFloatBuffer("Peak", out float[] pFxBuf, 3));
                Assert.Equal(3, pFxBuf.Length);

                Assert.Contains(logs, l => l.Contains("AudioMixerEffectPlugin.GetFloatBuffer"));
                Assert.Contains(logs, l => l.Contains("AudioMixerEffectController.GetFloatBuffer"));
                Assert.Contains(logs, l => l.Contains("MixerEffectDefinitions.GetAudioEffectNames"));

                // Send targeting a native IS_SIDECHAIN_TARGET effect on an unmeasured release fails loudly.
                var scGroup = new AudioMixerGroupController(mixer) { m_Name = "ScTarget" };
                var scFx = new AudioMixerEffectController("ProbeScUnmeasured") { m_EffectId = "fx-sc-unm", m_Bypass = true };
                scGroup.m_Effects.Add(scFx.Data);
                var sendGroup = new AudioMixerGroupController(mixer) { m_Name = "Sender" };
                var sendFx = new AudioMixerEffectController("Send") { m_EffectId = "fx-send-unm", m_SendTarget = scFx };
                sendGroup.m_Effects.Add(sendFx.Data);
                master.m_Children.Add(scGroup);
                master.m_Children.Add(sendGroup);
                mixer.Build();
                Assert.Throws<NotSupportedException>(() => sendGroup.DspConfigurationJson());
            }
            finally
            {
                Debug.unityLogger.logHandler = previous;
                Stubs.Forget("UnityEditor.Audio.AudioMixerEffectPlugin.GetFloatBuffer");
                Stubs.Forget("UnityEditor.Audio.AudioMixerEffectController.GetFloatBuffer");
                Stubs.Forget("UnityEditor.Audio.MixerEffectDefinitions.GetAudioEffectNames");
                Stubs.Forget("UnityEditor.Audio.MixerEffectDefinitions.GetAudioEffectParameterDesc");
                Stubs.Forget("UnityEditor.Audio.MixerEffectDefinitions.EffectCanBeSidechainTarget");
            }
        }

        [Fact]
        public void AudioMixerGroupControllerToStringAndDisplayStringReturnGroupName()
        {
            var logs = new List<string>();
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = new CaptureHandler(logs);
            try
            {
                var mixer = new AudioMixerController();
                var group = new AudioMixerGroupController(mixer) { name = "SFX_Bus" };
                Assert.Equal("SFX_Bus", group.ToString());
                Assert.Equal("SFX_Bus", group.GetDisplayString());

                group.name = "Music";
                Assert.Equal("Music", group.ToString());
                Assert.Equal("Music", group.GetDisplayString());

                // Control: default empty name returns "" without logging a stub warning.
                var unnamed = new AudioMixerGroupController(mixer);
                Assert.Equal("", unnamed.ToString());
                Assert.Equal("", unnamed.GetDisplayString());
                Assert.Empty(logs);
            }
            finally
            {
                Debug.unityLogger.logHandler = previous;
            }
        }

        sealed class CaptureHandler : ILogHandler
        {
            readonly List<string> m_Logs;
            internal CaptureHandler(List<string> logs) => m_Logs = logs;
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                m_Logs.Add(args is { Length: > 0 } ? string.Format(format, args) : format);
            public void LogException(Exception exception, Object context) => m_Logs.Add(exception.ToString());
        }
    }
}
