using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Unbound.SpeedTree
{
    /// <summary>
    /// Imports a SpeedTree 7 (<c>.spm</c>) file with its .meta's <see cref="SpeedTreeImporter"/>
    /// settings into the objects the Unity 6000.0.71f1 Editor makes (tests/projects/speedtree7):
    /// <list type="bullet">
    /// <item>the root, named after the file, with a LODGroup (SpeedTree fade mode when transitions
    /// are smooth) and a kinematic Rigidbody without gravity (<c>generateRigidbody</c>);</item>
    /// <item>a child <c>&lt;name&gt;_LOD&lt;i&gt;</c> per mesh level with a MeshFilter, a
    /// MeshRenderer and a Tree whose wind asset holds the file's wind
    /// (<see cref="SpeedTreeWindConfig8"/>);</item>
    /// <item>when the file has a vertical billboard, a child <c>&lt;name&gt;_Billboard</c> with a
    /// BillboardRenderer referencing a <see cref="BillboardAsset"/> and a Tree sharing the wind
    /// asset;</item>
    /// <item>a child <c>CollisionObject&lt;i&gt;</c> per collision object
    /// (<c>generateColliders</c>), a capsule along its two ends (or a sphere where they meet);</item>
    /// <item>a mesh per mesh level (submeshes sorted by vertex count ascending, with SpeedTree 7's
    /// channel packing) and the Nature/SpeedTree and Nature/SpeedTree Billboard materials, unless
    /// <c>externalObjects</c> remaps them.</item>
    /// </list>
    /// File ids follow the .meta's <c>fileIDType</c>: 2 hierarchy paths under
    /// <c>//RootNode/root</c> (with meshes and the billboard asset hashed by name), 1 names (the
    /// root <c>//RootNode</c>), 0 class number counters in sorted hierarchy order; the wind asset
    /// is <c>22800000</c> whatever the kind. Colour maps whose source texture has an alpha channel
    /// are marked alpha-is-transparency with coverage-preserving mipmaps (reimporting the tree when
    /// any changed).
    /// </summary>
    internal static class SpeedTree7Imports
    {
        internal const long BillboardAssetFileId = 22600000;

        internal static LoadedFile Import(AssetDatabaseRuntime.AssetInfo info)
        {
            if (!(AssetImporter.GetAtPath(info.Path) is SpeedTreeImporter importer))
                throw new InvalidOperationException($"{info.Path}: its .meta names no SpeedTreeImporter");
            try
            {
                SpeedTree7File tree = null;
                var import = Pass(info, importer, ref tree, skipPreprocess: AssetPostprocessing.Preprocessed(info.Path), out var corrupt);
                if (corrupt != null)
                {
                    importer.ClearImported();
                    return corrupt;
                }
                var replaced = new Dictionary<Texture, Texture>(ReferenceEqualityComparer.Instance);
                if (ColourMapsWithAlphaTransparent(import.ColourMapPaths(), replaced))
                {
                    SpeedTree8Imports.Repoint(import.MaterialsUsed(), replaced);
                    import.Discard();
                    import = Pass(info, importer, ref tree, skipPreprocess: false, out _);
                }
                importer.MarkImported();
                return import.File();
            }
            finally
            {
                importer.ClearTransientAssignments();
            }
        }

        static Builder Pass(AssetDatabaseRuntime.AssetInfo info, SpeedTreeImporter importer, ref SpeedTree7File tree, bool skipPreprocess, out LoadedFile corrupt)
        {
            corrupt = null;
            var session = new ImportSession(info.Path, new AssetImportContext(info.Path), importer);
            using (ScriptedImports.Scope())
            using (AssetImporter.Importing(info.Path, importer))
            using (ObjectRegistry.AsAssets())
            {
                using (AssetDatabaseRuntime.ImportCallbacks(info.Guid))
                {
                    if (!skipPreprocess)
                        AssetPostprocessorHooks.Run(AssetPostprocessing.Hooks("OnPreprocessAsset"), session, Array.Empty<object>());
                    AssetPostprocessorHooks.Run(AssetPostprocessing.Hooks("OnPreprocessSpeedTree"), session, Array.Empty<object>());
                }
                if (Compat.SpeedTreeImporterEditsMeasured)
                    AssetPostprocessing.PersistImporterEdits(info.Path, info.Guid, importer, warnIfLoaded: false);
                importer.ClearTransientAssignments();
                if (tree == null)
                {
                    if (!TryRead(info.Path, out tree, out string error))
                    {
                        Debug.LogError(error);
                        corrupt = CorruptFile(info.Path);
                        return null;
                    }
                }
                var import = new Builder(importer, tree, info.Path);
                import.Build();
                using (AssetDatabaseRuntime.ImportCallbacks(info.Guid))
                    AssetPostprocessorHooks.Run(AssetPostprocessing.Hooks("OnPostprocessSpeedTree", typeof(GameObject)), session, new object[] { import.Root });
                import.SortChildrenByName();
                return import;
            }
        }

        static LoadedFile CorruptFile(string path)
        {
            var placeholder = DefaultAsset.Create(Path.GetFileNameWithoutExtension(path), HideFlags.NotEditable);
            var file = new LoadedFile
            {
                MainObject = placeholder,
            };
            file.Objects[DefaultAsset.FileId] = placeholder;
            return file;
        }

        static bool TryRead(string path, out SpeedTree7File tree, out string error)
        {
            var bytes = File.ReadAllBytes(path);
            if (!Compat.SpeedTreeImporterEditsMeasured)
            {
                tree = SpeedTree7File.Read(bytes);
                error = null;
                return true;
            }
            if (bytes.Length == 0)
            {
                tree = null;
                error = "File couldn't be read.";
                return false;
            }
            if (!SpeedTree7File.HasGzipHeader(bytes))
            {
                tree = null;
                error = $"The following SpeedTree file does not contain run-time data:\n\t{Path.GetFullPath(path)}\n"
                    + "This can happen if you are trying to import a SpeedTree 'cluster' file.\n"
                    + "Be sure to re-save it using the Unity-specific version of the SpeedTree Modeler and that you're importing a SpeedTree model file.";
                return false;
            }
            try
            {
                tree = SpeedTree7File.Read(bytes);
                error = null;
                return true;
            }
            catch (FormatException)
            {
                tree = null;
                error = "Embedded SpeedTree data is corrupt. Be sure to re-save the tree using the Unity-specific version of the SpeedTree Modeler";
                return false;
            }
        }

        /// <summary>SpeedTree 7 marks colour maps with an alpha channel (e.g. 32-bit TGA foliage and
        /// billboard atlases, not 24-bit opaque bark) as alpha-is-transparency with coverage-preserving
        /// mipmaps (measured in Unity 6000.0.71f1: BroadleafBark.tga stays unchanged while
        /// Broadleaf_Desktop_Atlas.tga and Broadleaf_Desktop_Atlas_Billboards.tga reimport).</summary>
        static bool ColourMapsWithAlphaTransparent(IEnumerable<string> maps, Dictionary<Texture, Texture> replaced)
        {
            bool changed = false;
            foreach (var path in maps)
            {
                if (!(AssetImporter.GetAtPath(path) is TextureImporter texture)) continue;
                if (!texture.DoesSourceTextureHaveAlpha()) continue;
                if (texture.alphaIsTransparency && texture.mipMapsPreserveCoverage) continue;
                texture.alphaIsTransparency = true;
                texture.mipMapsPreserveCoverage = true;
                SpeedTree8Imports.SaveAndReimport(texture, path, replaced);
                changed = true;
            }
            return changed;
        }

        /// <summary>Sorts a LOD's draw calls by vertex count ascending while preserving original
        /// order on ties (matching Unity's stable submesh sort for SpeedTree 7).</summary>
        internal static SpeedTree7File.DrawCall[] SortDrawCalls(SpeedTree7File.DrawCall[] drawCalls)
        {
            var sorted = new SpeedTree7File.DrawCall[drawCalls.Length];
            Array.Copy(drawCalls, sorted, sorted.Length);
            for (int i = 1; i < sorted.Length; i++)
            {
                var key = sorted[i];
                int j = i - 1;
                while (j >= 0 && sorted[j].VertexCount > key.VertexCount)
                {
                    sorted[j + 1] = sorted[j];
                    j--;
                }
                sorted[j + 1] = key;
            }
            return sorted;
        }

        sealed class Builder
        {
            readonly SpeedTreeImporter m_Importer;
            readonly SpeedTree7File m_Tree;
            readonly string m_Path, m_Name, m_Folder;
            readonly float m_Scale;
            readonly SpeedTreeImporter.Level[] m_Levels;
            readonly Dictionary<AssetImporter.SourceAssetIdentifier, Object> m_External;
            readonly bool m_ExternalMaterials;
            readonly List<Mesh> m_Meshes = new List<Mesh>();
            readonly List<(string Identifier, Material Material)> m_Materials = new List<(string, Material)>();
            readonly Dictionary<string, Material> m_ByIdentifier = new Dictionary<string, Material>(StringComparer.Ordinal);
            BillboardAsset m_Billboard;
            SpeedTreeWindAsset m_Wind;
            internal GameObject Root;

            internal Builder(SpeedTreeImporter importer, SpeedTree7File tree, string path)
            {
                m_Importer = importer;
                m_Tree = tree;
                m_Path = path;
                m_Name = Path.GetFileNameWithoutExtension(path);
                int slash = path.LastIndexOf('/');
                m_Folder = slash >= 0 ? path.Substring(0, slash + 1) : "";
                m_Scale = importer.ImportScale;
                m_Levels = importer.ImportLevels();
                m_External = importer.GetExternalObjectMap();
                m_ExternalMaterials = importer.materialLocation == SpeedTreeImporter.MaterialLocation.External;
            }

            internal void Build()
            {
                int meshLods = m_Tree.Lods.Length;
                int lodCount = meshLods + (m_Tree.HasBillboard ? 1 : 0);
                if (m_Levels.Length != lodCount)
                    throw new NotSupportedException($"{m_Path}: its .meta has {m_Levels.Length} level settings for the file's {lodCount} levels; the Editor's settings for that are not measured");

                m_Wind = m_Tree.WindConfig.BestWindQuality > 0
                    ? new SpeedTreeWindAsset(SpeedTreeWindConfig8Factory.From(m_Tree.WindConfig, m_Scale)) { name = "" }
                    : null;
                Root = new GameObject(m_Name);
                var group = Root.AddComponent<LODGroup>();
                if (m_Importer.generateRigidbody)
                {
                    var body = Root.AddComponent<Rigidbody>();
                    body.useGravity = false;
                    body.isKinematic = true;
                }

                var lods = new LOD[lodCount];
                for (int i = 0; i < meshLods; i++)
                    lods[i] = new LOD(m_Levels[i].Height, new Renderer[] { CreateMeshLevel(i) });
                if (m_Tree.HasBillboard)
                    lods[meshLods] = new LOD(m_Levels[meshLods].Height, new Renderer[] { CreateBillboardLevel(meshLods) });
                if (m_Importer.generateColliders) CreateColliders();

                bool smooth = m_Importer.enableSmoothLODTransition;
                if (smooth && lodCount > 0 && !m_Importer.animateCrossFading)
                {
                    lods[lodCount - 1].fadeTransitionWidth = m_Importer.fadeOutWidth;
                    if (m_Tree.HasBillboard && lodCount > 2)
                        lods[lodCount - 2].fadeTransitionWidth = m_Importer.billboardTransitionCrossFadeWidth;
                }
                group.SetLODs(lods);
                if (smooth)
                {
                    group.fadeMode = LODFadeMode.SpeedTree;
                    group.animateCrossFading = m_Importer.animateCrossFading;
                    group.lastLODBillboard = m_Tree.HasBillboard;
                }
                group.RecalculateBounds();
            }

            internal void SortChildrenByName() => HierarchyPostprocessing.SortByName(Root.transform);

            MotionVectorGenerationMode RendererMotionVectorMode =>
                (MotionVectorGenerationMode)(m_Importer.MotionVectorMode & 3);

            MeshRenderer CreateMeshLevel(int index)
            {
                var lod = m_Tree.Lods[index];
                var level = m_Levels[index];
                var go = new GameObject(m_Name + "_LOD" + index.ToString(CultureInfo.InvariantCulture));
                go.transform.parent = Root.transform;

                var sorted = SortDrawCalls(lod.DrawCalls);

                var mesh = CreateMesh(sorted, index);
                var materials = new Material[sorted.Length];
                for (int s = 0; s < sorted.Length; s++)
                    materials[s] = MeshMaterialFor(m_Tree.RenderStates[sorted[s].RenderStateIndex], index, level);

                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = go.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = materials;
                renderer.shadowCastingMode = level.CastShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
                renderer.receiveShadows = level.ReceiveShadows;
                renderer.lightProbeUsage = level.UseLightProbes ? LightProbeUsage.BlendProbes : LightProbeUsage.Off;
                renderer.reflectionProbeUsage = level.ReflectionProbes;
                renderer.motionVectorGenerationMode = RendererMotionVectorMode;
                go.AddComponent<UnityEngine.Tree>().windAsset = m_Wind;
                return renderer;
            }

            Mesh CreateMesh(SpeedTree7File.DrawCall[] draws, int lodIndex)
            {
                int totalVerts = 0;
                for (int s = 0; s < draws.Length; s++) totalVerts += draws[s].VertexCount;

                var positions = new Vector3[totalVerts];
                var normals = new Vector3[totalVerts];
                var tangents = new Vector4[totalVerts];
                var colors = new Color32[totalVerts];
                var uv0 = new List<Vector4>(totalVerts);
                var uv1 = new List<Vector4>(totalVerts);
                var uv2 = new List<Vector4>(totalVerts);
                var uv3 = new List<Vector2>(totalVerts);
                var submeshIndices = new int[draws.Length][];

                float scale = m_Scale;
                int baseVertex = 0;
                for (int s = 0; s < draws.Length; s++)
                {
                    var dc = draws[s];
                    var rs = m_Tree.RenderStates[dc.RenderStateIndex];
                    var vb = dc.VertexBuffer.AsSpan();
                    int stride = rs.VertexStride;
                    bool isFacing = rs.Kind == SpeedTree7File.GeometryKind.FacingLeaf;
                    bool isLeaf = rs.Kind == SpeedTree7File.GeometryKind.Leaf;
                    bool isFrond = rs.Kind == SpeedTree7File.GeometryKind.Frond;
                    bool isMesh = rs.Kind == SpeedTree7File.GeometryKind.Mesh;
                    bool hasSeam = rs.HasBranchSeamBlending;
                    bool hasDetailTex = rs.HasDetailLayer && !string.IsNullOrEmpty(rs.Textures[2]);

                    var pPos = rs.Properties[SpeedTree7File.PropPosition];
                    var pDiff = rs.Properties[SpeedTree7File.PropDiffuseTexCoords];
                    var pNrm = rs.Properties[SpeedTree7File.PropNormal];
                    var pLod = rs.Properties[SpeedTree7File.PropLodPosition];
                    var pCorner = rs.Properties[SpeedTree7File.PropLeafCardCorner];
                    var pLodScalar = rs.Properties[SpeedTree7File.PropLeafCardLodScalar];
                    var pWindBranch = rs.Properties[SpeedTree7File.PropWindBranchData];
                    var pWindExtra = rs.Properties[SpeedTree7File.PropWindExtraData];
                    var pWindFlags = rs.Properties[SpeedTree7File.PropWindFlags];
                    var pAnchor = rs.Properties[SpeedTree7File.PropLeafAnchorPoint];
                    var pSeam = rs.Properties[SpeedTree7File.PropBranchSeamDiffuse];
                    var pDetail = rs.Properties[SpeedTree7File.PropDetailTexCoords];
                    var pTan = rs.Properties[SpeedTree7File.PropTangent];
                    var pAo = rs.Properties[SpeedTree7File.PropAmbientOcclusion];

                    byte alpha = (byte)(isFacing || hasSeam ? 0 : 255);

                    for (int i = 0; i < dc.VertexCount; i++)
                    {
                        int voff = i * stride;
                        int vi = baseVertex + i;

                        float px = pPos.Count >= 3 ? ReadFloat(vb, voff + pPos.Offset0) * scale : 0f;
                        float py = pPos.Count >= 3 ? ReadFloat(vb, voff + pPos.Offset1) * scale : 0f;
                        float pz = pPos.Count >= 3 ? ReadFloat(vb, voff + pPos.Offset2) * scale : 0f;

                        if (isFacing && pCorner.Count >= 3)
                        {
                            float cx = ReadFloat(vb, voff + pCorner.Offset0) * scale;
                            float cy = ReadFloat(vb, voff + pCorner.Offset1) * scale;
                            float cz = ReadFloat(vb, voff + pCorner.Offset2) * scale;
                            positions[vi] = new Vector3(px + cx, py + cy, pz + cz);
                        }
                        else
                        {
                            positions[vi] = new Vector3(px, py, pz);
                        }

                        normals[vi] = pNrm.Count >= 3
                            ? new Vector3(ReadFloat(vb, voff + pNrm.Offset0), ReadFloat(vb, voff + pNrm.Offset1), ReadFloat(vb, voff + pNrm.Offset2))
                            : Vector3.up;
                        tangents[vi] = pTan.Count >= 3
                            ? new Vector4(ReadFloat(vb, voff + pTan.Offset0), ReadFloat(vb, voff + pTan.Offset1), ReadFloat(vb, voff + pTan.Offset2), -1f)
                            : new Vector4(1f, 0f, 0f, -1f);

                        float ao = pAo.Count >= 1 ? ReadFloat(vb, voff + pAo.Offset0) : 1f;
                        byte aoByte = (byte)(Mathf.Clamp01(ao) * 255f);
                        colors[vi] = new Color32(aoByte, aoByte, aoByte, alpha);

                        float du = pDiff.Count >= 2 ? ReadFloat(vb, voff + pDiff.Offset0) : 0f;
                        float dv = pDiff.Count >= 2 ? 1f - ReadFloat(vb, voff + pDiff.Offset1) : 0f;
                        float wb0 = pWindBranch.Count >= 2 ? ReadFloat(vb, voff + pWindBranch.Offset0) : 0f;
                        float wb1 = pWindBranch.Count >= 2 ? ReadFloat(vb, voff + pWindBranch.Offset1) : 0f;
                        uv0.Add(new Vector4(du, dv, wb0, wb1));

                        if (isFacing)
                        {
                            float lodScalar = pLodScalar.Count >= 1 ? ReadFloat(vb, voff + pLodScalar.Offset0) : 1f;
                            uv1.Add(new Vector4(px, py, pz, lodScalar));
                            float we0 = pWindExtra.Count >= 3 ? ReadFloat(vb, voff + pWindExtra.Offset0) : 0f;
                            float we1 = pWindExtra.Count >= 3 ? ReadFloat(vb, voff + pWindExtra.Offset1) : 0f;
                            float we2 = pWindExtra.Count >= 3 ? ReadFloat(vb, voff + pWindExtra.Offset2) : 0f;
                            float wf = pWindFlags.Count >= 1 ? ReadFloat(vb, voff + pWindFlags.Offset0) : 0f;
                            uv2.Add(new Vector4(we0, we1, we2, wf));
                            uv3.Add(Vector2.zero);
                        }
                        else if (isLeaf)
                        {
                            float ax = pAnchor.Count >= 3 ? ReadFloat(vb, voff + pAnchor.Offset0) * scale : px;
                            float ay = pAnchor.Count >= 3 ? ReadFloat(vb, voff + pAnchor.Offset1) * scale : py;
                            float az = pAnchor.Count >= 3 ? ReadFloat(vb, voff + pAnchor.Offset2) * scale : pz;
                            float lx = pLod.Count >= 3 ? ReadFloat(vb, voff + pLod.Offset0) * scale : px;
                            float ly = pLod.Count >= 3 ? ReadFloat(vb, voff + pLod.Offset1) * scale : py;
                            float lz = pLod.Count >= 3 ? ReadFloat(vb, voff + pLod.Offset2) * scale : pz;
                            uv1.Add(new Vector4(ax, ay, az, lx - ax));
                            float we0 = pWindExtra.Count >= 3 ? ReadFloat(vb, voff + pWindExtra.Offset0) : 0f;
                            float we1 = pWindExtra.Count >= 3 ? ReadFloat(vb, voff + pWindExtra.Offset1) : 0f;
                            float we2 = pWindExtra.Count >= 3 ? ReadFloat(vb, voff + pWindExtra.Offset2) : 0f;
                            float wf = pWindFlags.Count >= 1 ? ReadFloat(vb, voff + pWindFlags.Offset0) : 0f;
                            uv2.Add(new Vector4(we0, we1, we2, wf));
                            uv3.Add(new Vector2(ly - ay, lz - az));
                        }
                        else if (isFrond)
                        {
                            float lx = pLod.Count >= 3 ? ReadFloat(vb, voff + pLod.Offset0) * scale : px;
                            float ly = pLod.Count >= 3 ? ReadFloat(vb, voff + pLod.Offset1) * scale : py;
                            float lz = pLod.Count >= 3 ? ReadFloat(vb, voff + pLod.Offset2) * scale : pz;
                            uv1.Add(new Vector4(lx, ly, lz, 0f));
                            float we0 = pWindExtra.Count >= 3 ? ReadFloat(vb, voff + pWindExtra.Offset0) : 0f;
                            float we1 = pWindExtra.Count >= 3 ? ReadFloat(vb, voff + pWindExtra.Offset1) : 0f;
                            float we2 = pWindExtra.Count >= 3 ? ReadFloat(vb, voff + pWindExtra.Offset2) : 0f;
                            uv2.Add(new Vector4(we0, we1, we2, 0f));
                            uv3.Add(Vector2.zero);
                        }
                        else if (isMesh)
                        {
                            // Measured in Unity 6000.0.71f1 (tests/projects/speedtree7 Broadleaf_GeomMesh):
                            // GeometryKind.Mesh leaves UV1, UV2 and UV3 zero.
                            uv1.Add(Vector4.zero);
                            uv2.Add(Vector4.zero);
                            uv3.Add(Vector2.zero);
                        }
                        else
                        {
                            float lx = pLod.Count >= 3 ? ReadFloat(vb, voff + pLod.Offset0) * scale : px;
                            float ly = pLod.Count >= 3 ? ReadFloat(vb, voff + pLod.Offset1) * scale : py;
                            float lz = pLod.Count >= 3 ? ReadFloat(vb, voff + pLod.Offset2) * scale : pz;
                            uv1.Add(new Vector4(lx, ly, lz, 0f));
                            if (hasSeam && pSeam.Count >= 3)
                            {
                                float su = ReadFloat(vb, voff + pSeam.Offset0);
                                float sv = 1f - ReadFloat(vb, voff + pSeam.Offset1);
                                float sw = 1f - ReadFloat(vb, voff + pSeam.Offset2);
                                uv2.Add(new Vector4(su, sv, sw, 0f));
                            }
                            else if (hasDetailTex && pDetail.Count >= 2)
                            {
                                float dtu = ReadFloat(vb, voff + pDetail.Offset0);
                                float dtv = 1f - ReadFloat(vb, voff + pDetail.Offset1);
                                uv2.Add(new Vector4(dtu, dtv, 0f, 0f));
                            }
                            else
                            {
                                uv2.Add(Vector4.zero);
                            }
                            uv3.Add(Vector2.zero);
                        }
                    }

                    var inds = new int[dc.Indices.Length];
                    if (isFacing)
                    {
                        for (int k = 0; k < inds.Length; k++) inds[k] = baseVertex + (int)dc.Indices[k];
                    }
                    else
                    {
                        int k = 0;
                        for (; k + 2 < inds.Length; k += 3)
                        {
                            inds[k] = baseVertex + (int)dc.Indices[k];
                            inds[k + 1] = baseVertex + (int)dc.Indices[k + 2];
                            inds[k + 2] = baseVertex + (int)dc.Indices[k + 1];
                        }
                        for (; k < inds.Length; k++) inds[k] = baseVertex + (int)dc.Indices[k];
                    }
                    submeshIndices[s] = inds;
                    baseVertex += dc.VertexCount;
                }

                var mesh = new Mesh
                {
                    name = m_Name + "_LOD" + lodIndex.ToString(CultureInfo.InvariantCulture),
                    indexFormat = totalVerts > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16,
                    vertices = positions,
                    normals = normals,
                    tangents = tangents,
                    colors32 = colors,
                };
                mesh.SetUVs(0, uv0);
                mesh.SetUVs(1, uv1);
                mesh.SetUVs(2, uv2);
                mesh.SetUVs(3, uv3);
                mesh.subMeshCount = draws.Length;
                for (int s = 0; s < draws.Length; s++)
                    mesh.SetIndices(submeshIndices[s], MeshTopology.Triangles, s, calculateBounds: true);
                mesh.UpdateBounds();
                mesh.RecalculateUVDistributionMetrics();
                m_Meshes.Add(mesh);
                return mesh;
            }

            BillboardRenderer CreateBillboardLevel(int levelIndex)
            {
                var vb = m_Tree.Billboard;
                var level = m_Levels[levelIndex];
                string bbName = m_Name + "_Billboard";

                var texCoords = new Vector4[vb.TexCoords.Length];
                for (int i = 0; i < texCoords.Length; i++)
                {
                    var tc = vb.TexCoords[i];
                    texCoords[i] = vb.Rotated[i]
                        ? new Vector4(tc.x, 1f - tc.y, -tc.z, tc.w)
                        : new Vector4(tc.x, 1f - tc.y, tc.z, -tc.w);
                }
                var indices = new ushort[vb.Indices.Length];
                int k = 0;
                for (; k + 2 < indices.Length; k += 3)
                {
                    indices[k] = vb.Indices[k + 2];
                    indices[k + 1] = vb.Indices[k + 1];
                    indices[k + 2] = vb.Indices[k];
                }
                for (; k < indices.Length; k++) indices[k] = vb.Indices[k];

                m_Billboard = new BillboardAsset
                {
                    name = bbName,
                    width = vb.Width * m_Scale,
                    height = vb.Top * m_Scale - vb.Bottom * m_Scale,
                    bottom = vb.Bottom * m_Scale,
                    material = BillboardMaterialFor(level),
                };
                m_Billboard.SetImageTexCoords(texCoords);
                m_Billboard.SetVertices(vb.Vertices);
                m_Billboard.SetIndices(indices);

                var go = new GameObject(bbName);
                go.transform.parent = Root.transform;
                var renderer = go.AddComponent<BillboardRenderer>();
                renderer.billboard = m_Billboard;
                renderer.shadowCastingMode = level.CastShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
                renderer.receiveShadows = level.ReceiveShadows;
                renderer.lightProbeUsage = level.UseLightProbes ? LightProbeUsage.BlendProbes : LightProbeUsage.Off;
                renderer.reflectionProbeUsage = level.ReflectionProbes;
                renderer.motionVectorGenerationMode = RendererMotionVectorMode;
                go.AddComponent<UnityEngine.Tree>().windAsset = m_Wind;
                return renderer;
            }

            static string KindPrefix(SpeedTree7File.GeometryKind kind) => kind switch
            {
                SpeedTree7File.GeometryKind.Branch => "Branches",
                SpeedTree7File.GeometryKind.Frond => "Fronds",
                SpeedTree7File.GeometryKind.Leaf => "Leaves",
                SpeedTree7File.GeometryKind.FacingLeaf => "FacingLeaves",
                SpeedTree7File.GeometryKind.Mesh => "Meshes",
                _ => "Billboard",
            };

            Material MeshMaterialFor(SpeedTree7File.RenderState rs, int lod, SpeedTreeImporter.Level level)
            {
                string baseName = KindPrefix(rs.Kind) + "_" + rs.Index.ToString(CultureInfo.InvariantCulture);
                string identifier = m_ExternalMaterials || level.Overrides
                    ? baseName + "_LOD" + lod.ToString(CultureInfo.InvariantCulture)
                    : baseName;
                if (m_External.TryGetValue(new AssetImporter.SourceAssetIdentifier(typeof(Material), identifier), out var remapped))
                    return remapped as Material;
                if (m_ByIdentifier.TryGetValue(identifier, out var made)) return made;
                if (m_ExternalMaterials)
                    throw new NotSupportedException($"{m_Path}: its External material {identifier} is not in its .meta's externalObjects; Unbound does not write the Editor's materials into {m_Importer.materialFolderPath}");

                var material = new Material(MeshShader()) { name = identifier };
                material.SetColor("_Color", m_Importer.mainColor);
                material.SetColor("_HueVariation", m_Importer.hueVariation);
                material.SetFloat("_Cutoff", m_Importer.alphaTestRef);

                var mainTex = Map(rs, 0, out _);
                if (mainTex != null) material.SetTexture("_MainTex", mainTex);
                var bumpTex = Map(rs, 1, out _);
                if (bumpTex != null) material.SetTexture("_BumpMap", bumpTex);
                if (level.EnableBump) material.EnableKeyword("EFFECT_BUMP");
                if (level.EnableHue) material.EnableKeyword("EFFECT_HUE_VARIATION");

                bool twoSided = false;
                switch (rs.Kind)
                {
                    case SpeedTree7File.GeometryKind.Branch:
                    {
                        bool hasDetailTex = rs.HasDetailLayer && !string.IsNullOrEmpty(rs.Textures[2]);
                        bool hasDetail = rs.HasBranchSeamBlending || hasDetailTex;
                        material.EnableKeyword(hasDetail ? "GEOM_TYPE_BRANCH_DETAIL" : "GEOM_TYPE_BRANCH");
                        if (rs.HasBranchSeamBlending)
                        {
                            if (mainTex != null) material.SetTexture("_DetailTex", mainTex);
                        }
                        else if (hasDetailTex)
                        {
                            var detailTex = Map(rs, 2, out _);
                            if (detailTex != null) material.SetTexture("_DetailTex", detailTex);
                        }
                        break;
                    }
                    case SpeedTree7File.GeometryKind.Frond:
                        material.EnableKeyword("GEOM_TYPE_FROND");
                        twoSided = true;
                        break;
                    case SpeedTree7File.GeometryKind.Leaf:
                    case SpeedTree7File.GeometryKind.FacingLeaf:
                        material.EnableKeyword("GEOM_TYPE_LEAF");
                        twoSided = true;
                        break;
                    case SpeedTree7File.GeometryKind.Mesh:
                        material.EnableKeyword("GEOM_TYPE_MESH");
                        break;
                }
                material.SetFloat("_Cull", twoSided ? 0f : 2f);
                int quality = Mathf.Clamp(level.WindQuality, 0, SpeedTreeImporter.windQualityNames.Length - 1);
                material.SetFloat("_WindQuality", quality);
                material.enableInstancing = true;
                material.doubleSidedGI = twoSided;

                m_ByIdentifier[identifier] = material;
                m_Materials.Add((identifier, material));
                return material;
            }

            Material BillboardMaterialFor(SpeedTreeImporter.Level level)
            {
                const string identifier = "Billboard";
                if (m_External.TryGetValue(new AssetImporter.SourceAssetIdentifier(typeof(Material), identifier), out var remapped))
                    return remapped as Material;
                if (m_ByIdentifier.TryGetValue(identifier, out var made)) return made;
                if (m_ExternalMaterials)
                    throw new NotSupportedException($"{m_Path}: its External material {identifier} is not in its .meta's externalObjects; Unbound does not write the Editor's materials into {m_Importer.materialFolderPath}");

                var rs = m_Tree.BillboardRenderState;
                var material = new Material(BillboardShader()) { name = identifier };
                material.SetColor("_Color", m_Importer.mainColor);
                material.SetColor("_HueVariation", m_Importer.hueVariation);
                material.SetFloat("_Cutoff", m_Importer.alphaTestRef);

                var mainTex = Map(rs, 0, out _);
                if (mainTex != null) material.SetTexture("_MainTex", mainTex);
                var bumpTex = Map(rs, 1, out _);
                if (bumpTex != null) material.SetTexture("_BumpMap", bumpTex);
                if (level.EnableBump) material.EnableKeyword("EFFECT_BUMP");
                if (level.EnableHue) material.EnableKeyword("EFFECT_HUE_VARIATION");

                int quality = Mathf.Clamp(level.WindQuality, 0, SpeedTreeImporter.windQualityNames.Length - 1);
                material.SetFloat("_WindQuality", quality);
                material.enableInstancing = false;
                material.doubleSidedGI = false;

                m_ByIdentifier[identifier] = material;
                m_Materials.Add((identifier, material));
                return material;
            }

            static Shader MeshShader()
            {
                var pipeline = GraphicsSettings.currentRenderPipeline;
                if (pipeline != null && pipeline.defaultSpeedTree7Shader != null)
                {
                    Stubs.Ignored("SpeedTree 7 materials under a render pipeline", "take the pipeline's SpeedTree 7 shader with the built-in shader's settings: the Editor's materials there are unmeasured");
                    return pipeline.defaultSpeedTree7Shader;
                }
                return Shader.Find("Nature/SpeedTree") ?? throw new InvalidOperationException("the Nature/SpeedTree shader is missing");
            }

            static Shader BillboardShader() =>
                Shader.Find("Nature/SpeedTree Billboard") ?? throw new InvalidOperationException("the Nature/SpeedTree Billboard shader is missing");

            Texture2D Map(SpeedTree7File.RenderState rs, int slot, out bool named)
            {
                string file = slot < rs.Textures.Length ? rs.Textures[slot] : null;
                named = !string.IsNullOrEmpty(file);
                if (!named) return null;
                string path = m_Folder + file;
                var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                if (texture == null)
                    Debug.LogWarning($"Unbound: SpeedTree 7 tree {m_Path} uses {path}, which is not a texture of the project; the material has none there");
                return texture;
            }

            void CreateColliders()
            {
                for (int i = 0; i < m_Tree.Collisions.Length; i++)
                {
                    var collision = m_Tree.Collisions[i];
                    SpeedTree8Imports.CreateCollider(Root.transform, i, collision.Position, collision.Position2, collision.Radius, m_Scale);
                }
            }

            internal IEnumerable<string> ColourMapPaths()
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var rs in m_Tree.RenderStates)
                {
                    if (rs.Textures.Length == 0 || string.IsNullOrEmpty(rs.Textures[0])) continue;
                    string path = m_Folder + rs.Textures[0];
                    if (seen.Add(path)) yield return path;
                }
                if (m_Tree.HasBillboard && m_Tree.BillboardRenderState.Textures.Length > 0 && !string.IsNullOrEmpty(m_Tree.BillboardRenderState.Textures[0]))
                {
                    string path = m_Folder + m_Tree.BillboardRenderState.Textures[0];
                    if (seen.Add(path)) yield return path;
                }
            }

            internal IEnumerable<Material> MaterialsUsed()
            {
                foreach (var target in m_External.Values)
                    if (target is Material remapped) yield return remapped;
                foreach (var (_, material) in m_Materials) yield return material;
            }

            internal void Discard()
            {
                Object.DestroyImmediate(Root, true);
                foreach (var mesh in m_Meshes) Object.DestroyImmediate(mesh, true);
                if (m_Billboard != null) Object.DestroyImmediate(m_Billboard, true);
                foreach (var (_, material) in m_Materials) Object.DestroyImmediate(material, true);
                if (m_Wind != null) Object.DestroyImmediate(m_Wind, true);
            }

            internal LoadedFile File() =>
                SpeedTree8Imports.BuildLoadedFile(Root, m_Meshes, m_Billboard, m_Materials, m_Wind, m_Importer.FileIdType, hashMeshIds: true);

            static float ReadFloat(ReadOnlySpan<byte> buf, int offset) =>
                BinaryPrimitives.ReadSingleLittleEndian(buf.Slice(offset, 4));
        }
    }
}
