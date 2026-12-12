using System;
using System.Collections.Generic;
using System.Reflection;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace Unbound.Tests
{
    /// <summary>
    /// Verifies that loading or reloading a serialized <see cref="ScriptableObject"/> asset runs
    /// <c>OnValidate</c> before <c>Awake</c> and <c>OnEnable</c> (matches the Unity 6000.0.71f1
    /// Editor, tests/projects/scriptableloadorder), so <c>[NonSerialized]</c> runtime caches
    /// initialized in <c>OnEnable</c> from serialized entries rebuilt by <c>OnValidate</c> survive
    /// the load intact.
    /// </summary>
    [Collection("EditorState")]
    public sealed class ScriptableObjectLoadOrderTests
    {
        const string k_RegistryScriptGuid = "7a1d2e3f4b5c6d7e8f9a0b1c2d3e4f50";

        [Serializable]
        public sealed class CachedEntry
        {
            public string key;
            [NonSerialized] public string cachedValue;
        }

        public sealed class ValidatedRegistryAsset : ScriptableObject
        {
            public List<string> sourceKeys = new List<string>();
            public List<CachedEntry> entries = new List<CachedEntry>();
            [NonSerialized] public readonly List<string> Events = new List<string>();
            [NonSerialized] public List<string> SharedLog;
            [NonSerialized] public bool markDirtyInCallbacks;

            void Record(string stage)
            {
                var entry = $"{name}:{stage}";
                Events.Add(entry);
                SharedLog?.Add(entry);
            }

            void OnValidate()
            {
                Record("OnValidate");
                // Rebuild serialized entries with fresh instances (clearing any [NonSerialized] fields).
                entries.Clear();
                foreach (var k in sourceKeys)
                    entries.Add(new CachedEntry { key = k });
                if (markDirtyInCallbacks) EditorUtility.SetDirty(this);
            }

            void Awake()
            {
                Record("Awake");
                if (markDirtyInCallbacks) EditorUtility.SetDirty(this);
            }

            void OnEnable()
            {
                Record("OnEnable");
                foreach (var entry in entries)
                {
                    if (entry != null && !string.IsNullOrEmpty(entry.key))
                        entry.cachedValue = "resolved:" + entry.key;
                }
                if (markDirtyInCallbacks) EditorUtility.SetDirty(this);
            }
        }

        sealed class ActionDispose : IDisposable
        {
            readonly Action m_Action;
            internal ActionDispose(Action action) => m_Action = action;
            public void Dispose() => m_Action();
        }

        static IDisposable RegisterScript(string guid, Type type)
        {
            var field = typeof(GameDomain).GetField("s_ScriptsByGuid", BindingFlags.Static | BindingFlags.NonPublic);
            var map = (Dictionary<string, Type>)field.GetValue(null);
            map[guid] = type;
            return new ActionDispose(() => map.Remove(guid));
        }

        static string SingleAssetYaml(string name, params string[] keys)
        {
            var lines = new List<string>
            {
                "%YAML 1.1",
                "%TAG !u! tag:unity3d.com,2011:",
                "--- !u!114 &11400000",
                "MonoBehaviour:",
                "  m_ObjectHideFlags: 0",
                "  m_GameObject: {fileID: 0}",
                "  m_Enabled: 1",
                $"  m_Script: {{fileID: 11500000, guid: {k_RegistryScriptGuid}, type: 3}}",
                $"  m_Name: {name}",
                "  sourceKeys:"
            };
            foreach (var k in keys) lines.Add($"  - {k}");
            lines.Add("  entries: []");
            return string.Join("\n", lines) + "\n";
        }

        [Fact]
        public void YamlAssetLoadRunsOnValidateBeforeAwakeAndOnEnable()
        {
            using var _ = RegisterScript(k_RegistryScriptGuid, typeof(ValidatedRegistryAsset));
            var guid = Guid.NewGuid().ToString("N");
            var yaml = SingleAssetYaml("Registry", "Alpha", "Beta");
            var file = ObjectGraphBuilder.Build(
                UnityYaml.Parse(yaml),
                "Assets/Registry.asset",
                guid,
                ObjectGraphBuilder.Kind.Asset,
                null,
                deferScriptableCallbacks: true);
            file.Guid = guid;
            var asset = Assert.IsType<ValidatedRegistryAsset>(file.Objects[11400000]);
            asset.markDirtyInCallbacks = true;
            try
            {
                // Deferred build must not have invoked Awake/OnEnable before OnValidate.
                Assert.Empty(asset.Events);

                AssetDatabaseRuntime.RunPostLoadCallbacks(file, "yaml", runDeferredScriptableCallbacks: true);

                Assert.Equal(
                    new[] { "Registry:OnValidate", "Registry:Awake", "Registry:OnEnable" },
                    asset.Events);
                Assert.Equal(2, asset.entries.Count);
                Assert.Equal("resolved:Alpha", asset.entries[0].cachedValue);
                Assert.Equal("resolved:Beta", asset.entries[1].cachedValue);
                Assert.False(EditorUtility.IsDirty(asset));
            }
            finally
            {
                EditorUtility.ClearDirty(asset);
                Object.DestroyImmediate(asset);
            }
        }

        [Fact]
        public void MultiObjectYamlFileValidatesAndEnablesEachScriptableObjectInOrder()
        {
            using var _ = RegisterScript(k_RegistryScriptGuid, typeof(ValidatedRegistryAsset));
            var guid = Guid.NewGuid().ToString("N");
            var yaml = $@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!114 &11400000
MonoBehaviour:
  m_ObjectHideFlags: 0
  m_GameObject: {{fileID: 0}}
  m_Enabled: 1
  m_Script: {{fileID: 11500000, guid: {k_RegistryScriptGuid}, type: 3}}
  m_Name: First
  sourceKeys:
  - One
  entries: []
--- !u!114 &11400001
MonoBehaviour:
  m_ObjectHideFlags: 0
  m_GameObject: {{fileID: 0}}
  m_Enabled: 1
  m_Script: {{fileID: 11500000, guid: {k_RegistryScriptGuid}, type: 3}}
  m_Name: Second
  sourceKeys:
  - Two
  entries: []
";
            var file = ObjectGraphBuilder.Build(
                UnityYaml.Parse(yaml),
                "Assets/Pair.asset",
                guid,
                ObjectGraphBuilder.Kind.Asset,
                null,
                deferScriptableCallbacks: true);
            file.Guid = guid;
            var first = Assert.IsType<ValidatedRegistryAsset>(file.Objects[11400000]);
            var second = Assert.IsType<ValidatedRegistryAsset>(file.Objects[11400001]);
            var shared = new List<string>();
            first.SharedLog = shared;
            second.SharedLog = shared;
            try
            {
                AssetDatabaseRuntime.RunPostLoadCallbacks(file, "yaml", runDeferredScriptableCallbacks: true);

                Assert.Equal(
                    new[]
                    {
                        "First:OnValidate",
                        "First:Awake",
                        "First:OnEnable",
                        "Second:OnValidate",
                        "Second:Awake",
                        "Second:OnEnable",
                    },
                    shared);
                Assert.Equal("resolved:One", first.entries[0].cachedValue);
                Assert.Equal("resolved:Two", second.entries[0].cachedValue);
            }
            finally
            {
                Object.DestroyImmediate(first);
                Object.DestroyImmediate(second);
            }
        }

        [Fact]
        public void ReloadUnloadedScriptableObjectRunsOnValidateBeforeAwakeAndOnEnable()
        {
            using var _ = RegisterScript(k_RegistryScriptGuid, typeof(ValidatedRegistryAsset));
            var guid = Guid.NewGuid().ToString("N");
            var yaml = SingleAssetYaml("Reloaded", "Gamma");
            var file = new LoadedFile
            {
                Guid = guid,
                Path = "Assets/Reloaded.asset",
                MainFileId = 11400000,
                UnloadedObjects = new Dictionary<long, Type> { [11400000] = typeof(ValidatedRegistryAsset) }
            };
            var previousLoader = AssetDatabaseRuntime.ReloadDocuments;
            AssetDatabaseRuntime.ReloadDocuments = g => g == guid ? UnityYaml.Parse(yaml) : previousLoader(g);
            ValidatedRegistryAsset reloaded = null;
            try
            {
                reloaded = Assert.IsType<ValidatedRegistryAsset>(
                    AssetDatabaseRuntime.ReloadUnloadedObject(file, 11400000));
                Assert.Equal(
                    new[] { "Reloaded:OnValidate", "Reloaded:Awake", "Reloaded:OnEnable" },
                    reloaded.Events);
                Assert.Single(reloaded.entries);
                Assert.Equal("resolved:Gamma", reloaded.entries[0].cachedValue);
            }
            finally
            {
                AssetDatabaseRuntime.ReloadDocuments = previousLoader;
                AssetDatabaseRuntime.Invalidate(guid, invalidateArtifactCache: false);
                if (reloaded != null) Object.DestroyImmediate(reloaded);
            }
        }

        [Fact]
        public void CreateInstanceControlRunsAwakeAndOnEnableWithoutOnValidate()
        {
            var asset = ScriptableObject.CreateInstance<ValidatedRegistryAsset>();
            try
            {
                Assert.Equal(new[] { ":Awake", ":OnEnable" }, asset.Events);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Fact]
        public void SuppressedLoadCallbacksSkipDeferredScriptableObjectCallbacks()
        {
            using var _ = RegisterScript(k_RegistryScriptGuid, typeof(ValidatedRegistryAsset));
            var guid = Guid.NewGuid().ToString("N");
            var yaml = SingleAssetYaml("Suppressed", "Delta");
            var file = ObjectGraphBuilder.Build(
                UnityYaml.Parse(yaml),
                "Assets/Suppressed.asset",
                guid,
                ObjectGraphBuilder.Kind.Asset,
                null,
                deferScriptableCallbacks: true);
            file.Guid = guid;
            var asset = Assert.IsType<ValidatedRegistryAsset>(file.Objects[11400000]);
            try
            {
                using (AssetDatabaseRuntime.SuppressLoadCallbacksScope(guid))
                    AssetDatabaseRuntime.RunPostLoadCallbacks(file, "yaml", runDeferredScriptableCallbacks: true);

                Assert.Empty(asset.Events);
                Assert.Empty(asset.entries);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }
    }
}
