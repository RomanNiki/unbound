using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    /// <summary>What a session's start imports (tests/projects/firstimport): every asset without a
    /// record, then what changed since; OnPostprocessAllAssets dispatched and ordered as Unity's own
    /// C# does.</summary>
    [Collection("EditorState")]
    public class ProjectImportsTests : IDisposable
    {
        readonly string m_Root = Path.Combine(Path.GetTempPath(), "unbound-imports-" + Guid.NewGuid().ToString("N"));
        string Record => Path.Combine(m_Root, ProjectInfo.UnboundFolder, ProjectImports.RecordFile);
        string LegacyRecord => Path.Combine(m_Root, ProjectInfo.UnboundFolder, ProjectImports.LegacyRecordFile);

        public ProjectImportsTests()
        {
            Directory.CreateDirectory(Path.Combine(m_Root, "Assets", "M"));
            Write("Assets/M.meta", "guid: f0\n");
            Write("Assets/M/A.mat", "a");
            Write("Assets/M/A.mat.meta", "guid: a1\n");
            Write("Assets/M/B.mat", "b");
            Write("Assets/M/B.mat.meta", "guid: b1\n");
            Write("Assets/M/C.mat", "c");
            Write("Assets/M/C.mat.meta", "guid: c1\n");
        }

        public void Dispose()
        {
            try { Directory.Delete(m_Root, true); } catch (IOException) { }
        }

        void Write(string path, string text) => File.WriteAllText(Path.Combine(m_Root, path), text);

        List<ProjectImports.Asset> Assets(params (string Path, string Guid)[] assets) =>
            assets.Select(a => new ProjectImports.Asset(a.Path, a.Guid, Path.Combine(m_Root, a.Path))).ToList();

        List<ProjectImports.Asset> Initial() => Assets(("Assets", ""), ("Assets/M", "f0"), ("Assets/M/A.mat", "a1"), ("Assets/M/B.mat", "b1"), ("Assets/M/C.mat", "c1"));

        ProjectImports.Changes Scan(List<ProjectImports.Asset> assets)
        {
            var changes = ProjectImports.Scan(assets, Record, out var now);
            ProjectImports.Save(Record, now);
            return changes;
        }

        [Fact]
        public void WithoutARecordEveryAssetIsImportedThenNothingWhenNothingChanged()
        {
            var first = Scan(Initial());
            Assert.True(first.First);
            Assert.Equal(new[] { "Assets", "Assets/M", "Assets/M/A.mat", "Assets/M/B.mat", "Assets/M/C.mat" }, first.Imported);
            var second = Scan(Initial());
            Assert.False(second.First);
            Assert.Empty(second.Imported);
            Assert.Empty(second.Deleted);
            Assert.Empty(second.Moved);
        }

        [Fact]
        public void ChangedContentOrMetaNewDeletedAndMovedAssetsAreListedAndATouchIsNot()
        {
            Scan(Initial());
            Write("Assets/M/A.mat", "a2");                                   // content
            Write("Assets/M/B.mat.meta", "guid: b1\nlabels:\n- X\n");       // .meta only
            var touched = Path.Combine(m_Root, "Assets/M/C.mat");          // time only
            File.SetLastWriteTimeUtc(touched, File.GetLastWriteTimeUtc(touched).AddSeconds(10));
            Write("Assets/M/D.mat", "d");                                   // new
            Directory.CreateDirectory(Path.Combine(m_Root, "Assets/N"));     // new folder, B moved into it
            File.Move(Path.Combine(m_Root, "Assets/M/B.mat"), Path.Combine(m_Root, "Assets/N/B.mat"));
            File.Move(Path.Combine(m_Root, "Assets/M/B.mat.meta"), Path.Combine(m_Root, "Assets/N/B.mat.meta"));
            File.Delete(Path.Combine(m_Root, "Assets/M/A.mat"));             // A deleted after all
            Write("Assets/M/E.mat", "e");
            var changes = Scan(Assets(("Assets", ""), ("Assets/M", "f0"), ("Assets/M/C.mat", "c1"), ("Assets/M/D.mat", "d1"), ("Assets/M/E.mat", "e1"),
                ("Assets/N", "n1"), ("Assets/N/B.mat", "b1")));
            Assert.False(changes.First);
            // The moved asset's .meta changed too: moved, and imported.
            Assert.Equal(new[] { "Assets/M/D.mat", "Assets/M/E.mat", "Assets/N", "Assets/N/B.mat" }, changes.Imported);
            Assert.Equal(new[] { "Assets/M/A.mat" }, changes.Deleted);
            Assert.Equal(new[] { "Assets/N/B.mat" }, changes.Moved);
            Assert.Equal(new[] { "Assets/M/B.mat" }, changes.MovedFrom);
        }

        [Fact]
        public void AMovedAssetUnchangedIsMovedNotImported()
        {
            Scan(Initial());
            File.Move(Path.Combine(m_Root, "Assets/M/C.mat"), Path.Combine(m_Root, "Assets/C.mat"));
            File.Move(Path.Combine(m_Root, "Assets/M/C.mat.meta"), Path.Combine(m_Root, "Assets/C.mat.meta"));
            var changes = Scan(Assets(("Assets", ""), ("Assets/M", "f0"), ("Assets/M/A.mat", "a1"), ("Assets/M/B.mat", "b1"), ("Assets/C.mat", "c1")));
            Assert.Empty(changes.Imported);
            Assert.Empty(changes.Deleted);
            Assert.Equal(new[] { "Assets/C.mat" }, changes.Moved);
            Assert.Equal(new[] { "Assets/M/C.mat" }, changes.MovedFrom);
        }

        [Fact]
        public void TheSessionsEndRecordsOnlyWhatTheSessionWroteSoOutsideChangesAreImportedNext()
        {
            ProjectImports.Scan(Initial(), Record, out var start);
            ProjectImports.ResetForTests();
            ProjectImports.BaseForTests(start);
            try
            {
                // Unbound writes A and deletes C; outside the session B changes and D appears.
                Write("Assets/M/A.mat", "a written");
                ProjectImports.Wrote("Assets/M/A.mat");
                File.Delete(Path.Combine(m_Root, "Assets/M/C.mat"));
                File.Delete(Path.Combine(m_Root, "Assets/M/C.mat.meta"));
                ProjectImports.Wrote("Assets/M/C.mat.meta");
                Write("Assets/M/B.mat", "b changed outside");
                Write("Assets/M/D.mat", "d");
                // A folder the session made does not cover a file added to it from outside.
                ProjectImports.Wrote("Assets/M");
                var now = Assets(("Assets", ""), ("Assets/M", "f0"), ("Assets/M/A.mat", "a1"), ("Assets/M/B.mat", "b1"), ("Assets/M/D.mat", "d1"));
                ProjectImports.Settle(now, Record);
                var next = ProjectImports.Scan(now, Record, out _);
                Assert.Equal(new[] { "Assets/M/B.mat", "Assets/M/D.mat" }, next.Imported);
                Assert.Empty(next.Deleted);
            }
            finally { ProjectImports.ResetForTests(); }
        }

        [Fact]
        public void AFolderTheSessionDeletedOrMovedCoversWhatItHeldAndARefreshsImportsAreTheSessions()
        {
            Directory.CreateDirectory(Path.Combine(m_Root, "Assets/N"));
            Write("Assets/N.meta", "guid: n1\n");
            Write("Assets/N/E.mat", "e");
            Write("Assets/N/E.mat.meta", "guid: e1\n");
            var withN = Initial();
            withN.AddRange(Assets(("Assets/N", "n1"), ("Assets/N/E.mat", "e1")));
            ProjectImports.Scan(withN, Record, out var start);
            ProjectImports.ResetForTests();
            ProjectImports.BaseForTests(start);
            try
            {
                // The session deletes folder N (and so E); a refresh finds B changed outside and imports it.
                Directory.Delete(Path.Combine(m_Root, "Assets/N"), true);
                File.Delete(Path.Combine(m_Root, "Assets/N.meta"));
                ProjectImports.Wrote("Assets/N", tree: true);
                Write("Assets/M/B.mat", "b changed outside");
                AssetDatabase.ApplyRefresh("{\"assets\":[{\"path\":\"Assets/M/B.mat\",\"guid\":\"b1\"}]}");
                ProjectImports.Settle(Initial(), Record);
                var next = ProjectImports.Scan(Initial(), Record, out _);
                Assert.Empty(next.Imported);
                Assert.Empty(next.Deleted);
            }
            finally
            {
                ProjectImports.ResetForTests();
                AssetDatabase.Invalidate();
            }
        }

        /// <summary>A Refresh imports again what changed on disk since the session saw it (its file
        /// or its .meta), not a file only touched, not what the session wrote itself, and each change
        /// once (tests/projects/scenesave refresh-changes touch, text, meta).</summary>
        [Fact]
        public void TheSessionViewFindsFilesChangedOnDiskOnce()
        {
            ProjectImports.Scan(Initial(), Record, out var start);
            var before = ProjectInfo.ProjectPath;
            ProjectImports.ResetForTests();
            ProjectImports.SessionForTests(start);
            ProjectInfo.ProjectPath = m_Root;
            AssetDatabase.List("[{\"guid\":\"a1\",\"path\":\"Assets/M/A.mat\",\"kind\":\"yaml\"},{\"guid\":\"b1\",\"path\":\"Assets/M/B.mat\",\"kind\":\"yaml\"},"
                + "{\"guid\":\"c1\",\"path\":\"Assets/M/C.mat\",\"kind\":\"yaml\"}]");
            try
            {
                Assert.Empty(ProjectImports.ChangedSinceSeen());
                var b = Path.Combine(m_Root, "Assets/M/B.mat");
                File.SetLastWriteTimeUtc(b, File.GetLastWriteTimeUtc(b).AddMinutes(5));
                Write("Assets/M/C.mat", "c changed outside");
                // The session's own write, as an AssetDatabase write ends.
                Write("Assets/M/A.mat", "a saved");
                ProjectImports.Wrote("Assets/M/A.mat");
                ProjectImports.SeeWrites();
                Assert.Equal(new[] { "Assets/M/C.mat" }, ProjectImports.ChangedSinceSeen());
                Assert.Empty(ProjectImports.ChangedSinceSeen());
                // A .meta edited outside, then one asset asked about alone (ImportAsset).
                Write("Assets/M/B.mat.meta", "guid: b1\nNativeFormatImporter:\n  mainObjectFileID: 0\n");
                Assert.Equal(new[] { "Assets/M/B.mat" }, ProjectImports.ChangedSinceSeen());
                Write("Assets/M/A.mat", "a changed outside");
                Assert.True(ProjectImports.ChangedSinceSeen("Assets/M/A.mat"));
                Assert.False(ProjectImports.ChangedSinceSeen("Assets/M/A.mat"));
                Assert.Empty(ProjectImports.ChangedSinceSeen());
            }
            finally
            {
                ProjectInfo.ProjectPath = before;
                ProjectImports.ResetForTests();
                AssetDatabase.Invalidate();
            }
        }

        /// <summary>Without a session view (no project) nothing is compared.</summary>
        [Fact]
        public void WithoutASessionViewNothingIsFound()
        {
            ProjectImports.ResetForTests();
            Assert.Empty(ProjectImports.ChangedSinceSeen());
            Assert.False(ProjectImports.ChangedSinceSeen("Assets/M/A.mat"));
        }

        sealed class GameData : ScriptableObject { }

        /// <summary>A loaded text asset takes a new import's content (the copy, destroyed next, the
        /// old one); what is kept in place: text assets, imported textures (not one a script made)
        /// materials, UI Toolkit documents and game scripts' objects, not the engine's other script
        /// objects (a style sheet) or meshes.</summary>
        [Fact]
        public void WhatTakesANewImportInPlace()
        {
            var kept = new TextAsset("notes");
            var copy = new TextAsset("changed notes");
            AssetDatabaseRuntime.SwapContent(copy, kept);
            Assert.Equal("changed notes", kept.text);
            Assert.Equal("notes", copy.text);
            Assert.True(AssetDatabaseRuntime.TakesContentInPlace(kept));
            var game = ScriptableObject.CreateInstance<GameData>();
            var engine = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            var sheet = ScriptableObject.CreateInstance<UnityEngine.UIElements.StyleSheet>();
            var theme = ScriptableObject.CreateInstance<UnityEngine.UIElements.ThemeStyleSheet>();
            var document = ScriptableObject.CreateInstance<UnityEngine.UIElements.VisualTreeAsset>();
            var texture = new Texture2D(4, 4);
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            var mesh = new Mesh();
            try
            {
                Assert.True(AssetDatabaseRuntime.TakesContentInPlace(game));
                Assert.False(AssetDatabaseRuntime.TakesContentInPlace(engine));
                Assert.Equal(Compat.UiToolkitScriptedImportersMeasured, AssetDatabaseRuntime.TakesContentInPlace(sheet));
                Assert.Equal(Compat.UiToolkitScriptedImportersMeasured, AssetDatabaseRuntime.TakesContentInPlace(theme));
                Assert.True(AssetDatabaseRuntime.TakesContentInPlace(document));
                Assert.False(AssetDatabaseRuntime.TakesContentInPlace(texture));
                Assert.True(AssetDatabaseRuntime.TakesContentInPlace(material));
                Assert.False(AssetDatabaseRuntime.TakesContentInPlace(mesh));
            }
            finally
            {
                foreach (var o in new Object[] { game, engine, sheet, theme, document, texture, material, mesh }) Object.DestroyImmediate(o);
            }
        }

        /// <summary>The overrides a changed document's new tree holds name the loaded document, not
        /// the copy destroyed after it takes the tree.</summary>
        [Fact]
        public void ADocumentsOverridesNameTheLoadedDocument()
        {
            const string text = "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:Template name=\"Row\" src=\"Row.uxml\" />"
                + "<ui:Instance template=\"Row\"><ui:AttributeOverrides element-name=\"x\" text=\"y\" /></ui:Instance></ui:UXML>\n";
            var kept = ScriptableObject.CreateInstance<UnityEngine.UIElements.VisualTreeAsset>();
            var copy = ScriptableObject.CreateInstance<UnityEngine.UIElements.VisualTreeAsset>();
            try
            {
                Unbound.UIElements.UxmlImporter.Import("Assets/Main.uxml", text, kept);
                Unbound.UIElements.UxmlImporter.Import("Assets/Main.uxml", text, copy);
                Unbound.UIElements.UxmlImporter.Adopt(kept, copy, "Assets/Main.uxml");
                var sources = new System.Collections.Generic.List<UnityEngine.UIElements.VisualTreeAsset>();
                void Visit(Unbound.UIElements.UxmlNode node)
                {
                    foreach (var o in node.Overrides ?? new System.Collections.Generic.List<Unbound.UIElements.UxmlAttributeOverride>()) sources.Add(o.Source);
                    foreach (var c in node.Children) Visit(c);
                }
                Visit(kept.m_UaRoot);
                Assert.NotEmpty(sources);
                Assert.All(sources, source => Assert.Same(kept, source));
            }
            finally
            {
                Object.DestroyImmediate(kept);
                Object.DestroyImmediate(copy);
            }
        }

        sealed class WarningCapture : ILogHandler
        {
            readonly ILogHandler m_Inner;
            readonly System.Collections.Generic.List<string> m_Warnings;

            internal WarningCapture(ILogHandler inner, System.Collections.Generic.List<string> warnings)
            {
                m_Inner = inner;
                m_Warnings = warnings;
            }

            public void LogFormat(LogType type, Object context, string format, params object[] args)
            {
                if (type == LogType.Warning) m_Warnings.Add(args == null || args.Length == 0 ? format : string.Format(format, args));
                m_Inner.LogFormat(type, context, format, args);
            }

            public void LogException(System.Exception exception, Object context) => m_Inner.LogException(exception, context);
        }

        /// <summary>A loaded UI Toolkit document takes its changed file's tree: a clone made after
        /// shows the new content, the copy the old (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/scenesave refresh-changes document.after).</summary>
        [Fact]
        public void ALoadedDocumentTakesItsNewTree()
        {
            const string path = "Assets/Doc.uxml";
            var kept = ScriptableObject.CreateInstance<UnityEngine.UIElements.VisualTreeAsset>();
            var copy = ScriptableObject.CreateInstance<UnityEngine.UIElements.VisualTreeAsset>();
            var shown = new GameObject("Shown").AddComponent<UnityEngine.UIElements.UIDocument>();
            var other = ScriptableObject.CreateInstance<UnityEngine.UIElements.VisualTreeAsset>();
            var cloned = new GameObject("Cloned").AddComponent<UnityEngine.UIElements.UIDocument>();
            // Unbound's diagnostics bypass Application.logMessageReceived: captured at the handler.
            var warnings = new System.Collections.Generic.List<string>();
            var logger = Debug.unityLogger;
            var previous = logger.logHandler;
            logger.logHandler = new WarningCapture(previous, warnings);
            try
            {
                Unbound.UIElements.UxmlImporter.Import(path, "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:Label text=\"first\" /></ui:UXML>\n", kept);
                Unbound.UIElements.UxmlImporter.Import(path, "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:Label text=\"second\" /></ui:UXML>\n", copy);
                shown.visualTreeAsset = kept;
                // Another document's panel with a clone of the changed one a script added.
                Unbound.UIElements.UxmlImporter.Import("Assets/Other.uxml", "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:Label text=\"other\" /></ui:UXML>\n", other);
                cloned.visualTreeAsset = other;
                Assert.NotNull(cloned.rootVisualElement);
                cloned.rootVisualElement.Add(kept.CloneTree());
                Assert.Null(AssetDatabaseRuntime.InPlaceRefusal(kept, copy));
                Unbound.UIElements.UxmlImporter.Adopt(kept, copy, path);
                Assert.Equal("second", UnityEngine.UIElements.UQueryExtensions.Q<UnityEngine.UIElements.Label>(kept.CloneTree()).text);
                Assert.Equal("first", UnityEngine.UIElements.UQueryExtensions.Q<UnityEngine.UIElements.Label>(copy.CloneTree()).text);
                // The document a UIDocument shows: its elements stay, with a warning.
                Assert.Contains(warnings, w => w.Contains(path + " changed on disk; the UIDocument of 'Shown' keeps the elements made from it"));
                Assert.Contains(warnings, w => w.Contains(path + " changed on disk; the UIDocument of 'Cloned' keeps the elements made from it"));
                // The file imported again unchanged (ImportAsset): the same tree, nothing said.
                warnings.Clear();
                Unbound.UIElements.UxmlImporter.Adopt(kept, copy, path, changed: false);
                Assert.Empty(warnings);
                Assert.Equal("first", UnityEngine.UIElements.UQueryExtensions.Q<UnityEngine.UIElements.Label>(kept.CloneTree()).text);
            }
            finally
            {
                logger.logHandler = previous;
                Object.DestroyImmediate(shown.gameObject);
                Object.DestroyImmediate(cloned.gameObject);
                Object.DestroyImmediate(other);
                Object.DestroyImmediate(kept);
                Object.DestroyImmediate(copy);
            }
        }

        /// <summary>A material variant, or one with locked properties, is not taken in place (the
        /// value copy would keep its old parent and overrides); a plain material is; an object the
        /// new import lacks or has as another type is not.</summary>
        [Fact]
        public void AMaterialVariantIsNotTakenInPlace()
        {
            var shader = Shader.Find("Hidden/InternalErrorShader");
            var plain = new Material(shader);
            var copy = new Material(shader);
            var parent = new Material(shader);
            var variant = new Material(shader) { parent = parent };
            var text = new TextAsset("notes");
            try
            {
                Assert.Null(AssetDatabaseRuntime.InPlaceRefusal(plain, copy));
                Assert.NotNull(AssetDatabaseRuntime.InPlaceRefusal(plain, variant));
                Assert.NotNull(AssetDatabaseRuntime.InPlaceRefusal(variant, copy));
                Assert.NotNull(AssetDatabaseRuntime.InPlaceRefusal(plain, null));
                Assert.NotNull(AssetDatabaseRuntime.InPlaceRefusal(plain, text));
                // A material that locks a property for its variants.
                parent.SetPropertyLock("_Color", true);
                Assert.NotNull(AssetDatabaseRuntime.InPlaceRefusal(parent, copy));
            }
            finally
            {
                foreach (var o in new Object[] { plain, copy, parent, variant, text }) Object.DestroyImmediate(o);
            }
        }

        /// <summary>ImportAsset of an asset changed on disk between StartAssetEditing and
        /// StopAssetEditing imports and reports it at the last StopAssetEditing, not before
        /// (Scripting API 6000.0, AssetDatabase.StartAssetEditing).</summary>
        [Fact]
        public void AChangedAssetImportedWhileEditingIsImportedAtTheLastStop()
        {
            ProjectImports.Scan(Initial(), Record, out var start);
            var before = ProjectInfo.ProjectPath;
            ProjectImports.ResetForTests();
            ProjectImports.SessionForTests(start);
            ProjectInfo.ProjectPath = m_Root;
            AssetDatabase.List("[{\"guid\":\"c1\",\"path\":\"Assets/M/C.mat\",\"kind\":\"yaml\"}]");
            var reports = new List<string>();
            using var capture = SessionImports.ReportsForTests((imported, deleted, moved, from) => reports.Add(string.Join(",", imported)));
            try
            {
                AssetDatabase.StartAssetEditing();
                AssetDatabase.StartAssetEditing();
                Write("Assets/M/C.mat", "c changed outside");
                AssetDatabase.ImportAsset("Assets/M/C.mat");
                AssetDatabase.StopAssetEditing();
                Assert.Empty(reports);
                Assert.Equal(1, AssetDatabase.PendingReimportCount);
                AssetDatabase.StopAssetEditing();
                Assert.Equal(0, AssetDatabase.PendingReimportCount);
                Assert.Equal(new[] { "Assets/M/C.mat" }, reports);
                // Seen now: a Refresh finds nothing more.
                Assert.Empty(ProjectImports.ChangedSinceSeen());
            }
            finally
            {
                while (AssetDatabase.Editing) AssetDatabase.StopAssetEditing();
                ProjectInfo.ProjectPath = before;
                ProjectImports.ResetForTests();
                AssetDatabase.Invalidate();
            }
        }

        [Fact]
        public void AForcedImportOfAnUnloadedAssetIsTheSessionsImport()
        {
            ProjectImports.Scan(Initial(), Record, out var start);
            ProjectImports.ResetForTests();
            ProjectImports.BaseForTests(start);
            var logs = new LogCapture();
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = logs;
            try
            {
                AssetDatabase.List("[{\"guid\":\"c1\",\"path\":\"Assets/M/C.mat\",\"kind\":\"yaml\"}]");
                // Changed outside, then imported by a tool in a different spelling of its path.
                Write("Assets/M/C.mat", "c changed outside");
                AssetDatabase.ImportAsset("assets/m/c.mat", ImportAssetOptions.ForceUpdate);
                ProjectImports.Settle(Initial(), Record);
                Assert.Empty(ProjectImports.Scan(Initial(), Record, out _).Imported);
            }
            finally
            {
                Debug.unityLogger.logHandler = previous;
                ProjectImports.ResetForTests();
                AssetDatabase.Invalidate();
            }
        }

        [Fact]
        public void AForcedImportOfAV2SpriteAtlasIsTheSessionsImport()
        {
            Write("Assets/M/S.spriteatlasv2", "s");
            Write("Assets/M/S.spriteatlasv2.meta", "guid: s1\n");
            var assets = Initial();
            assets.AddRange(Assets(("Assets/M/S.spriteatlasv2", "f1a5c0de0000000000000000000000c7")));
            ProjectImports.Scan(assets, Record, out var start);
            ProjectImports.ResetForTests();
            ProjectImports.BaseForTests(start);
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = new LogCapture();
            try
            {
                AssetDatabase.List("[{\"guid\":\"f1a5c0de0000000000000000000000c7\",\"path\":\"Assets/M/S.spriteatlasv2\",\"kind\":\"yaml\"}]");
                Write("Assets/M/S.spriteatlasv2", "s changed outside");
                AssetDatabase.ImportAsset("assets/m/s.spriteatlasv2", ImportAssetOptions.ForceUpdate);
                ProjectImports.Settle(assets, Record);
                Assert.Empty(ProjectImports.Scan(assets, Record, out _).Imported);
            }
            finally
            {
                Debug.unityLogger.logHandler = previous;
                ProjectImports.ResetForTests();
                AssetDatabase.Invalidate();
            }
        }

        static void RewriteCrc32(byte[] data)
        {
            uint crc = ~ProjectImports.UpdateCrc32(0xFFFFFFFFu, data.AsSpan(0, data.Length - 4));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(data.Length - 4, 4), crc);
        }

        [Fact]
        public void ARecordOfAnotherFormatIsAFirstOpen()
        {
            Scan(Initial());
            // Wrong format version with a valid CRC-32 footer exercises the version check itself.
            var bytes = File.ReadAllBytes(Record);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8, 4), ProjectImports.FormatVersion + 1);
            RewriteCrc32(bytes);
            File.WriteAllBytes(Record, bytes);
            var changes = Scan(Initial());
            Assert.True(changes.First);
            Assert.Equal(5, changes.Imported.Length);
            // Non-binary garbage -> treated as first open without throwing.
            File.WriteAllText(Record, "not binary");
            Assert.True(Scan(Initial()).First);
        }

        [Fact]
        public void BinaryRecordRoundTripsAllEntryVariantsAndPrefixCompressedPaths()
        {
            var shaA = new byte[32];
            var shaB = new byte[32];
            for (int i = 0; i < 32; i++) { shaA[i] = (byte)(i * 7 + 1); shaB[i] = (byte)(255 - i * 3); }

            var expected = new List<ProjectImports.Entry>
            {
                new ProjectImports.Entry
                {
                    Path = "Assets",
                    Guid = "",
                    Size = 0,
                    Time = 0,
                    Hash = ProjectImports.ContentHash.Folder,
                    MetaSize = -1,
                    MetaTime = 0,
                    MetaHash = ProjectImports.ContentHash.Empty,
                },
                new ProjectImports.Entry
                {
                    Path = "Assets/Art/Hero_日本語/Diffuse.png",
                    Guid = "0123456789abcdef0123456789abcdef",
                    Size = 1234567890123L,
                    Time = 638600000123456789L,
                    Hash = ProjectImports.ContentHash.FromSha256(shaA),
                    MetaSize = 420,
                    MetaTime = 638600000999999999L,
                    MetaHash = ProjectImports.ContentHash.FromSha256(shaB),
                },
                new ProjectImports.Entry
                {
                    Path = "Assets/Art/Hero_日本語/Normal.png",
                    Guid = "FEDCBA9876543210FEDCBA9876543210",
                    Size = -1,
                    Time = 0,
                    Hash = ProjectImports.ContentHash.Unreadable,
                    MetaSize = 0,
                    MetaTime = -42,
                    MetaHash = new ProjectImports.ContentHash("custom-tag"),
                },
                new ProjectImports.Entry
                {
                    Path = "Assets/Mixed/Case.mat",
                    Guid = "aAbBcCdDeEfF00112233445566778899",
                    Size = 1,
                    Time = 1,
                    Hash = ProjectImports.ContentHash.Empty,
                    MetaSize = 2,
                    MetaTime = 3,
                    MetaHash = ProjectImports.ContentHash.Folder,
                },
                new ProjectImports.Entry
                {
                    Path = "Assets/Art/語/a.png",
                    Guid = "11111111111111111111111111111111",
                    Size = 10,
                    Time = 100,
                    Hash = ProjectImports.ContentHash.FromSha256(shaA),
                    MetaSize = 20,
                    MetaTime = 200,
                    MetaHash = ProjectImports.ContentHash.FromSha256(shaB),
                },
                new ProjectImports.Entry
                {
                    // '語' (E8 AA 9E) and '読' (E8 AA AD) share two UTF-8 lead bytes, exercising partial-codepoint prefix compression.
                    Path = "Assets/Art/読/b.png",
                    Guid = "22222222222222222222222222222222",
                    Size = 11,
                    Time = 101,
                    Hash = ProjectImports.ContentHash.FromSha256(shaB),
                    MetaSize = 21,
                    MetaTime = 201,
                    MetaHash = ProjectImports.ContentHash.FromSha256(shaA),
                },
                new ProjectImports.Entry
                {
                    Path = "Packages/com.example.pkg/non-hex-guid.asset",
                    Guid = "short-guid-xyz",
                    Size = 0,
                    Time = long.MaxValue,
                    Hash = ProjectImports.ContentHash.FromSha256(shaB),
                    MetaSize = long.MinValue + 1,
                    MetaTime = long.MinValue,
                    MetaHash = ProjectImports.ContentHash.Unreadable,
                },
                new ProjectImports.Entry
                {
                    Path = "Packages/com.example.pkg/blake3-hashed.asset",
                    Guid = "33333333333333333333333333333333",
                    Size = 4096,
                    Time = 638600000123456789L,
                    Hash = ProjectImports.ContentHash.FromBlake3(shaA),
                    MetaSize = 128,
                    MetaTime = 638600000999999999L,
                    MetaHash = ProjectImports.ContentHash.FromBlake3(shaB),
                },
            };

            Assert.NotEqual(ProjectImports.ContentHash.FromSha256(shaA), ProjectImports.ContentHash.FromBlake3(shaA));

            ProjectImports.Save(Record, expected);
            var loaded = ProjectImports.Load(Record);
            Assert.NotNull(loaded);
            Assert.Equal(expected.Count, loaded.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.Equal(expected[i].Path, loaded[i].Path);
                Assert.Equal(expected[i].Guid, loaded[i].Guid);
                Assert.Equal(expected[i].Size, loaded[i].Size);
                Assert.Equal(expected[i].Time, loaded[i].Time);
                Assert.Equal(expected[i].Hash, loaded[i].Hash);
                Assert.Equal(expected[i].MetaSize, loaded[i].MetaSize);
                Assert.Equal(expected[i].MetaTime, loaded[i].MetaTime);
                Assert.Equal(expected[i].MetaHash, loaded[i].MetaHash);
            }

            // Empty entry list also round-trips cleanly.
            ProjectImports.Save(Record, new List<ProjectImports.Entry>());
            var emptyLoaded = ProjectImports.Load(Record);
            Assert.NotNull(emptyLoaded);
            Assert.Empty(emptyLoaded);
        }

        [Fact]
        public void TruncatedAndCorruptBinaryRecordsRecoverCleanlyAsFirstOpen()
        {
            Scan(Initial());
            var valid = File.ReadAllBytes(Record);
            Assert.True(valid.Length > 40);

            // Truncation at header, middle, and footer offsets.
            foreach (int cut in new[] { 0, 4, 19, 20, 23, valid.Length / 2, valid.Length - 5, valid.Length - 1 })
            {
                File.WriteAllBytes(Record, valid.AsSpan(0, cut).ToArray());
                Assert.Null(ProjectImports.Load(Record));
            }

            // Single-bit flip in magic, payload, and CRC footer.
            foreach (int pos in new[] { 0, 10, 16, valid.Length / 2, valid.Length - 1 })
            {
                var flipped = (byte[])valid.Clone();
                flipped[pos] ^= 0x01;
                File.WriteAllBytes(Record, flipped);
                Assert.Null(ProjectImports.Load(Record));
            }

            // Trailing garbage breaks exact-EOF / CRC check.
            var withTrailing = new byte[valid.Length + 1];
            Buffer.BlockCopy(valid, 0, withTrailing, 0, valid.Length);
            withTrailing[^1] = 0x42;
            File.WriteAllBytes(Record, withTrailing);
            Assert.Null(ProjectImports.Load(Record));

            // Forged huge entry count with a valid CRC-32 exercises the anti-OOM count guard directly.
            var forgedCount = (byte[])valid.Clone();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(forgedCount.AsSpan(12, 4), int.MaxValue);
            RewriteCrc32(forgedCount);
            File.WriteAllBytes(Record, forgedCount);
            Assert.Null(ProjectImports.Load(Record));

            // Non-zero reserved flags with a valid CRC-32 are also rejected cleanly.
            var badFlags = (byte[])valid.Clone();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badFlags.AsSpan(16, 4), 1u);
            RewriteCrc32(badFlags);
            File.WriteAllBytes(Record, badFlags);
            Assert.Null(ProjectImports.Load(Record));

            // Scanning over a corrupt file rebuilds cleanly as First = true.
            var rebuilt = Scan(Initial());
            Assert.True(rebuilt.First);
            Assert.Equal(5, rebuilt.Imported.Length);
            Assert.False(Scan(Initial()).First);
        }

        [Fact]
        public void BinarySaveWritesAtomicallyWithoutLeavingTemporaryFiles()
        {
            Scan(Initial());
            var dir = Path.GetDirectoryName(Record);
            Assert.True(File.Exists(Record));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

            // Second atomic overwrite replaces the file cleanly with no leftover temps.
            Write("Assets/M/A.mat", "updated");
            var changes = Scan(Initial());
            Assert.False(changes.First);
            Assert.Equal(new[] { "Assets/M/A.mat" }, changes.Imported);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }

        [Fact]
        public void LegacyJsonRecordMigratesCleanlyWhenBinaryRecordIsAbsent()
        {
            // Capture real disk hashes by scanning once, then emit a legacy format-1 JSON file and delete the binary file.
            ProjectImports.Scan(Initial(), Record, out var entries);
            Directory.CreateDirectory(Path.GetDirectoryName(LegacyRecord));
            var legacyAssets = entries.Select(e =>
            {
                static string ToLegacyHash(ProjectImports.ContentHash h)
                {
                    if (h.Kind == ProjectImports.ContentHashKind.Empty) return "";
                    if (h.Kind == ProjectImports.ContentHashKind.Folder) return "folder";
                    if (h.Kind == ProjectImports.ContentHashKind.Unreadable) return "unreadable";
                    if (h.Kind == ProjectImports.ContentHashKind.Sha256)
                    {
                        var buf = new byte[32];
                        h.WriteSha256(buf);
                        return Convert.ToHexString(buf);
                    }
                    return h.OtherText;
                }
                return new
                {
                    e.Path,
                    e.Guid,
                    e.Size,
                    e.Time,
                    Hash = ToLegacyHash(e.Hash),
                    e.MetaSize,
                    e.MetaTime,
                    MetaHash = ToLegacyHash(e.MetaHash),
                };
            }).ToList();
            File.WriteAllText(LegacyRecord, System.Text.Json.JsonSerializer.Serialize(new { Format = 1, Assets = legacyAssets }));
            Assert.False(File.Exists(Record));

            // Scanning without ImportRecord.bin reads legacy ImportRecord.json seamlessly and requests rewrite (matchesDisk=false).
            var migrated = ProjectImports.Scan(Initial(), Record, out var now, out var matchesDisk);
            Assert.False(migrated.First);
            Assert.Empty(migrated.Imported);
            Assert.Empty(migrated.Deleted);
            Assert.Empty(migrated.Moved);
            Assert.False(matchesDisk);

            // Once saved as binary, subsequent scan matches disk directly.
            ProjectImports.Save(Record, now);
            var next = ProjectImports.Scan(Initial(), Record, out _, out matchesDisk);
            Assert.False(next.First);
            Assert.Empty(next.Imported);
            Assert.True(matchesDisk);

            // If the binary record exists but is corrupt, do NOT fall back to a stale legacy JSON file.
            File.WriteAllText(Record, "corrupt");
            Assert.True(ProjectImports.Scan(Initial(), Record, out _).First);
        }

        [Fact]
        public void ASettingsFileWithoutMetaIsListedWhenItChanges()
        {
            Directory.CreateDirectory(Path.Combine(m_Root, "ProjectSettings"));
            Write("ProjectSettings/TagManager.asset", "tags: []\n");
            var assets = Initial();
            assets.AddRange(Assets(("ProjectSettings/TagManager.asset", "")));
            Assert.Contains("ProjectSettings/TagManager.asset", Scan(assets).Imported);
            Assert.Empty(Scan(assets).Imported);
            Write("ProjectSettings/TagManager.asset", "tags:\n- ProbeTag\n");
            Assert.Equal(new[] { "ProjectSettings/TagManager.asset" }, Scan(assets).Imported);
        }

        // ---------------------------------------------------------------- dispatch and order

        static readonly List<string> s_Calls = new List<string>();

        sealed class Five : AssetPostprocessor
        {
            static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom, bool didDomainReload) =>
                s_Calls.Add($"Five {string.Join(",", imported)} {string.Join(",", deleted)} {string.Join(",", moved)}<-{string.Join(",", movedFrom)} {didDomainReload}");
        }

        sealed class Four : AssetPostprocessor
        {
            static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom) =>
                s_Calls.Add($"Four {string.Join(",", imported)} {string.Join(",", deleted)}");
        }

        // Both forms: Unity's C# takes the four-argument one.
        sealed class Both : AssetPostprocessor
        {
            static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom) => s_Calls.Add("Both four");
            static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom, bool didDomainReload) => s_Calls.Add("Both five");
        }

        static List<System.Reflection.MethodInfo> Methods(params Type[] types) =>
            types.Select(t => t.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                .Where(m => m.Name == "OnPostprocessAllAssets").OrderBy(m => m.GetParameters().Length).First()).ToList();

        static IEnumerable<string> Ours() => s_Calls.Where(c => c.StartsWith("Five") || c.StartsWith("Four") || c.StartsWith("Both"));

        [Fact]
        public void TheFourArgumentFormIsCalledOnlyWhenAListHoldsAnAsset()
        {
            var callbacks = Methods(typeof(Five), typeof(Four));
            s_Calls.Clear();
            AssetPostprocessing.Dispatch(callbacks, new ProjectImports.Changes(), null);
            Assert.Equal(new[] { "Five   <- True" }, Ours());
            s_Calls.Clear();
            AssetPostprocessing.Dispatch(callbacks, new ProjectImports.Changes { Deleted = new[] { "Assets/Gone.mat" } }, null);
            Assert.Equal(new[] { "Five  Assets/Gone.mat <- True", "Four  Assets/Gone.mat" }, Ours());
            s_Calls.Clear();
            // The start's lists and the imports asked for while the domain loaded, once each.
            AssetPostprocessing.Dispatch(callbacks, new ProjectImports.Changes { Imported = new[] { "Assets/A.mat" }, Moved = new[] { "Assets/N/B.mat" }, MovedFrom = new[] { "Assets/B.mat" } },
                new[] { "Assets/A.mat", "Assets/Sprite.png" });
            Assert.Equal(new[] { "Five Assets/A.mat,Assets/Sprite.png  Assets/N/B.mat<-Assets/B.mat True", "Four Assets/A.mat,Assets/Sprite.png " }, Ours());
        }

        [Fact]
        public void AClassWithBothFormsIsGivenTheFourArgumentOne()
        {
            s_Calls.Clear();
            AssetPostprocessing.ImportedAssets(typeof(ProjectImportsTests).Assembly, new[] { "Assets/X.mat" });
            Assert.Contains("Both four", s_Calls);
            Assert.DoesNotContain("Both five", s_Calls);
        }

        static class Root1 { static void OnPostprocessAllAssets(string[] i, string[] d, string[] m, string[] f) => s_Calls.Add("Root1"); }
        static class Root2 { static void OnPostprocessAllAssets(string[] i, string[] d, string[] m, string[] f) => s_Calls.Add("Root2"); }
        static class Root3 { static void OnPostprocessAllAssets(string[] i, string[] d, string[] m, string[] f) => s_Calls.Add("Root3"); }

        // Ordering only reads the methods: these are no postprocessors, so other tests' dispatches
        // over this assembly do not call them. Follows the first root: Kahn's algorithm runs it
        // after every root.
        static class After1
        {
            [UnityEditor.Callbacks.RunAfterClass(typeof(Root1))]
            static void OnPostprocessAllAssets(string[] i, string[] d, string[] m, string[] f) => s_Calls.Add("After1");
        }

        static class lowercase { static void OnPostprocessAllAssets(string[] i, string[] d, string[] m, string[] f) => s_Calls.Add("lowercase"); }

        [Fact]
        public void CallbacksRunBreadthFirstAfterTheRootsInACulturesNameOrder()
        {
            s_Calls.Clear();
            var ordered = AssetPostprocessing.Ordered(Methods(typeof(After1), typeof(Root3), typeof(lowercase), typeof(Root1), typeof(Root2)));
            Assert.Equal(new[] { "lowercase", "Root1", "Root2", "Root3", "After1" }, ordered.Select(m => m.DeclaringType.Name));
        }

        static class CycleA
        {
            [UnityEditor.Callbacks.RunAfterClass(typeof(CycleB))]
            static void OnPostprocessAllAssets(string[] i, string[] d, string[] m, string[] f) => s_Calls.Add("CycleA");
        }

        static class CycleB
        {
            [UnityEditor.Callbacks.RunAfterClass(typeof(CycleA))]
            static void OnPostprocessAllAssets(string[] i, string[] d, string[] m, string[] f) => s_Calls.Add("CycleB");
        }

        [Fact]
        public void CallbacksInACycleAreNotCalledWithUnitysError()
        {
            var logs = new LogCapture();
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = logs;
            try
            {
                var ordered = AssetPostprocessing.Ordered(Methods(typeof(CycleA), typeof(Root1), typeof(CycleB)));
                Assert.Equal(new[] { "Root1" }, ordered.Select(m => m.DeclaringType.Name));
                // The same callbacks again: ordered once, reported once.
                Assert.Equal(new[] { "Root1" }, AssetPostprocessing.Ordered(Methods(typeof(CycleA), typeof(Root1), typeof(CycleB))).Select(m => m.DeclaringType.Name));
            }
            finally { Debug.unityLogger.logHandler = previous; }
            var prefix = typeof(ProjectImportsTests).FullName + "+";
            Assert.Equal(new[] { "Error: Found cycles in callback dependency graph for OnPostprocessAllAssets.\nThe following nodes could not be added:\n"
                + prefix + "CycleA\n-" + prefix + "CycleB\n--<color=red>" + prefix + "CycleA</color>\n" }, logs.Lines.Select(l => l.Replace("\r\n", "\n")));
        }

        sealed class Data : ScriptableObject { }

        [Fact]
        public void TheFirstOpenWritesWhatTheDispatchDirtiedNotWhatWasDirtyBeforeOrByItsLoad()
        {
            var before = ScriptableObject.CreateInstance<Data>();
            before.name = "DirtyBefore";
            var kept = ScriptableObject.CreateInstance<Data>();
            kept.name = "Edited";
            EditorUtility.SetDirty(before);
            Data loaded = null, edited = null, added = null, upgraded = null;
            try
            {
                var files = EditorInitialization.ChangedDuring(() =>
                {
                    // A load that dirties its own object (OnEnable calling SetDirty), then read whole.
                    loaded = ScriptableObject.CreateInstance<Data>();
                    loaded.name = "DirtiedByItsLoad";
                    EditorUtility.SetDirty(loaded);
                    var file = new LoadedFile();
                    file.Objects[11400000] = loaded;
                    AssetDatabaseRuntime.FileRead?.Invoke(file);
                    // A loaded asset a postprocessor edits, and a new object it adds to an asset.
                    edited = kept;
                    EditorUtility.SetDirty(edited);
                    added = ScriptableObject.CreateInstance<Data>();
                    added.name = "Added";
                    EditorUtility.SetDirty(added);
                    // Read during the call, then edited (a pipeline's material upgrade): a change.
                    upgraded = ScriptableObject.CreateInstance<Data>();
                    upgraded.name = "Upgraded";
                    var read = new LoadedFile();
                    read.Objects[11400000] = upgraded;
                    AssetDatabaseRuntime.FileRead?.Invoke(read);
                    EditorUtility.SetDirty(upgraded);
                }, o => o is Data ? o.name : null);
                Assert.Equal(new[] { "Added", "Edited", "Upgraded" }, files.OrderBy(f => f, StringComparer.Ordinal));
            }
            finally
            {
                foreach (var o in new Object[] { before, kept, loaded, added, upgraded })
                    if (o != null) { EditorUtility.ClearDirty(o); Object.DestroyImmediate(o); }
            }
        }

        [Fact]
        public void TheStartRunsInEditModeWhilePlayModeIsBeingEntered()
        {
            bool playing = true, changing = true;
            EditorSession.BeginEnteringPlayMode();
            try
            {
                Assert.True(EditorApplication.isPlayingOrWillChangePlaymode);
                EditorSession.AsEditMode(() =>
                {
                    playing = EditorApplication.isPlaying;
                    changing = EditorApplication.isPlayingOrWillChangePlaymode;
                    // A request to enter Play mode now is the entry under way.
                    EditorApplication.isPlaying = true;
                });
                Assert.False(playing);
                Assert.False(changing);
                Assert.True(EditorApplication.isPlayingOrWillChangePlaymode);
            }
            finally { EditorSession.EndEnteringPlayMode(); }
            Assert.True(EditorApplication.isPlaying);
            Assert.False(EditorSession.WillChange);
        }

        [Fact]
        public void AFoldersMainTypeIsAnsweredWithoutLoadingIt()
        {
            AssetDatabase.List("[{\"guid\":\"f1a5c0de0000000000000000000000f1\",\"path\":\"Assets/Folder\",\"kind\":\"folder\"}]");
            try
            {
                Assert.Equal(typeof(DefaultAsset), AssetDatabase.GetMainAssetTypeAtPath("Assets/Folder"));
                Assert.False(AssetDatabase.IsMainAssetAtPathLoaded("Assets/Folder"));
                Assert.Null(AssetDatabase.GetMainAssetTypeAtPath("Assets/Missing"));
            }
            finally { AssetDatabase.Invalidate(); }
        }

        [Fact]
        public void UnloadedTexturesAndYamlAssetsAnswerMainTypeWithoutLoading()
        {
            const string gCube = "a0000000000000000000000000000001";
            const string gArr = "a0000000000000000000000000000002";
            const string gVol = "a0000000000000000000000000000003";
            const string gCorrupt = "a0000000000000000000000000000004";
            const string gCrt = "a0000000000000000000000000000005";
            const string gSkin = "a0000000000000000000000000000006";
            const string gGi = "a0000000000000000000000000000007";
            const string gLightData = "a0000000000000000000000000000008";
            const string gNav = "a0000000000000000000000000000009";
            const string gMissing = "a000000000000000000000000000000a";
            const string gEmpty = "a000000000000000000000000000000b";
            const string gBadYaml = "a000000000000000000000000000000c";
            const string gAtlasV2 = "a000000000000000000000000000000d";

            AssetDatabase.List("["
                + "{\"guid\":\"" + gCube + "\",\"path\":\"Assets/Sky.exr\",\"kind\":\"texture\",\"importer\":\"TextureImporter\"},"
                + "{\"guid\":\"" + gArr + "\",\"path\":\"Assets/Slices.png\",\"kind\":\"texture\",\"importer\":\"TextureImporter\"},"
                + "{\"guid\":\"" + gVol + "\",\"path\":\"Assets/Volume.png\",\"kind\":\"texture\",\"importer\":\"TextureImporter\"},"
                + "{\"guid\":\"" + gCorrupt + "\",\"path\":\"Assets/Corrupt.dds\",\"kind\":\"texture\",\"importer\":\"IHVImageFormatImporter\"},"
                + "{\"guid\":\"" + gCrt + "\",\"path\":\"Assets/Custom.renderTexture\",\"kind\":\"yaml\",\"importer\":\"NativeFormatImporter\"},"
                + "{\"guid\":\"" + gSkin + "\",\"path\":\"Assets/Ui.guiskin\",\"kind\":\"yaml\",\"importer\":\"NativeFormatImporter\"},"
                + "{\"guid\":\"" + gGi + "\",\"path\":\"Assets/Params.giparams\",\"kind\":\"yaml\",\"importer\":\"NativeFormatImporter\"},"
                + "{\"guid\":\"" + gLightData + "\",\"path\":\"Assets/LightingData.asset\",\"kind\":\"yaml\",\"importer\":\"NativeFormatImporter\"},"
                + "{\"guid\":\"" + gNav + "\",\"path\":\"Assets/NavMesh.asset\",\"kind\":\"yaml\",\"importer\":\"NativeFormatImporter\"},"
                + "{\"guid\":\"" + gMissing + "\",\"path\":\"Assets/Missing.asset\",\"kind\":\"yaml\",\"importer\":\"NativeFormatImporter\"},"
                + "{\"guid\":\"" + gEmpty + "\",\"path\":\"Assets/EmptyScript.asset\",\"kind\":\"yaml\",\"importer\":\"NativeFormatImporter\"},"
                + "{\"guid\":\"" + gBadYaml + "\",\"path\":\"Assets/Malformed.asset\",\"kind\":\"yaml\",\"importer\":\"NativeFormatImporter\"},"
                + "{\"guid\":\"" + gAtlasV2 + "\",\"path\":\"Assets/Atlas.spriteatlasv2\",\"kind\":\"yaml\",\"importer\":\"SpriteAtlasImporter\"}"
                + "]");

            var responses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [gCube] = "{\"status\":\"texture\",\"shape\":\"cube\"}",
                [gArr] = "{\"status\":\"texture\",\"shape\":\"2darray\"}",
                [gVol] = "{\"status\":\"texture\",\"shape\":\"3d\"}",
                [gCorrupt] = "{\"status\":\"default\"}",
                [gCrt] = "{\"status\":\"object\",\"classId\":86,\"fileId\":8600000,\"scriptGuid\":null,\"scriptFileId\":0}",
                [gSkin] = "{\"status\":\"object\",\"classId\":114,\"fileId\":11400000,\"scriptGuid\":\"0000000000000000e000000000000000\",\"scriptFileId\":12001}",
                [gGi] = "{\"status\":\"object\",\"classId\":1113,\"fileId\":111300000,\"scriptGuid\":null,\"scriptFileId\":0}",
                [gLightData] = "{\"status\":\"object\",\"classId\":1120,\"fileId\":112000000,\"scriptGuid\":null,\"scriptFileId\":0}",
                [gNav] = "{\"status\":\"object\",\"classId\":238,\"fileId\":23800000,\"scriptGuid\":null,\"scriptFileId\":0}",
                [gMissing] = "{\"status\":\"object\",\"classId\":114,\"fileId\":11400000,\"scriptGuid\":\"deadbeefdeadbeefdeadbeefdeadbeef\",\"scriptFileId\":11500000}",
                [gEmpty] = "{\"status\":\"object\",\"classId\":114,\"fileId\":11400000,\"scriptGuid\":null,\"scriptFileId\":0}",
                [gBadYaml] = "{\"status\":\"default\"}",
                [gAtlasV2] = "{\"status\":\"object\",\"classId\":612988286,\"fileId\":687078895,\"scriptGuid\":null,\"scriptFileId\":0}",
            };

            AssetDatabase.PeekMainTypeForTests = g => responses.TryGetValue(g, out var v) ? v : null;
            try
            {
                Assert.Equal(typeof(Cubemap), AssetDatabase.GetMainAssetTypeAtPath("Assets/Sky.exr"));
                Assert.Equal(typeof(Cubemap), AssetDatabase.GetMainAssetTypeAtPath("Assets\\Sky.exr"));
                Assert.Equal(typeof(Texture2DArray), AssetDatabase.GetMainAssetTypeAtPath("Assets/Slices.png"));
                Assert.Equal(typeof(Texture3D), AssetDatabase.GetMainAssetTypeAtPath("Assets/Volume.png"));
                Assert.Equal(typeof(DefaultAsset), AssetDatabase.GetMainAssetTypeAtPath("Assets/Corrupt.dds"));
                Assert.Equal(typeof(CustomRenderTexture), AssetDatabase.GetMainAssetTypeAtPath("Assets/Custom.renderTexture"));
                Assert.Equal(typeof(GUISkin), AssetDatabase.GetMainAssetTypeAtPath("Assets/Ui.guiskin"));
                Assert.Equal(typeof(LightmapParameters), AssetDatabase.GetMainAssetTypeAtPath("Assets/Params.giparams"));
                Assert.Equal(typeof(LightingDataAsset), AssetDatabase.GetMainAssetTypeAtPath("Assets/LightingData.asset"));
                Assert.Equal(typeof(UnityEngine.AI.NavMeshData), AssetDatabase.GetMainAssetTypeAtPath("Assets/NavMesh.asset"));
                Assert.Null(AssetDatabase.GetMainAssetTypeAtPath("Assets/Missing.asset"));
                Assert.Null(AssetDatabase.GetMainAssetTypeAtPath("Assets/EmptyScript.asset"));
                Assert.Equal(typeof(DefaultAsset), AssetDatabase.GetMainAssetTypeAtPath("Assets/Malformed.asset"));
                Assert.Equal(typeof(UnityEngine.U2D.SpriteAtlas), AssetDatabase.GetMainAssetTypeAtPath("Assets/Atlas.spriteatlasv2"));

                foreach (var p in new[]
                {
                    "Assets/Sky.exr", "Assets/Slices.png", "Assets/Volume.png", "Assets/Corrupt.dds",
                    "Assets/Custom.renderTexture", "Assets/Ui.guiskin", "Assets/Params.giparams",
                    "Assets/LightingData.asset", "Assets/NavMesh.asset", "Assets/Missing.asset",
                    "Assets/EmptyScript.asset", "Assets/Malformed.asset", "Assets/Atlas.spriteatlasv2",
                })
                    Assert.False(AssetDatabase.IsMainAssetAtPathLoaded(p), $"Expected {p} to stay unloaded");
            }
            finally
            {
                AssetDatabase.PeekMainTypeForTests = null;
                AssetDatabase.Invalidate();
            }
        }

        static readonly ImportedTextureInfo Square4 = new ImportedTextureInfo
        {
            Width = 4, Height = 4, MipCount = 1, Srgb = 1, FilterMode = (int)FilterMode.Bilinear, AnisoLevel = 1, Readable = 1, Format = 0, Dimension = 2,
        };

        /// <summary>A generated texture imported again takes the new import's texels under its own
        /// handle and the copy (destroyed next) the old ones (importselfload kept.Thing.gen width:
        /// the old reference has the new size); a failed import changes neither.</summary>
        [Fact]
        public void AGeneratedTextureTakesTheNewImportUnderItsHandle()
        {
            var larger = Square4;
            larger.Width = larger.Height = 8;
            var calls = new List<(ulong, string)>();
            bool succeed = true;
            var previous = Texture2D.Reimport;
            Texture2D.Reimport = (handle, key) => { calls.Add((handle, key)); return (succeed, larger); };
            var old = Texture2D.FromImport(9101, "generated:00000000000000000000000000000a01", "Thing", Square4);
            var fresh = Texture2D.FromImport(9102, "generated:00000000000000000000000000000a02", "Thing", larger);
            try
            {
                Assert.Null(old.TakeImport(fresh));
                Assert.Equal(new[] { (9101UL, "generated:00000000000000000000000000000a02") }, calls);
                Assert.Equal(8, old.width);
                Assert.Equal(9101UL, old.m_NativeHandle);
                Assert.True(old.IsImported);
                // The copy releases the texels the loaded texture had.
                Assert.Equal("generated:00000000000000000000000000000a01", fresh.m_ImportedFrom);

                succeed = false;
                var other = Texture2D.FromImport(9103, "generated:00000000000000000000000000000a03", "Thing", Square4);
                Assert.NotNull(old.TakeImport(other));
                Assert.Equal("generated:00000000000000000000000000000a02", old.m_ImportedFrom);
                Assert.Equal("generated:00000000000000000000000000000a03", other.m_ImportedFrom);
                Assert.Equal(8, old.width);
                other.m_ImportedFrom = null;
                Object.DestroyImmediate(other, true);
            }
            finally
            {
                Texture2D.Reimport = previous;
                // Not generated texels of the native side: nothing to release.
                old.m_ImportedFrom = fresh.m_ImportedFrom = null;
                Object.DestroyImmediate(old, true);
                Object.DestroyImmediate(fresh, true);
            }
        }

        /// <summary>A texture imported again under its own renderer handle takes the new import's
        /// state whole, what its postprocessors changed included (OnPostprocessTexture edits the
        /// import, Scripting API 6000.0): size, sampler, texels not as imported; the copy gives the
        /// handle up, so destroying it keeps the texture drawn. Nothing is read from the file again.</summary>
        [Fact]
        public void ATextureImportedAgainUnderItsHandleTakesWhatItsPostprocessorsSet()
        {
            var larger = Square4;
            larger.Width = larger.Height = 8;
            var previous = Texture2D.Reimport;
            var reimports = new List<string>();
            Texture2D.Reimport = (handle, key) => { reimports.Add(key); return (true, Square4); };
            const string guid = "c0de00000000000000000000000000a5";
            var old = Texture2D.FromImport(9121, guid, "Plain", Square4);
            var fresh = Texture2D.FromImport(9121, guid, "Plain", larger);
            try
            {
                // As a postprocessor of the new import leaves it.
                fresh.filterMode = FilterMode.Point;
                fresh.IncrementUpdateCount();
                old.IncrementUpdateCount();
                uint counted = old.updateCount;
                Assert.Null(old.TakeImport(fresh));
                Assert.Empty(reimports);
                Assert.Equal(8, old.width);
                Assert.Equal(FilterMode.Point, old.filterMode);
                Assert.Equal(9121UL, old.m_NativeHandle);
                Assert.Equal(0UL, fresh.m_NativeHandle);
                Assert.Equal(counted + 1, old.updateCount);
                Assert.False(old.TexelsAsImported);
                Assert.True(old.IsImported);
            }
            finally
            {
                Texture2D.Reimport = previous;
                Object.DestroyImmediate(fresh, true);
                Object.DestroyImmediate(old, true);
            }
        }

        /// <summary>A loaded texture and its sprite take a new import in place: the texture its
        /// texels, the sprite the new rect and pivot, still drawing the loaded texture, not the new
        /// import's (importselfload kept.Sprite.png: both keep their instance ids).</summary>
        [Fact]
        public void ATextureAndItsSpriteTakeANewImportInPlace()
        {
            var previous = Texture2D.Reimport;
            var reimports = new List<string>();
            Texture2D.Reimport = (handle, key) => { reimports.Add(key); return (true, Square4); };
            const string guid = "c0de00000000000000000000000000b1";
            var texture = Texture2D.FromImport(9111, guid, "Sprite", Square4);
            // The new import is made under the loaded texture's handle.
            var copyTexture = Texture2D.FromImport(9111, guid, "Sprite", Square4);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f), 100, 0, SpriteMeshType.FullRect);
            var copySprite = Sprite.Create(copyTexture, new Rect(0, 0, 2, 4), Vector2.zero, 50, 0, SpriteMeshType.FullRect);
            int spriteId = sprite.GetInstanceID();
            try
            {
                Assert.Null(AssetDatabaseRuntime.InPlaceRefusal(sprite, copySprite));
                AssetDatabaseRuntime.TakeInPlace(new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance)
                {
                    [copyTexture] = texture,
                    [copySprite] = sprite,
                }, "Assets/Sprite.png");
                Assert.Empty(reimports);
                Assert.Equal(9111UL, texture.m_NativeHandle);
                Assert.Equal(new Rect(0, 0, 2, 4), sprite.rect);
                Assert.Equal(50f, sprite.pixelsPerUnit);
                Assert.Equal(Vector2.zero, sprite.pivot);
                Assert.Same(texture, sprite.texture);
                Assert.Equal(spriteId, sprite.GetInstanceID());
                // The copy, destroyed next, holds the old content.
                Assert.Equal(new Rect(0, 0, 4, 4), copySprite.rect);
            }
            finally
            {
                Texture2D.Reimport = previous;
                foreach (var o in new Object[] { copySprite, sprite, copyTexture, texture }) Object.DestroyImmediate(o, true);
            }
        }

        /// <summary>A sprite packed in an atlas is not taken in place (not measured), nor an asset
        /// whose loaded objects include a kind not taken so; one of text assets is.</summary>
        [Fact]
        public void LoadedObjectsThatCannotTakeANewImportAreSaidBeforeReading()
        {
            var texture = new Texture2D(4, 4);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 4, 4), Vector2.zero, 100, 0, SpriteMeshType.FullRect);
            var bound = Sprite.Create(texture, new Rect(0, 0, 4, 4), Vector2.zero, 100, 0, SpriteMeshType.FullRect);
            bound.m_AtlasBinding = ("c0de00000000000000000000000000b2", 21300000L);
            var mesh = new Mesh { IsPersistentAsset = true };
            var text = new TextAsset("notes") { IsPersistentAsset = true };
            const string meshGuid = "c0de00000000000000000000000000b3", textGuid = "c0de00000000000000000000000000b4";
            try
            {
                Assert.NotNull(AssetDatabaseRuntime.InPlaceRefusal(bound, sprite));
                Assert.NotNull(AssetDatabaseRuntime.InPlaceRefusal(sprite, bound));
                Assert.True(AssetDatabaseRuntime.TakesContentInPlace(sprite));
                AddLoaded(meshGuid, "Assets/Triangle.fbx", 4300000, mesh);
                AddLoaded(textGuid, "Assets/Notes.txt", AssetImporters.TextAssetFileId, text);
                Assert.Contains("Mesh", AssetDatabaseRuntime.LoadedRefusal(meshGuid));
                Assert.Null(AssetDatabaseRuntime.LoadedRefusal(textGuid));
                Assert.Null(AssetDatabaseRuntime.LoadedRefusal("c0de00000000000000000000000000b5"));
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(meshGuid);
                AssetDatabaseRuntime.Invalidate(textGuid);
                foreach (var o in new Object[] { bound, sprite, texture, mesh, text }) Object.DestroyImmediate(o, true);
            }
        }

        static void AddLoaded(string guid, string path, long fileId, Object asset)
        {
            var file = new LoadedFile { Guid = guid, Path = path, MainObject = asset };
            file.Objects[fileId] = asset;
            AssetDatabaseRuntime.AddLoaded(file);
        }

        /// <summary>ImportAsset of an unchanged asset an importer makes imports it again, with or
        /// without ForceUpdate (importselfload plain.*): a loaded one whose objects cannot take the
        /// new import says so once and keeps them; StartAssetEditing holds it back to the last
        /// StopAssetEditing. An unchanged native-format asset is only reported imported.</summary>
        [Fact]
        public void AnUnchangedImportedAssetIsImportedAgainWithOrWithoutForceUpdate()
        {
            Write("Assets/M/T.png", "t");
            Write("Assets/M/T.png.meta", "guid: t1\n");
            var assets = Initial();
            assets.AddRange(Assets(("Assets/M/T.png", "c0de00000000000000000000000000c1")));
            ProjectImports.Scan(assets, Record, out var start);
            var before = ProjectInfo.ProjectPath;
            ProjectImports.ResetForTests();
            ProjectImports.SessionForTests(start);
            ProjectInfo.ProjectPath = m_Root;
            AssetDatabase.List("[{\"guid\":\"c0de00000000000000000000000000c1\",\"path\":\"Assets/M/T.png\",\"kind\":\"texture\"},"
                + "{\"guid\":\"c1\",\"path\":\"Assets/M/C.mat\",\"kind\":\"yaml\"}]");
            var mesh = new Mesh { IsPersistentAsset = true };
            var material = new Material(Shader.Find("Hidden/InternalErrorShader")) { IsPersistentAsset = true };
            AddLoaded("c0de00000000000000000000000000c1", "Assets/M/T.png", 4300000, mesh);
            AddLoaded("c1", "Assets/M/C.mat", 2100000, material);
            const string member = "AssetDatabase.ImportAsset of texture asset";
            Stubs.Forget(member);
            var reports = new List<string>();
            var logs = new LogCapture();
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = logs;
            using var capture = SessionImports.ReportsForTests((imported, deleted, moved, from) => reports.Add(string.Join(",", imported)));
            try
            {
                AssetDatabase.ImportAsset("Assets/M/T.png");
                Assert.Equal(1, Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value);
                Assert.Contains(logs.Lines, l => l.Contains("does not import a loaded asset again (Assets/M/T.png"));
                AssetDatabase.ImportAsset("Assets/M/T.png", ImportAssetOptions.ForceUpdate);
                Assert.Equal(2, Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value);
                Assert.Same(mesh, AssetDatabaseRuntime.Load("c0de00000000000000000000000000c1", 4300000, typeof(Mesh)));
                // The native-format asset: reported, nothing read again, nothing said.
                logs.Lines.Clear();
                AssetDatabase.ImportAsset("Assets/M/C.mat");
                Assert.Empty(logs.Lines);
                Assert.Same(material, AssetDatabaseRuntime.Load("c1", 2100000, typeof(Material)));
                AssetDatabase.StartAssetEditing();
                AssetDatabase.ImportAsset("Assets/M/T.png");
                Assert.Equal(1, AssetDatabase.PendingReimportCount);
                Assert.Equal(2, Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value);
                AssetDatabase.StopAssetEditing();
                Assert.Equal(0, AssetDatabase.PendingReimportCount);
                Assert.Equal(3, Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value);
                Assert.Equal(new[] { "Assets/M/T.png", "Assets/M/T.png", "Assets/M/C.mat", "Assets/M/T.png" }, reports);
            }
            finally
            {
                while (AssetDatabase.Editing) AssetDatabase.StopAssetEditing();
                Debug.unityLogger.logHandler = previous;
                ProjectInfo.ProjectPath = before;
                ProjectImports.ResetForTests();
                AssetDatabaseRuntime.Invalidate("c0de00000000000000000000000000c1");
                AssetDatabaseRuntime.Invalidate("c1");
                AssetDatabase.Invalidate();
                Object.DestroyImmediate(mesh, true);
                Object.DestroyImmediate(material, true);
            }
        }

        /// <summary>ImportAsset of an asset changed on disk and not loaded yet imports it during the
        /// call, as one unchanged (importselfload plain.*, toolapis imported.during): an asset an
        /// importer makes, with or without ForceUpdate; a native-format one only when forced (else
        /// its next load reads it).</summary>
        [Fact]
        public void AChangedAssetNotLoadedIsImportedDuringTheCall()
        {
            Write("Assets/M/U.png", "u");
            Write("Assets/M/U.png.meta", "guid: u1\n");
            var assets = Initial();
            assets.AddRange(Assets(("Assets/M/U.png", "c0de00000000000000000000000000d1")));
            ProjectImports.Scan(assets, Record, out var start);
            var before = ProjectInfo.ProjectPath;
            ProjectImports.ResetForTests();
            ProjectImports.SessionForTests(start);
            ProjectInfo.ProjectPath = m_Root;
            AssetDatabase.List("[{\"guid\":\"c0de00000000000000000000000000d1\",\"path\":\"Assets/M/U.png\",\"kind\":\"texture\"},"
                + "{\"guid\":\"c1\",\"path\":\"Assets/M/C.mat\",\"kind\":\"yaml\"}]");
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = new LogCapture();
            try
            {
                // Its preprocessors ran for an earlier import (ImportAsset of the new file), which
                // loaded nothing: this import forgets that, so its read runs them again.
                AssetPostprocessing.EnsurePreprocessed("Assets/M/U.png", "texture");
                Assert.True(AssetPostprocessing.Preprocessed("Assets/M/U.png"));
                Write("Assets/M/U.png", "u changed outside");
                Write("Assets/M/C.mat", "c changed outside");
                AssetDatabase.ImportAsset("Assets/M/U.png");
                // (Without the native side the read fails before the preprocessors run again.)
                Assert.False(AssetPostprocessing.Preprocessed("Assets/M/U.png"));
                AssetDatabase.ImportAsset("Assets/M/C.mat");
                // Read during the call (without the native side the read fails, its entry stays).
                Assert.True(AssetDatabaseRuntime.IsLoaded("c0de00000000000000000000000000d1"));
                Assert.False(AssetDatabaseRuntime.IsLoaded("c1"));
                Write("Assets/M/C.mat", "c changed again");
                AssetDatabase.ImportAsset("Assets/M/C.mat", ImportAssetOptions.ForceUpdate);
                Assert.True(AssetDatabaseRuntime.IsLoaded("c1"));
            }
            finally
            {
                Debug.unityLogger.logHandler = previous;
                AssetPostprocessing.ForgetPreprocessed("Assets/M/U.png");
                ProjectInfo.ProjectPath = before;
                ProjectImports.ResetForTests();
                AssetDatabaseRuntime.Invalidate("c0de00000000000000000000000000d1");
                AssetDatabaseRuntime.Invalidate("c1");
                AssetDatabase.Invalidate();
            }
        }

        /// <summary>An import of an existing asset asked for while the editor domain loads is
        /// among those the domain load lists once it has ended, with or without ForceUpdate (it is
        /// imported again either way); a path that is no asset is not.</summary>
        [Fact]
        public void ADeferredImportOfAnExistingAssetIsListedWithOrWithoutForceUpdate()
        {
            var loading = typeof(EditorInitialization).GetProperty(nameof(EditorInitialization.DomainLoading),
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            var run = typeof(EditorInitialization).GetMethod("RunDeferredImports", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            AssetDatabase.List("[{\"guid\":\"c1\",\"path\":\"Assets/M/C.mat\",\"kind\":\"yaml\"},{\"guid\":\"b1\",\"path\":\"Assets/M/B.mat\",\"kind\":\"yaml\"}]");
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = new LogCapture();
            try
            {
                loading.SetValue(null, true);
                Assert.True(EditorInitialization.DeferImport("Assets/M/C.mat", ImportAssetOptions.Default));
                Assert.True(EditorInitialization.DeferImport("Assets/M/B.mat", ImportAssetOptions.ForceUpdate));
                Assert.True(EditorInitialization.DeferImport("Assets/M/None.mat", ImportAssetOptions.Default));
                loading.SetValue(null, false);
                Assert.Equal(new[] { "Assets/M/C.mat", "Assets/M/B.mat" }, (string[])run.Invoke(null, null));
            }
            finally
            {
                loading.SetValue(null, false);
                Debug.unityLogger.logHandler = previous;
                AssetDatabaseRuntime.Invalidate("b1");
                AssetDatabase.Invalidate();
            }
        }

        [Fact]
        public void ParallelScanMatchesExactHashesAndOrderAcrossMixedFileSizesAndChanges()
        {
            var batchDir = Path.Combine(m_Root, "Assets", "Batch");
            Directory.CreateDirectory(batchDir);
            var assets = new List<ProjectImports.Asset>
            {
                new ProjectImports.Asset("Assets", "", Path.Combine(m_Root, "Assets")),
                new ProjectImports.Asset("Assets/Batch", "batch0", batchDir),
            };
            var expectedSmall = new byte[123];
            var expectedLarge = new byte[(64 * 1024) + 17321];
            for (int b = 0; b < expectedLarge.Length; b++) expectedLarge[b] = (byte)((b * 31 + 7) & 0xFF);
            for (int b = 0; b < expectedSmall.Length; b++) expectedSmall[b] = (byte)((b * 13 + 3) & 0xFF);
            var expectedLargeHash = ProjectImports.ContentHash.FromSha256(System.Security.Cryptography.SHA256.HashData(expectedLarge));
            var expectedSmallHash = ProjectImports.ContentHash.FromSha256(System.Security.Cryptography.SHA256.HashData(expectedSmall));
            var expectedEmptyHash = ProjectImports.ContentHash.FromSha256(System.Security.Cryptography.SHA256.HashData(Array.Empty<byte>()));

            // Create 96 assets (> 64 parallel threshold): empty, small, large (> 64 KiB), folder, missing.
            for (int i = 0; i < 96; i++)
            {
                var rel = $"Assets/Batch/Item_{i:D3}.dat";
                var full = Path.Combine(m_Root, rel);
                var guid = $"g{i:D4}";
                if (i == 10)
                {
                    Directory.CreateDirectory(full);
                    File.WriteAllText(full + ".meta", $"guid: {guid}\n");
                }
                else if (i == 20)
                {
                    // Missing file + missing meta.
                }
                else if (i == 30)
                {
                    File.WriteAllBytes(full, Array.Empty<byte>());
                    File.WriteAllText(full + ".meta", $"guid: {guid}\n");
                }
                else if (i % 16 == 0)
                {
                    File.WriteAllBytes(full, expectedLarge);
                    File.WriteAllText(full + ".meta", $"guid: {guid}\n");
                }
                else
                {
                    File.WriteAllBytes(full, expectedSmall);
                    File.WriteAllText(full + ".meta", $"guid: {guid}\n");
                }
                assets.Add(new ProjectImports.Asset(rel, guid, full));
            }

            var first = ProjectImports.Scan(assets, Record, out var firstEntries, out var firstMatches);
            Assert.True(first.First);
            Assert.False(firstMatches);
            Assert.Equal(assets.Select(a => a.Path).ToArray(), first.Imported);
            Assert.Equal(assets.Count, firstEntries.Count);
            Assert.Equal(ProjectImports.ContentHash.Folder, firstEntries[1].Hash);
            Assert.Equal(ProjectImports.ContentHash.Folder, firstEntries[2 + 10].Hash);
            Assert.Equal(-1, firstEntries[2 + 20].Size);
            Assert.Equal(ProjectImports.ContentHash.Empty, firstEntries[2 + 20].Hash);
            Assert.Equal(expectedEmptyHash, firstEntries[2 + 30].Hash);
            Assert.Equal(expectedLargeHash, firstEntries[2 + 0].Hash);
            Assert.Equal(expectedLargeHash, firstEntries[2 + 16].Hash);
            Assert.Equal(expectedSmallHash, firstEntries[2 + 1].Hash);

            ProjectImports.Save(Record, firstEntries);
            var second = ProjectImports.Scan(assets, Record, out _, out var secondMatches);
            Assert.False(second.First);
            Assert.True(secondMatches);
            Assert.Empty(second.Imported);
            Assert.Empty(second.Deleted);
            Assert.Empty(second.Moved);

            // Mutate one large file, move one small file, delete one file.
            File.WriteAllText(Path.Combine(m_Root, "Assets/Batch/Item_016.dat"), "shrunk");
            File.Move(Path.Combine(m_Root, "Assets/Batch/Item_005.dat"), Path.Combine(m_Root, "Assets/Batch/Moved_005.dat"));
            File.Move(Path.Combine(m_Root, "Assets/Batch/Item_005.dat.meta"), Path.Combine(m_Root, "Assets/Batch/Moved_005.dat.meta"));
            File.Delete(Path.Combine(m_Root, "Assets/Batch/Item_007.dat"));
            File.Delete(Path.Combine(m_Root, "Assets/Batch/Item_007.dat.meta"));

            var updated = new List<ProjectImports.Asset>(assets.Count);
            foreach (var a in assets)
            {
                if (a.Path == "Assets/Batch/Item_005.dat")
                    updated.Add(new ProjectImports.Asset("Assets/Batch/Moved_005.dat", a.Guid, Path.Combine(m_Root, "Assets/Batch/Moved_005.dat")));
                else if (a.Path != "Assets/Batch/Item_007.dat")
                    updated.Add(a);
            }
            var third = ProjectImports.Scan(updated, Record, out _, out var thirdMatches);
            Assert.False(thirdMatches);
            Assert.Equal(new[] { "Assets/Batch/Item_016.dat" }, third.Imported);
            Assert.Equal(new[] { "Assets/Batch/Item_007.dat" }, third.Deleted);
            Assert.Equal(new[] { "Assets/Batch/Moved_005.dat" }, third.Moved);
            Assert.Equal(new[] { "Assets/Batch/Item_005.dat" }, third.MovedFrom);
        }

        [Fact]
        public void SettleWithNoSessionWritesSavesBaseDirectly()
        {
            var assets = Initial();
            ProjectImports.Scan(assets, Record, out var start);
            var beforeProject = ProjectInfo.ProjectPath;
            ProjectImports.ResetForTests();
            ProjectImports.BaseForTests(start);
            ProjectInfo.ProjectPath = m_Root;
            try
            {
                Assert.False(File.Exists(Record));
                // AssetDatabase has no list populated; zero-write Settle must persist s_Base directly.
                ProjectImports.Settle();
                Assert.True(File.Exists(Record));
                var next = ProjectImports.Scan(assets, Record, out _, out var matches);
                Assert.True(matches);
                Assert.Empty(next.Imported);
                Assert.Empty(next.Deleted);
                Assert.Empty(next.Moved);
            }
            finally
            {
                ProjectInfo.ProjectPath = beforeProject;
                ProjectImports.ResetForTests();
            }
        }

        [Fact]
        public void DeferredContentHashRoundTripsThroughBinaryImportRecord()
        {
            var entries = new List<ProjectImports.Entry>
            {
                new ProjectImports.Entry
                {
                    Path = "Assets/BigTexture.png",
                    Guid = "0123456789abcdef0123456789abcdef",
                    Size = 2 * 1024 * 1024,
                    Time = 638500000000000000L,
                    Hash = ProjectImports.ContentHash.Deferred,
                    MetaSize = 512,
                    MetaTime = 638500000000000100L,
                    MetaHash = ProjectImports.ContentHash.FromBlake3(new byte[32]),
                },
            };

            ProjectImports.Save(Record, entries);
            var loaded = ProjectImports.Load(Record);
            Assert.NotNull(loaded);
            Assert.Single(loaded);
            Assert.Equal(ProjectImports.ContentHashKind.Deferred, loaded[0].Hash.Kind);
            Assert.Equal(ProjectImports.ContentHash.Deferred, loaded[0].Hash);
            Assert.Equal(ProjectImports.ContentHashKind.Blake3, loaded[0].MetaHash.Kind);
            Assert.Equal(entries[0].Size, loaded[0].Size);
            Assert.Equal(entries[0].Time, loaded[0].Time);
        }

        sealed class LogCapture : ILogHandler
        {
            internal readonly List<string> Lines = new List<string>();
            public void LogException(Exception exception, Object context) => Lines.Add("Exception: " + exception.Message);
            public void LogFormat(LogType logType, Object context, string format, params object[] args) => Lines.Add(logType + ": " + string.Format(format, args));
        }
    }
}
