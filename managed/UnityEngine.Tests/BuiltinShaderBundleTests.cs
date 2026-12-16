using System;
using System.Collections.Generic;
using System.Reflection;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.Build.Content;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Engine")]
    public class BuiltinShaderBundleTests
    {
        static readonly BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        static readonly Dictionary<string, Shader> s_BuiltinCache =
            (Dictionary<string, Shader>)typeof(BuiltinShaders).GetField("s_Shaders", PrivateStatic).GetValue(null);
        static readonly Dictionary<string, Shader> s_PublicCache =
            (Dictionary<string, Shader>)typeof(Shader).GetField("s_ByName", PrivateStatic).GetValue(null);

        [Fact]
        public void ContentBuildInterfaceGetTypeForObjectUsesBuiltinClassTables()
        {
            var savedExtra = new Dictionary<long, int>(BuiltinObjects.ExtraClasses);
            var savedDefault = new Dictionary<long, int>(BuiltinObjects.DefaultClasses);
            var savedExtraNames = new Dictionary<long, string>(BuiltinShaders.ExtraNames);
            var savedDefaultNames = new Dictionary<long, string>(BuiltinShaders.DefaultNames);
            var savedExtraPaths = new Dictionary<(string, int), long>(BuiltinResources.ExtraPaths);
            var savedDefaultPaths = new Dictionary<(string, int), long>(BuiltinResources.DefaultPaths);
            try
            {
                BuiltinObjects.ExtraClasses[46] = 48;    // Standard (Shader)
                BuiltinObjects.ExtraClasses[10752] = 48; // Unlit/Transparent Cutout (Shader)
                BuiltinObjects.ExtraClasses[10753] = 48; // Sprites/Default (Shader)
                BuiltinObjects.ExtraClasses[10770] = 48; // UI/Default (Shader)
                BuiltinObjects.ExtraClasses[10754] = 21; // Sprites-Default (Material)
                BuiltinObjects.DefaultClasses[10202] = 43; // Cube (Mesh)

                var extraGuid = new GUID("0000000000000000f000000000000000");
                var defaultGuid = new GUID("0000000000000000e000000000000000");

                ObjectIdentifier Id(GUID g, long localId) => new ObjectIdentifier
                {
                    m_GUID = g,
                    m_LocalIdentifierInFile = localId,
                    m_FileType = FileType.NonAssetType,
                };

                Assert.Equal(typeof(Shader), ContentBuildInterface.GetTypeForObject(Id(extraGuid, 46)));
                Assert.Equal(typeof(Shader), ContentBuildInterface.GetTypeForObject(Id(extraGuid, 10752)));
                Assert.Equal(typeof(Shader), ContentBuildInterface.GetTypeForObject(Id(extraGuid, 10753)));
                Assert.Equal(typeof(Shader), ContentBuildInterface.GetTypeForObject(Id(extraGuid, 10770)));
                Assert.Equal(typeof(Material), ContentBuildInterface.GetTypeForObject(Id(extraGuid, 10754)));
                Assert.Equal(typeof(Mesh), ContentBuildInterface.GetTypeForObject(Id(defaultGuid, 10202)));

                // Verify build-pipeline session builtin resource seeding populates ExtraClasses cleanly.
                BuiltinObjects.ExtraClasses.Clear();
                Unbound.Host.Game.ApplyBuiltinResources(new Dictionary<string, Dictionary<string, Unbound.Host.BuiltinConfig>>
                {
                    ["extra"] = new Dictionary<string, Unbound.Host.BuiltinConfig>
                    {
                        ["10752"] = new Unbound.Host.BuiltinConfig { Class = 48, Name = "Unlit/Texture", Path = "Unlit/Unlit-Normal.shader" },
                        ["10753"] = new Unbound.Host.BuiltinConfig { Class = 48, Name = "Sprites/Default", Path = "Sprites-Default.shader" },
                    }
                });
                Assert.Equal(typeof(Shader), ContentBuildInterface.GetTypeForObject(Id(extraGuid, 10752)));
                Assert.Equal(typeof(Shader), ContentBuildInterface.GetTypeForObject(Id(extraGuid, 10753)));
            }
            finally
            {
                BuiltinObjects.ExtraClasses.Clear();
                foreach (var kv in savedExtra) BuiltinObjects.ExtraClasses[kv.Key] = kv.Value;
                BuiltinObjects.DefaultClasses.Clear();
                foreach (var kv in savedDefault) BuiltinObjects.DefaultClasses[kv.Key] = kv.Value;
                BuiltinShaders.ExtraNames.Clear();
                foreach (var kv in savedExtraNames) BuiltinShaders.ExtraNames[kv.Key] = kv.Value;
                BuiltinShaders.DefaultNames.Clear();
                foreach (var kv in savedDefaultNames) BuiltinShaders.DefaultNames[kv.Key] = kv.Value;
                BuiltinResources.ExtraPaths.Clear();
                foreach (var kv in savedExtraPaths) BuiltinResources.ExtraPaths[kv.Key] = kv.Value;
                BuiltinResources.DefaultPaths.Clear();
                foreach (var kv in savedDefaultPaths) BuiltinResources.DefaultPaths[kv.Key] = kv.Value;
            }
        }

        [Fact]
        public void BuiltinShadersPackedSourceLookupPopulatesDeclaredProperties()
        {
            const string shaderName = "Hidden/Internal-DeferredReflections";
            const string packedHeader =
                "Shader \"Hidden/Internal-DeferredReflections\" {\n" +
                "Properties {\n" +
                "_SrcBlend (\"\", Float) = 1\n" +
                "_DstBlend (\"\", Float) = 1\n" +
                "}\n" +
                "SubShader {\nPass {\nBlend [_SrcBlend] [_DstBlend]\n}\n}\n" +
                "}\n";

            var prevLookup = BuiltinShaders.PackedSourceLookup;
            s_BuiltinCache.TryGetValue(shaderName, out var prevBuiltin);
            s_PublicCache.TryGetValue(shaderName, out var prevPublic);
            try
            {
                s_BuiltinCache.Remove(shaderName);
                s_PublicCache.Remove(shaderName);
                BuiltinShaders.PackedSourceLookup = name =>
                    name == shaderName ? packedHeader : null;

                var shader = BuiltinShaders.ByName(shaderName);
                Assert.NotNull(shader);
                Assert.True(shader.FindPropertyIndex("_SrcBlend") >= 0);
                Assert.True(shader.FindPropertyIndex("_DstBlend") >= 0);

                var mat = new Material(shader);
                Assert.True(mat.HasProperty("_SrcBlend"));
                Assert.True(mat.HasProperty("_DstBlend"));
                mat.SetInt("_SrcBlend", 5);
                mat.SetInt("_DstBlend", 10);
                Assert.Equal(5, mat.GetInt("_SrcBlend"));
                Assert.Equal(10, mat.GetInt("_DstBlend"));
            }
            finally
            {
                BuiltinShaders.PackedSourceLookup = prevLookup;
                if (prevBuiltin != null) s_BuiltinCache[shaderName] = prevBuiltin;
                else s_BuiltinCache.Remove(shaderName);
                if (prevPublic != null) s_PublicCache[shaderName] = prevPublic;
                else s_PublicCache.Remove(shaderName);
            }
        }
    }
}
