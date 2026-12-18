using System;
using System.Collections.Generic;
using System.Linq;
using Unbound.Runtime;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("EngineState")]
    public class SelectiveModelLoadingTests
    {
        static List<YDocument> BuildSyntheticModelDocs(long rootGoId, long transformId, long meshFilterId, long meshId, long clipId)
        {
            var goBody = YNode.MakeMap(
                ("m_Name", YNode.MakeScalar("ModelRoot")),
                ("m_IsActive", YNode.MakeScalar("1")),
                ("m_Layer", YNode.MakeScalar("0")),
                ("m_TagString", YNode.MakeScalar("Untagged")),
                ("m_Component", new YNode
                {
                    Kind = YKind.Seq,
                    Items = new[]
                    {
                        YNode.MakeMap(("component", YNode.MakeMap(("fileID", YNode.MakeScalar(transformId.ToString()))))),
                        YNode.MakeMap(("component", YNode.MakeMap(("fileID", YNode.MakeScalar(meshFilterId.ToString()))))),
                    },
                }));
            var trBody = YNode.MakeMap(
                ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(rootGoId.ToString())))),
                ("m_Father", YNode.MakeMap(("fileID", YNode.MakeScalar("0")))),
                ("m_Children", new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() }),
                ("m_LocalPosition", YNode.MakeMap(("x", YNode.MakeScalar("0")), ("y", YNode.MakeScalar("0")), ("z", YNode.MakeScalar("0")))),
                ("m_LocalRotation", YNode.MakeMap(("x", YNode.MakeScalar("0")), ("y", YNode.MakeScalar("0")), ("z", YNode.MakeScalar("0")), ("w", YNode.MakeScalar("1")))),
                ("m_LocalScale", YNode.MakeMap(("x", YNode.MakeScalar("1")), ("y", YNode.MakeScalar("1")), ("z", YNode.MakeScalar("1")))));
            var mfBody = YNode.MakeMap(
                ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(rootGoId.ToString())))),
                ("m_Mesh", YNode.MakeMap(("fileID", YNode.MakeScalar(meshId.ToString())))));
            var meshBody = YNode.MakeMap(
                ("m_Name", YNode.MakeScalar("RoadMesh")),
                ("m_UnboundModel", YNode.MakeScalar("11111111111111111111111111111111")),
                ("m_UnboundMesh", YNode.MakeScalar("0")),
                ("m_UnboundDeferred", YNode.MakeScalar("1")),
                ("m_UnboundVertexCount", YNode.MakeScalar("3")),
                ("m_UnboundChannels", YNode.MakeScalar("0")));
            var clipBody = YNode.MakeMap(
                ("m_Name", YNode.MakeScalar("IdleClip")),
                ("m_SampleRate", YNode.MakeScalar("30")));
            return new List<YDocument>
            {
                new YDocument { ClassId = 1, FileId = rootGoId, TypeName = "GameObject", Body = goBody },
                new YDocument { ClassId = 4, FileId = transformId, TypeName = "Transform", Body = trBody },
                new YDocument { ClassId = 33, FileId = meshFilterId, TypeName = "MeshFilter", Body = mfBody },
                new YDocument { ClassId = 43, FileId = meshId, TypeName = "Mesh", Body = meshBody },
                new YDocument { ClassId = 74, FileId = clipId, TypeName = "AnimationClip", Body = clipBody },
            };
        }

        [Fact]
        public void SelectiveModelSubAssetLoadSkipsHierarchyAndUpgradesInPlace()
        {
            const string guid = "11111111111111111111111111111111";
            const long rootGoId = 919132149155446097;
            const long transformId = 400000;
            const long meshFilterId = 3300000;
            const long meshId = 4300000;
            const long clipId = 7400000;

            var allDocs = BuildSyntheticModelDocs(rootGoId, transformId, meshFilterId, meshId, clipId);
            int fullCalls = 0;
            int subdocCalls = 0;

            var prevInfoOverride = AssetDatabaseRuntime.InfoOverride;
            var prevDocOverride = Native.DocumentLoaderOverride;
            var prevCallOverride = Native.CallOverride;
            try
            {
                AssetDatabaseRuntime.Clear();
                AssetDatabaseRuntime.InfoOverride = g => string.Equals(g, guid, StringComparison.OrdinalIgnoreCase)
                    ? new AssetDatabaseRuntime.AssetInfo
                    {
                        Guid = guid,
                        Path = "Assets/Models/Road.fbx",
                        Kind = "model",
                        MainFileId = rootGoId,
                    }
                    : null;
                Native.CallOverride = (method, _) => method == "model-messages" ? "{\"errors\":[],\"warnings\":[]}" : "{}";
                Native.DocumentLoaderOverride = key =>
                {
                    if (key.StartsWith("subdoc:", StringComparison.Ordinal))
                    {
                        subdocCalls++;
                        var rest = key.Substring("subdoc:".Length);
                        int colon = rest.IndexOf(':');
                        long fid = long.Parse(rest.Substring(0, colon));
                        var match = allDocs.FirstOrDefault(d => d.FileId == fid && (d.ClassId == 43 || d.ClassId == 74 || d.ClassId == 90 || d.ClassId == 21));
                        return match != null ? new List<YDocument> { match } : new List<YDocument>();
                    }
                    if (string.Equals(key, guid, StringComparison.OrdinalIgnoreCase))
                    {
                        fullCalls++;
                        return allDocs;
                    }
                    return null;
                };

                // 1. Loading Mesh sub-asset uses subdoc fast path and does not hydrate the model hierarchy.
                var mesh = AssetDatabaseRuntime.Load(guid, meshId, typeof(Mesh)) as Mesh;
                Assert.NotNull(mesh);
                Assert.Equal("RoadMesh", mesh.name);
                Assert.Equal(1, subdocCalls);
                Assert.Equal(0, fullCalls);
                var loadedFile = AssetDatabaseRuntime.LoadedOrNull(guid);
                Assert.NotNull(loadedFile);
                Assert.True(loadedFile.HasDeferredModelHierarchy);
                Assert.Single(loadedFile.Objects);
                int meshInstanceId = mesh.GetInstanceID();

                // 2. Loading AnimationClip sub-asset from the same model also uses subdoc fast path.
                var clip = AssetDatabaseRuntime.Load(guid, clipId, typeof(AnimationClip)) as AnimationClip;
                Assert.NotNull(clip);
                Assert.Equal("IdleClip", clip.name);
                Assert.Equal(2, subdocCalls);
                Assert.Equal(0, fullCalls);
                Assert.True(loadedFile.HasDeferredModelHierarchy);
                int clipInstanceId = clip.GetInstanceID();

                // 3. Loading the root GameObject upgrades the file in place while preserving sub-asset identities.
                var rootGo = AssetDatabaseRuntime.LoadMain(guid, typeof(GameObject)) as GameObject;
                Assert.NotNull(rootGo);
                Assert.Equal("ModelRoot", rootGo.name);
                Assert.Equal(1, fullCalls);
                Assert.False(loadedFile.HasDeferredModelHierarchy);
                var mf = rootGo.GetComponent<MeshFilter>();
                Assert.NotNull(mf);
                Assert.Same(mesh, mf.sharedMesh);
                Assert.Equal(meshInstanceId, mf.sharedMesh.GetInstanceID());
                Assert.Same(clip, AssetDatabaseRuntime.Load(guid, clipId, typeof(AnimationClip)));
                Assert.Equal(clipInstanceId, AssetDatabaseRuntime.Load(guid, clipId, typeof(AnimationClip)).GetInstanceID());
            }
            finally
            {
                Native.DocumentLoaderOverride = prevDocOverride;
                Native.CallOverride = prevCallOverride;
                AssetDatabaseRuntime.InfoOverride = prevInfoOverride;
                AssetDatabaseRuntime.Clear();
            }
        }
    }
}
