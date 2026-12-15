#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Unbound.Editor;
using Unbound.Host;
using Unbound.Runtime;
using Unbound.Runtime.Profiling;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.AI;
using UnityEngine.Audio;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class EditorGuiE017Tests : IDisposable
    {
        const uint MagicOpReq = 0x31514255;       // "UBQ1"
        const uint MagicOpResp = 0x31524255;      // "UBR1"
        const uint MagicCameraPatch = 0x31434255; // "UBC1"

        const int OpEditorCameraSet = 32;
        const int OpPropertySet = 59;
        const int OpNavMeshGet = 140;
        const int OpNavMeshBake = 141;
        const int OpNavMeshClear = 142;
        const int OpNavMeshSetArea = 143;
        const int OpLightingStateGet = 144;
        const int OpLightingSettingsSet = 145;
        const int OpLightingClear = 147;
        const int OpLightExplorerGet = 148;
        const int OpAnimationPreviewSample = 149;
        const int OpAudioMixerStateGet = 150;
        const int OpAudioMixerSet = 151;
        const int OpPhysicsDebugStatsGet = 152;
        const int OpOcclusionStateGet = 153;
        const int OpOcclusionBake = 154;
        const int OpOcclusionClear = 155;

        const byte ValNull = 0;
        const byte ValBool = 1;
        const byte ValI64 = 2;
        const byte ValF64 = 3;
        const byte ValString = 4;
        const byte ValArray = 5;
        const byte ValObject = 6;

        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);
        readonly bool m_PrevPlaying = EditorSession.IsPlaying;
        readonly bool m_PrevShowNavMesh = EditModeView.ShowNavMesh;
        readonly uint m_PrevPhysicsFlags = EditModeView.PhysicsDebugFlags;
        readonly bool m_PrevShowOcclusion = EditModeView.ShowOcclusionVisualization;
        readonly bool m_PrevDetailedTiming = ProfilerCore.DetailedTimingEnabled;
        readonly float m_PrevListenerVolume = AudioListener.volume;
        readonly bool m_PrevListenerPause = AudioListener.pause;
        readonly List<(string Name, NavMeshBuildSettings Settings)> m_PrevNavAgents;
        readonly float m_PrevNavArea3Cost;

        public EditorGuiE017Tests()
        {
            _ = NavMesh.GetSettingsCount();
            m_PrevNavAgents = new List<(string Name, NavMeshBuildSettings Settings)>(NavMeshAreas.Agents);
            m_PrevNavArea3Cost = NavMesh.GetAreaCost(3);
            EditorSession.IsPlaying = false;
            EditModeView.ShowNavMesh = false;
            EditModeView.PhysicsDebugFlags = 0;
            EditModeView.ShowOcclusionVisualization = false;
            EditModeView.BakedOcclusionCells.Clear();
            ProfilerCore.DetailedTimingEnabled = false;
            Undo.ClearAll();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        public void Dispose()
        {
            EditModeView.ShowNavMesh = m_PrevShowNavMesh;
            EditModeView.PhysicsDebugFlags = m_PrevPhysicsFlags;
            EditModeView.ShowOcclusionVisualization = m_PrevShowOcclusion;
            EditModeView.BakedOcclusionCells.Clear();
            ProfilerCore.DetailedTimingEnabled = m_PrevDetailedTiming;
            AudioListener.volume = m_PrevListenerVolume;
            AudioListener.pause = m_PrevListenerPause;
            NavMeshAreas.Agents.Clear();
            NavMeshAreas.Agents.AddRange(m_PrevNavAgents);
            NavMesh.SetAreaCost(3, m_PrevNavArea3Cost);
            if (SceneRegistry.Active != null)
                SceneNavMesh.SetBakedData(SceneRegistry.Active, null);
            NavMesh.RemoveAllNavMeshData();
            NavWorld.RefreshNow();
            EditorSession.IsPlaying = m_PrevPlaying;
            Undo.ClearAll();
            Selection.objects = Array.Empty<Object>();
            EditModeView.DisposeBackingSceneView();
            m_Release.Dispose();
        }

        static byte[] BuildReq(Action<BinaryWriter>? writeBody = null)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                writeBody?.Invoke(w);
            }
            return ms.ToArray();
        }

        static void WriteUtf8(BinaryWriter w, string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            w.Write((uint)b.Length);
            w.Write(b);
        }

        static void WriteObj(BinaryWriter w, params (string Key, object? Value)[] entries)
        {
            w.Write(ValObject);
            w.Write((uint)entries.Length);
            foreach (var (k, v) in entries)
            {
                WriteUtf8(w, k);
                WriteVal(w, v);
            }
        }

        static void WriteVal(BinaryWriter w, object? v)
        {
            switch (v)
            {
                case null:
                    w.Write(ValNull);
                    break;
                case bool b:
                    w.Write(ValBool);
                    w.Write(b ? (byte)1 : (byte)0);
                    break;
                case int i:
                    w.Write(ValI64);
                    w.Write((long)i);
                    break;
                case long l:
                    w.Write(ValI64);
                    w.Write(l);
                    break;
                case float f:
                    w.Write(ValF64);
                    w.Write((double)f);
                    break;
                case double d:
                    w.Write(ValF64);
                    w.Write(d);
                    break;
                case string s:
                    w.Write(ValString);
                    WriteUtf8(w, s);
                    break;
                default:
                    throw new NotSupportedException(v.GetType().Name);
            }
        }

        static object? ReadVal(BinaryReader r)
        {
            byte tag = r.ReadByte();
            switch (tag)
            {
                case ValNull: return null;
                case ValBool: return r.ReadByte() != 0;
                case ValI64: return r.ReadInt64();
                case ValF64: return r.ReadDouble();
                case ValString:
                {
                    int len = (int)r.ReadUInt32();
                    return len <= 0 ? string.Empty : Encoding.UTF8.GetString(r.ReadBytes(len));
                }
                case ValArray:
                {
                    int count = (int)r.ReadUInt32();
                    var list = new List<object?>(count);
                    for (int i = 0; i < count; i++) list.Add(ReadVal(r));
                    return list;
                }
                case ValObject:
                {
                    int count = (int)r.ReadUInt32();
                    var dict = new Dictionary<string, object?>(count, StringComparer.Ordinal);
                    for (int i = 0; i < count; i++)
                    {
                        int klen = (int)r.ReadUInt32();
                        string key = klen <= 0 ? string.Empty : Encoding.UTF8.GetString(r.ReadBytes(klen));
                        dict[key] = ReadVal(r);
                    }
                    return dict;
                }
                default:
                    throw new InvalidDataException($"Unknown BinVal tag {tag}");
            }
        }

        static Dictionary<string, object?> DecodeRespObj(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicOpResp, r.ReadUInt32());
            byte status = r.ReadByte();
            Assert.Equal((byte)0, status);
            byte hasValue = r.ReadByte();
            Assert.Equal((byte)1, hasValue);
            return Assert.IsType<Dictionary<string, object?>>(ReadVal(r));
        }

        [Fact]
        public void CameraPatchBits46Through49ToggleCoreWindowOverlaysAndProfilerGate()
        {
            using var engine = MainThreadCheck.Engine();

            Assert.False(EditModeView.ShowNavMesh);
            Assert.Equal(0u, EditModeView.PhysicsDebugFlags);
            Assert.False(EditModeView.ShowOcclusionVisualization);
            Assert.False(ProfilerCore.DetailedTimingEnabled);

            ulong mask = (1UL << 46) | (1UL << 47) | (1UL << 48) | (1UL << 49);
            var req = BuildReq(w =>
            {
                w.Write(MagicCameraPatch);
                w.Write(mask);
                w.Write((byte)1);       // bit 46: show_navmesh
                w.Write((uint)0x15);    // bit 47: physics_debug_flags
                w.Write((byte)1);       // bit 48: show_occlusion
                w.Write((byte)1);       // bit 49: profiler_detailed_timing
            });
            var resp = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpEditorCameraSet, req);
            Assert.Equal((byte)0, resp[4]);

            Assert.True(EditModeView.ShowNavMesh);
            Assert.Equal(0x15u, EditModeView.PhysicsDebugFlags);
            Assert.True(EditModeView.ShowOcclusionVisualization);
            Assert.True(ProfilerCore.DetailedTimingEnabled);

            // Turning them all back off works cleanly too (zero overhead when windows close).
            var offReq = BuildReq(w =>
            {
                w.Write(MagicCameraPatch);
                w.Write(mask);
                w.Write((byte)0);
                w.Write((uint)0);
                w.Write((byte)0);
                w.Write((byte)0);
            });
            EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpEditorCameraSet, offReq);
            Assert.False(EditModeView.ShowNavMesh);
            Assert.Equal(0u, EditModeView.PhysicsDebugFlags);
            Assert.False(EditModeView.ShowOcclusionVisualization);
            Assert.False(ProfilerCore.DetailedTimingEnabled);
        }

        [Fact]
        public void NativeRuntimeStatsStructMatchesRustAbiSize()
        {
            Assert.Equal(152, Marshal.SizeOf<EditorGuiNativeBridge.NativeRuntimeStats>());
        }

        [Fact]
        public void NavMeshBakeClearAndAreaCostSupportUndoRedo()
        {
            using var engine = MainThreadCheck.Engine();

            var floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
            floor.name = "WalkFloor";
            floor.transform.localScale = new Vector3(2f, 1f, 2f);

            var bakeReq = BuildReq(w => WriteObj(w,
                ("agentRadius", 0.45f),
                ("agentHeight", 1.9f),
                ("agentSlope", 42.0f),
                ("agentClimb", 0.35f),
                ("staticOnly", false),
                ("collectGeometry", "RenderMeshes")));
            var baked = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpNavMeshBake, bakeReq));
            Assert.True((bool)baked["hasData"]!);
            Assert.True((long)baked["sourceCount"]! >= 1);
            Assert.True((long)baked["polygonCount"]! > 0 || (long)baked["triangleCount"]! > 0);
            Assert.InRange((double)baked["agentRadius"]!, 0.44, 0.46);
            Assert.InRange((double)baked["agentHeight"]!, 1.89, 1.91);
            Assert.InRange((double)baked["agentSlope"]!, 41.9, 42.1);
            Assert.InRange((double)baked["agentClimb"]!, 0.34, 0.36);

            // Clear then Undo restores the baked NavMesh.
            var cleared = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpNavMeshClear, BuildReq()));
            Assert.False((bool)cleared["hasData"]!);

            Undo.PerformUndo();
            var afterUndo = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpNavMeshGet, BuildReq()));
            Assert.True((bool)afterUndo["hasData"]!);

            // Area cost edit + Undo.
            var areaReq = BuildReq(w => WriteObj(w, ("index", 3), ("name", "Swamp"), ("cost", 5.5f)));
            DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpNavMeshSetArea, areaReq));
            Assert.Equal(5.5f, NavMesh.GetAreaCost(3), 2);

            Undo.PerformUndo();
            Assert.NotEqual(5.5f, NavMesh.GetAreaCost(3));

            Object.DestroyImmediate(floor);
        }

        [Fact]
        public void LightingSettingsLightExplorerAndAudioMixerMasterRoundTrip()
        {
            using var engine = MainThreadCheck.Engine();

            var lightGo = new GameObject("KeyLight");
            var light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 2.25f;

            var audioGo = new GameObject("MusicPlayer");
            var src = audioGo.AddComponent<AudioSource>();
            src.volume = 0.75f;
            src.loop = true;

            // LightingSettingsSet + Undo
            var setReq = BuildReq(w => WriteObj(w,
                ("bakedGI", false),
                ("realtimeGI", true),
                ("lightmapMaxSize", 512),
                ("maxBounces", 4),
                ("ambientOcclusion", true)));
            var lsState = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpLightingSettingsSet, setReq));
            Assert.False((bool)lsState["bakedGI"]!);
            Assert.True((bool)lsState["realtimeGI"]!);
            Assert.Equal(512L, (long)lsState["lightmapMaxSize"]!);
            Assert.Equal(4L, (long)lsState["maxBounces"]!);
            Assert.True((bool)lsState["ambientOcclusion"]!);

            Undo.PerformUndo();
            var lsAfterUndo = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpLightingStateGet, BuildReq()));
            Assert.NotEqual(512L, (long)lsAfterUndo["lightmapMaxSize"]!);

            // Light Explorer lists our scene light.
            var le = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpLightExplorerGet, BuildReq()));
            var lights = Assert.IsType<List<object?>>(le["lights"]);
            Assert.Contains(lights, item =>
                item is Dictionary<string, object?> row && (string?)row["goName"] == "KeyLight");

            // Audio Mixer Master volume/pause & scene AudioSources.
            var mixReq = BuildReq(w => WriteObj(w, ("op", "master"), ("volumeDb", -6.0f), ("paused", true)));
            var mixState = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpAudioMixerSet, mixReq));
            Assert.True((bool)mixState["masterPaused"]!);
            Assert.InRange((double)mixState["masterVolumeDb"]!, -6.5, -5.5);
            var sources = Assert.IsType<List<object?>>(mixState["sources"]);
            Assert.Contains(sources, item =>
                item is Dictionary<string, object?> row && (string?)row["goName"] == "MusicPlayer");

            // Clear lighting succeeds cleanly.
            var cleared = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpLightingClear, BuildReq()));
            Assert.Equal(0L, (long)cleared["lightmapCount"]!);

            Object.DestroyImmediate(lightGo);
            Object.DestroyImmediate(audioGo);
        }

        [Fact]
        public void PhysicsDebugStatsAndOcclusionBakeClearWithUndoWorkEndToEnd()
        {
            using var engine = MainThreadCheck.Engine();

            var dynGo = new GameObject("DynBox");
            dynGo.AddComponent<Rigidbody>();
            dynGo.AddComponent<BoxCollider>();

            var trigGo = new GameObject("TriggerZone");
            var trig = trigGo.AddComponent<BoxCollider>();
            trig.isTrigger = true;

            var staticWall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            staticWall.name = "OccluderWall";
            staticWall.transform.localScale = new Vector3(10f, 4f, 1f);
            GameObjectUtility.SetStaticEditorFlags(
                staticWall,
                StaticEditorFlags.OccluderStatic | StaticEditorFlags.OccludeeStatic);

            var occAreaGo = new GameObject("MainOccArea");
            occAreaGo.transform.localScale = new Vector3(-1f, 1f, -1f);
            var occArea = occAreaGo.AddComponent<OcclusionArea>();
            occArea.size = new Vector3(12f, 5f, 12f);

            // Physics Debug stats reflect scene bodies/colliders accurately.
            var pStats = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPhysicsDebugStatsGet, BuildReq()));
            Assert.True((long)pStats["rigidbodies3d"]! >= 1);
            Assert.True((long)pStats["dynamicColliders3d"]! >= 1);
            Assert.True((long)pStats["triggers3d"]! >= 1);
            Assert.True((long)pStats["staticColliders3d"]! >= 1);

            // Occlusion State + Bake + Clear + Undo.
            var occBefore = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpOcclusionStateGet, BuildReq()));
            Assert.Equal(1L, (long)occBefore["occluderStaticCount"]!);
            Assert.Equal(1L, (long)occBefore["occludeeStaticCount"]!);
            Assert.Equal(1L, (long)occBefore["occlusionAreaCount"]!);
            Assert.False((bool)occBefore["hasBakedData"]!);

            var occBakeReq = BuildReq(w => WriteObj(w,
                ("smallestOccluder", 4.0f),
                ("smallestHole", 0.25f),
                ("backfaceThreshold", 100.0f)));
            var occBaked = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpOcclusionBake, occBakeReq));
            Assert.True((bool)occBaked["hasBakedData"]!);
            Assert.True((long)occBaked["bakedCellCount"]! > 0);
            Assert.True((long)occBaked["dataSizeKb"]! >= 4);

            var occCleared = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpOcclusionClear, BuildReq()));
            Assert.False((bool)occCleared["hasBakedData"]!);
            Assert.Equal(0L, (long)occCleared["bakedCellCount"]!);

            Undo.PerformUndo();
            var occRestored = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpOcclusionStateGet, BuildReq()));
            Assert.True((bool)occRestored["hasBakedData"]!);
            Assert.True((long)occRestored["bakedCellCount"]! > 0);

            Object.DestroyImmediate(dynGo);
            Object.DestroyImmediate(trigGo);
            Object.DestroyImmediate(staticWall);
            Object.DestroyImmediate(occAreaGo);
        }

        [Fact]
        public void LightModeAndShadowsPropertySetRoundTripWithUndo()
        {
            using var engine = MainThreadCheck.Engine();

            var lightGo = new GameObject("ExplorerLight");
            var light = lightGo.AddComponent<Light>();
            light.lightmapBakeType = LightmapBakeType.Realtime;
            light.shadows = LightShadows.None;

            var le = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpLightExplorerGet, BuildReq()));
            var lights = Assert.IsType<List<object?>>(le["lights"]);
            var row = Assert.IsType<Dictionary<string, object?>>(
                lights.Find(item => item is Dictionary<string, object?> d && (string?)d["goName"] == "ExplorerLight"));
            string compId = Assert.IsType<string>(row["compId"]);

            // Set Light Mode -> Mixed (1)
            var modeReq = BuildReq(w =>
            {
                WriteUtf8(w, compId);
                WriteUtf8(w, "m_Lightmapping");
                WriteVal(w, (int)LightmapBakeType.Mixed);
                w.Write((byte)1);
                WriteUtf8(w, "Change Light Mode");
            });
            var modeResp = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPropertySet, modeReq);
            Assert.Equal((byte)0, modeResp[4]);
            Assert.Equal(LightmapBakeType.Mixed, light.lightmapBakeType);

            // Set Light Shadows -> Soft (2)
            var shdReq = BuildReq(w =>
            {
                WriteUtf8(w, compId);
                WriteUtf8(w, "m_Shadows.m_Type");
                WriteVal(w, (int)LightShadows.Soft);
                w.Write((byte)1);
                WriteUtf8(w, "Change Light Shadows");
            });
            var shdResp = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPropertySet, shdReq);
            Assert.Equal((byte)0, shdResp[4]);
            Assert.Equal(LightShadows.Soft, light.shadows);

            Undo.PerformUndo();
            Assert.Equal(LightShadows.None, light.shadows);
            Undo.PerformUndo();
            Assert.Equal(LightmapBakeType.Realtime, light.lightmapBakeType);

            Object.DestroyImmediate(lightGo);
        }

        [Fact]
        public void AudioMixerGroupOverridesAndActiveSnapshotTransitionRoundTrip()
        {
            using var engine = MainThreadCheck.Engine();

            var mixer = new AudioMixer { name = "E017Mixer" };
            var master = new AudioMixerGroup { name = "Master", m_Mixer = mixer, m_GroupId = "master-id", m_VolumeGuid = "vol-master", m_PitchGuid = "pitch-master" };
            var sfx = new AudioMixerGroup { name = "SFX", m_Mixer = mixer, m_Parent = master, m_GroupId = "sfx-id", m_VolumeGuid = "vol-sfx", m_PitchGuid = "pitch-sfx" };
            master.m_Children.Add(sfx);
            mixer.m_MasterGroup = master;
            mixer.m_Groups.Add(master);
            mixer.m_Groups.Add(sfx);

            var snapDefault = new AudioMixerSnapshot { name = "Default", m_Mixer = mixer };
            snapDefault.m_Values["vol-sfx"] = 0f;
            var snapCombat = new AudioMixerSnapshot { name = "Combat", m_Mixer = mixer };
            snapCombat.m_Values["vol-sfx"] = -4f;
            mixer.m_Snapshots.Add(snapDefault);
            mixer.m_Snapshots.Add(snapCombat);
            mixer.m_StartSnapshot = snapDefault;
            mixer.m_Defaults["vol-master"] = 0f;
            mixer.m_Defaults["pitch-master"] = 1f;
            mixer.m_Defaults["vol-sfx"] = 0f;
            mixer.m_Defaults["pitch-sfx"] = 1f;

            var go = new GameObject("MixerHost");
            var src = go.AddComponent<AudioSource>();
            src.outputAudioMixerGroup = sfx;

            var grpReq = BuildReq(w => WriteObj(w,
                ("op", "group"),
                ("mixerName", "E017Mixer"),
                ("groupName", "SFX"),
                ("volumeDb", -9.5f),
                ("muted", true),
                ("solo", true),
                ("bypassEffects", true)));
            var grpState = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpAudioMixerSet, grpReq));
            var mixers = Assert.IsType<List<object?>>(grpState["mixers"]);
            var mObj = Assert.IsType<Dictionary<string, object?>>(
                mixers.Find(x => x is Dictionary<string, object?> d && (string?)d["name"] == "E017Mixer"));
            var groups = Assert.IsType<List<object?>>(mObj["groups"]);
            var sfxObj = Assert.IsType<Dictionary<string, object?>>(
                groups.Find(x => x is Dictionary<string, object?> d && (string?)d["name"] == "SFX"));
            Assert.InRange((double)sfxObj["volumeDb"]!, -9.6, -9.4);
            Assert.True((bool)sfxObj["muted"]!);
            Assert.True((bool)sfxObj["solo"]!);
            Assert.True((bool)sfxObj["bypassEffects"]!);

            var snapReq = BuildReq(w => WriteObj(w,
                ("op", "snapshot"),
                ("mixerName", "E017Mixer"),
                ("snapshot", "Combat"),
                ("time", 0f)));
            var snapState = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpAudioMixerSet, snapReq));
            var mixersAfter = Assert.IsType<List<object?>>(snapState["mixers"]);
            var mAfter = Assert.IsType<Dictionary<string, object?>>(
                mixersAfter.Find(x => x is Dictionary<string, object?> d && (string?)d["name"] == "E017Mixer"));
            var snapsAfter = Assert.IsType<List<object?>>(mAfter["snapshots"]);
            var combatSnap = Assert.IsType<Dictionary<string, object?>>(
                snapsAfter.Find(x => x is Dictionary<string, object?> d && (string?)d["name"] == "Combat"));
            Assert.True((bool)combatSnap["active"]!);

            Object.DestroyImmediate(go);
            Object.DestroyImmediate(snapCombat);
            Object.DestroyImmediate(snapDefault);
            Object.DestroyImmediate(sfx);
            Object.DestroyImmediate(master);
            Object.DestroyImmediate(mixer);
        }

        [Fact]
        public void AnimationPreviewSampleAndCleanPoseRestore()
        {
            using var engine = MainThreadCheck.Engine();

            string tmpProj = Path.Combine(Path.GetTempPath(), $"unbound-e017-anim-{Guid.NewGuid():N}");
            string assetsDir = Path.Combine(tmpProj, "Assets");
            Directory.CreateDirectory(assetsDir);
            string prevProjectDir = ProjectInfo.ProjectPath;
            try
            {
                ProjectInfo.ProjectPath = tmpProj;
                var clip = new AnimationClip { name = "MoveClip" };
                clip.SetCurve("", typeof(Transform), "localPosition.x", AnimationCurve.Linear(0f, 0f, 1f, 10f));
                AssetDatabase.CreateAsset(clip, "Assets/MoveClip.anim");

                var target = new GameObject("AnimatedActor");
                target.transform.localPosition = new Vector3(1f, 2f, 3f);
                Selection.activeGameObject = target;

                var sampleReq = BuildReq(w => WriteObj(w,
                    ("active", true),
                    ("clipPath", "Assets/MoveClip.anim"),
                    ("time", 0.5f)));
                var sampleResp = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpAnimationPreviewSample, sampleReq));
                Assert.True((bool)sampleResp["active"]!);
                Assert.InRange(target.transform.localPosition.x, 4.9f, 5.1f);

                // Stopping preview cleanly restores the original saved pose.
                var stopReq = BuildReq(w => WriteObj(w, ("active", false)));
                var stopResp = DecodeRespObj(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpAnimationPreviewSample, stopReq));
                Assert.False((bool)stopResp["active"]!);
                Assert.InRange(target.transform.localPosition.x, 0.99f, 1.01f);
                Assert.InRange(target.transform.localPosition.y, 1.99f, 2.01f);
                Assert.InRange(target.transform.localPosition.z, 2.99f, 3.01f);

                Object.DestroyImmediate(target);
            }
            finally
            {
                ProjectInfo.ProjectPath = prevProjectDir;
                try { Directory.Delete(tmpProj, recursive: true); } catch { }
            }
        }
    }
}
