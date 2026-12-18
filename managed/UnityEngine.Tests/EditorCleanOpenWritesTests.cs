using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    /// <summary>
    /// Regression tests for clean project opens in the Editor:
    /// 1) Persistent <see cref="Material.SetFloat(int, float)"/> ignores 1-4 ULP cross-runtime
    ///    float32 evaluation drift (such as TextMeshPro ratio recomputation) so clean material
    ///    assets are not spuriously dirtied, while genuine edits and runtime materials still apply.
    /// 2) Offline <see cref="AssetDatabase"/> deletion + recreation reuses the deleted path's GUID
    ///    within the same session unless another live asset owns it (matching Unity 6000.0.71f1).
    /// </summary>
    public sealed class EditorCleanOpenWritesTests : IDisposable
    {
        static int s_ShaderIndex;
        readonly List<Object> m_Owned = new List<Object>();
        readonly List<string> m_TempDirs = new List<string>();

        public void Dispose()
        {
            foreach (var o in m_Owned)
            {
                if (o != null)
                {
                    EditorUtility.ClearDirty(o);
                    Object.DestroyImmediate(o);
                }
            }
            foreach (var dir in m_TempDirs)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        Shader MakeShader(string props)
        {
            var shader = ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/CleanOpen/S" + (++s_ShaderIndex) + "\" {\nProperties { "
                + props + " }\nSubShader { Pass { } } }");
            m_Owned.Add(shader);
            return shader;
        }

        [Fact]
        public void PersistentMaterialSetFloatIgnoresCrossRuntimeUlpDriftButDirtiesRealEdits()
        {
            var shader = MakeShader("_ScaleRatioC (\"ScaleRatioC\", Float) = 1 _ZeroProp (\"Zero\", Float) = 0");
            var mat = new Material(shader);
            m_Owned.Add(mat);

            float serialized = BitConverter.Int32BitsToSingle(0x3ee98fe3); // 0.456175894f
            mat.SetFloat("_ScaleRatioC", serialized);
            mat.SetFloat("_ZeroProp", 0f);
            mat.IsPersistentAsset = true;
            EditorUtility.ClearDirty(mat);
            Assert.False(EditorUtility.IsDirty(mat));

            // 2-ULP cross-runtime float drift (0x3ee98fe3 -> 0x3ee98fe5) must leave persistent
            // material clean and preserve the serialized value.
            float drifted2Ulp = BitConverter.Int32BitsToSingle(0x3ee98fe5);
            mat.SetFloat("_ScaleRatioC", drifted2Ulp);
            Assert.False(EditorUtility.IsDirty(mat));
            Assert.Equal(BitConverter.SingleToInt32Bits(serialized), BitConverter.SingleToInt32Bits(mat.GetFloat("_ScaleRatioC")));

            // Boundary: 4 ULPs still treated as evaluation drift.
            float drifted4Ulp = BitConverter.Int32BitsToSingle(0x3ee98fe7);
            mat.SetFloat("_ScaleRatioC", drifted4Ulp);
            Assert.False(EditorUtility.IsDirty(mat));

            // Control 1: 5 ULPs is outside tolerance and marks the persistent material dirty.
            float realSmallEdit = BitConverter.Int32BitsToSingle(0x3ee98fe8);
            mat.SetFloat("_ScaleRatioC", realSmallEdit);
            Assert.True(EditorUtility.IsDirty(mat));
            Assert.Equal(BitConverter.SingleToInt32Bits(realSmallEdit), BitConverter.SingleToInt32Bits(mat.GetFloat("_ScaleRatioC")));

            // Control 2: 0f -> tiny non-zero float always dirties.
            EditorUtility.ClearDirty(mat);
            mat.SetFloat("_ZeroProp", 1e-6f);
            Assert.True(EditorUtility.IsDirty(mat));
            Assert.Equal(1e-6f, mat.GetFloat("_ZeroProp"));

            // Control 3: sign flip, negative float >4 ULP, NaN/Infinity, and subnormals all dirty.
            EditorUtility.ClearDirty(mat);
            mat.SetFloat("_ScaleRatioC", -realSmallEdit);
            Assert.True(EditorUtility.IsDirty(mat));

            // Negative float within 2 ULPs stays clean; 5 ULPs dirties.
            float negSerialized = -serialized;
            mat.SetFloat("_ScaleRatioC", negSerialized);
            EditorUtility.ClearDirty(mat);
            float negDrifted2Ulp = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(negSerialized) + 2);
            mat.SetFloat("_ScaleRatioC", negDrifted2Ulp);
            Assert.False(EditorUtility.IsDirty(mat));
            float negEdit5Ulp = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(negSerialized) + 5);
            mat.SetFloat("_ScaleRatioC", negEdit5Ulp);
            Assert.True(EditorUtility.IsDirty(mat));

            // Subnormals are excluded from ULP drift suppression.
            mat.SetFloat("_ZeroProp", float.Epsilon);
            EditorUtility.ClearDirty(mat);
            mat.SetFloat("_ZeroProp", 3f * float.Epsilon);
            Assert.True(EditorUtility.IsDirty(mat));

            // NaN / Infinity are excluded from ULP drift suppression.
            mat.SetFloat("_ZeroProp", 1f);
            EditorUtility.ClearDirty(mat);
            mat.SetFloat("_ZeroProp", float.PositiveInfinity);
            Assert.True(EditorUtility.IsDirty(mat));
            EditorUtility.ClearDirty(mat);
            mat.SetFloat("_ZeroProp", float.NaN);
            Assert.True(EditorUtility.IsDirty(mat));

            // Control 4: setting a new property not previously stored always dirties.
            EditorUtility.ClearDirty(mat);
            mat.SetFloat("_AddedProp", 0.5f);
            Assert.True(EditorUtility.IsDirty(mat));

            // Control 5: non-persistent runtime materials keep exact bit-for-bit float writes.
            var runtimeMat = new Material(shader);
            m_Owned.Add(runtimeMat);
            runtimeMat.SetFloat("_ScaleRatioC", serialized);
            runtimeMat.SetFloat("_ScaleRatioC", drifted2Ulp);
            Assert.Equal(BitConverter.SingleToInt32Bits(drifted2Ulp), BitConverter.SingleToInt32Bits(runtimeMat.GetFloat("_ScaleRatioC")));
        }

        [Fact]
        public void OfflineDeleteAndRecreateReusesSessionGuidWhenUnclaimed()
        {
            var prevRoot = ProjectInfo.ProjectPath;
            var prevAssets = ProjectInfo.AssetsPath;
            string suffix = Guid.NewGuid().ToString("N");
            string root = Path.Combine(Path.GetTempPath(), "unbound-clean-open-guid-" + suffix);
            m_TempDirs.Add(root);
            string folderName = "Mod_" + suffix;
            string assets = Path.Combine(root, "Assets");
            Directory.CreateDirectory(Path.Combine(assets, folderName));

            const string fileGuid = "1234567890abcdef1234567890abcdef";
            string assetNotePath = $"Assets/{folderName}/note.txt";
            string assetOtherPath = $"Assets/{folderName}/other.txt";
            string filePath = Path.Combine(assets, folderName, "note.txt");
            File.WriteAllText(filePath, "v1\n");
            File.WriteAllText(filePath + ".meta",
                $"fileFormatVersion: 2\nguid: {fileGuid}\nTextScriptImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
            File.WriteAllText(Path.Combine(assets, folderName + ".meta"),
                "fileFormatVersion: 2\nguid: fedcba0987654321fedcba0987654321\nfolderAsset: yes\nDefaultImporter:\n  externalObjects: {}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");

            try
            {
                ProjectInfo.ProjectPath = root;
                ProjectInfo.AssetsPath = assets;
                AssetDatabase.Invalidate();

                Assert.Equal(fileGuid, AssetDatabase.AssetPathToGUID(assetNotePath));
                Assert.True(AssetDatabase.DeleteAsset(assetNotePath));

                // Recreate without .meta and import -> must reuse the deleted path's GUID.
                File.WriteAllText(filePath, "v2\n");
                AssetDatabase.ImportAsset(assetNotePath);
                Assert.Equal(fileGuid, AssetDatabase.AssetPathToGUID(assetNotePath));

                // Control: if another asset claims that GUID while the original is deleted,
                // recreating the original allocates a fresh GUID even after Invalidate().
                Assert.True(AssetDatabase.DeleteAsset(assetNotePath));
                string otherPath = Path.Combine(assets, folderName, "other.txt");
                File.WriteAllText(otherPath, "moved\n");
                File.WriteAllText(otherPath + ".meta",
                    $"fileFormatVersion: 2\nguid: {fileGuid}\nTextScriptImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
                AssetDatabase.Invalidate();
                AssetDatabase.ImportAsset(assetOtherPath);
                Assert.Equal(fileGuid, AssetDatabase.AssetPathToGUID(assetOtherPath));

                File.WriteAllText(filePath, "v3\n");
                AssetDatabase.ImportAsset(assetNotePath);
                string newGuid = AssetDatabase.AssetPathToGUID(assetNotePath);
                Assert.False(string.IsNullOrEmpty(newGuid));
                Assert.NotEqual(fileGuid, newGuid);
            }
            finally
            {
                AssetDatabase.Invalidate();
                ProjectInfo.ProjectPath = prevRoot;
                ProjectInfo.AssetsPath = prevAssets;
            }
        }
    }
}
