using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Unbound.Runtime;
using UnityEditor;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// AssetDatabase.ImportPackage as the Unity 6000.0.71f1 Editor does it without its window
    /// (tests/projects/projectwrites 14.package): nothing in Play mode, a failure at once for a
    /// file that is no package, otherwise importPackageStarted in the call and the files, the
    /// import and the completion events with the next editor update.
    /// </summary>
    [Collection("EditorState")]
    public sealed class ImportPackageTests : IDisposable
    {
        const string OwnerGuid = "0c000000000000000000000000000001";
        const string OtherGuid = "0c000000000000000000000000000002";
        const string Table = """
            [
              {"guid":"00000000000000001000000000000000","path":"Assets","kind":"folder","importer":"DefaultImporter","labels":[]},
              {"guid":"0c000000000000000000000000000001","path":"Assets/Target/SameGuid.txt","kind":"text","importer":"TextScriptImporter","labels":[]},
              {"guid":"0c000000000000000000000000000002","path":"Assets/Target/SamePath.txt","kind":"text","importer":"TextScriptImporter","labels":[]}
            ]
            """;

        readonly string m_Project, m_PreviousProject;
        readonly bool m_PreviousPlaying;
        readonly List<string> m_Events = new List<string>();
        readonly List<string> m_Logs = new List<string>();
        readonly Application.LogCallback m_OnLog;
        readonly AssetDatabase.ImportPackageCallback m_Started, m_Completed;
        readonly AssetDatabase.ImportPackageFailedCallback m_Failed;
        readonly Action<string[]> m_Items;
        int m_Refreshes;

        public ImportPackageTests()
        {
            m_Project = Path.Combine(Path.GetTempPath(), "unbound-importpackage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(m_Project, "Assets", "Target"));
            File.WriteAllText(Path.Combine(m_Project, "Assets/Target/SameGuid.txt"), "project");
            File.WriteAllText(Path.Combine(m_Project, "Assets/Target/SamePath.txt"), "project");
            m_PreviousProject = ProjectInfo.ProjectPath;
            ProjectInfo.ProjectPath = m_Project;
            m_PreviousPlaying = EditorSession.IsPlaying;
            EditorSession.IsPlaying = false;
            AssetDatabase.List(Table);
            AssetDatabase.SetRootsForTests(("Assets", true), ("Packages/com.example.registry", false));
            PackageImports.RefreshForTests = () => m_Refreshes++;
            m_Started = name => m_Events.Add("started:" + name + ":" + File.Exists(Asset("Assets/Pack/Note.txt")));
            m_Completed = name => m_Events.Add("completed:" + name + ":" + File.Exists(Asset("Assets/Pack/Note.txt")));
            m_Failed = (name, error) => m_Events.Add("failed:" + name + ":" + error);
            m_Items = items => m_Events.Add("items:" + string.Join(",", items));
            AssetDatabase.importPackageStarted += m_Started;
            AssetDatabase.importPackageCompleted += m_Completed;
            AssetDatabase.importPackageFailed += m_Failed;
            AssetDatabase.onImportPackageItemsCompleted += m_Items;
            m_OnLog = (condition, _, type) => m_Logs.Add(type + ":" + condition);
            Application.logMessageReceived += m_OnLog;
        }

        public void Dispose()
        {
            Application.logMessageReceived -= m_OnLog;
            AssetDatabase.importPackageStarted -= m_Started;
            AssetDatabase.importPackageCompleted -= m_Completed;
            AssetDatabase.importPackageFailed -= m_Failed;
            AssetDatabase.onImportPackageItemsCompleted -= m_Items;
            // Nothing asked for here is left for a later test's editor update.
            EditorApplication.RunEditorCallbacksNow();
            PackageImports.RefreshForTests = null;
            AssetDatabase.SetRootsForTests(null);
            EditorSession.IsPlaying = m_PreviousPlaying;
            AssetDatabase.Invalidate();
            ProjectInfo.ProjectPath = m_PreviousProject;
            Directory.Delete(m_Project, true);
        }

        string Asset(string path) => Path.Combine(m_Project, path);

        static string Meta(string guid, string userData = "") =>
            "fileFormatVersion: 2\nguid: " + guid + "\nTextScriptImporter:\n  externalObjects: {}\n  userData: " + userData + "\n";

        /// <summary>A package file of (GUID, path, content or null for a folder, .meta or null).</summary>
        string Package(string name, params (string Guid, string Path, string Asset, string Meta)[] items)
        {
            var file = Path.Combine(m_Project, name);
            using var stream = File.Create(file);
            using var zipped = new GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest);
            using var tar = new TarWriter(zipped, TarEntryFormat.Ustar);
            void Add(string entry, string text)
            {
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, entry) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
            }
            foreach (var item in items)
            {
                tar.WriteEntry(new UstarTarEntry(TarEntryType.Directory, item.Guid + "/"));
                if (item.Asset != null) Add(item.Guid + "/asset", item.Asset);
                if (item.Meta != null) Add(item.Guid + "/asset.meta", item.Meta);
                // As the Editor writes it: the path, then a line of its own.
                Add(item.Guid + "/pathname", item.Path + "\n00");
            }
            return name;
        }

        string Pack() => Package("Pack.unitypackage",
            ("a1000000000000000000000000000001", "Assets/Pack", null, "fileFormatVersion: 2\nguid: a1000000000000000000000000000001\nfolderAsset: yes\n"),
            ("a1000000000000000000000000000002", "Assets/Pack/Note.txt", "packed", Meta("a1000000000000000000000000000002", "packed")),
            ("a1000000000000000000000000000003", "Assets/Pack/Deep/Bare.txt", "bare", null),
            (OwnerGuid, "Assets/Pack/SameGuid.txt", "same guid", Meta(OwnerGuid, "same")),
            ("a1000000000000000000000000000005", "Assets/Target/SamePath.txt", "same path", Meta("a1000000000000000000000000000005", "path")));

        [Fact]
        public void APackageStartsInTheCallAndIsWrittenAndCompletedWithTheNextEditorUpdate()
        {
            AssetDatabase.ImportPackage(Pack(), false);

            Assert.Equal(new[] { "started:Pack:False" }, m_Events);
            Assert.False(Directory.Exists(Asset("Assets/Pack")));
            Assert.Equal(0, m_Refreshes);
            m_Events.Clear();

            EditorApplication.RunEditorCallbacksNow();

            Assert.Equal(new[]
            {
                "completed:Pack:True",
                "items:Assets/Pack,Assets/Pack/Note.txt,Assets/Pack/Deep/Bare.txt,Assets/Target/SameGuid.txt,Assets/Target/SamePath.txt",
            }, m_Events);
            Assert.Equal(1, m_Refreshes);
            Assert.Equal("packed", File.ReadAllText(Asset("Assets/Pack/Note.txt")));
            Assert.Equal(Meta("a1000000000000000000000000000002", "packed"), File.ReadAllText(Asset("Assets/Pack/Note.txt.meta")));
            Assert.Contains("folderAsset: yes", File.ReadAllText(Asset("Assets/Pack.meta")));
            // An item without a .meta gets one of its GUID alone; its folder is made.
            Assert.Equal("bare", File.ReadAllText(Asset("Assets/Pack/Deep/Bare.txt")));
            Assert.Equal("fileFormatVersion: 2\nguid: a1000000000000000000000000000003\n", File.ReadAllText(Asset("Assets/Pack/Deep/Bare.txt.meta")));
            // The item of a GUID the project has goes to that asset's path, not the package's.
            Assert.False(File.Exists(Asset("Assets/Pack/SameGuid.txt")));
            Assert.Equal("same guid", File.ReadAllText(Asset("Assets/Target/SameGuid.txt")));
            Assert.Equal(Meta(OwnerGuid, "same"), File.ReadAllText(Asset("Assets/Target/SameGuid.txt.meta")));
            // The item at the path of an asset with another GUID replaces it, GUID too, and says so.
            Assert.Equal("same path", File.ReadAllText(Asset("Assets/Target/SamePath.txt")));
            Assert.Equal(Meta("a1000000000000000000000000000005", "path"), File.ReadAllText(Asset("Assets/Target/SamePath.txt.meta")));
            Assert.Equal(new[] { "Warning:Overriding existing asset with new GUID from package, this may break links within your project to package assets (Assets/Target/SamePath.txt)" }, m_Logs);

            // Nothing more with later updates.
            m_Events.Clear();
            EditorApplication.RunEditorCallbacksNow();
            Assert.Empty(m_Events);
            Assert.Equal(1, m_Refreshes);
        }

        [Fact]
        public void ImportsAskedForBeforeAnUpdateEndInTheirOrderAndAnAbsolutePathNamesThePackageToo()
        {
            var first = Package("First.unitypackage", ("b1000000000000000000000000000001", "Assets/One.txt", "1", Meta("b1000000000000000000000000000001")));
            var second = Package("Second.unitypackage", ("b1000000000000000000000000000002", "Assets/One.txt", "2", Meta("b1000000000000000000000000000002")));
            AssetDatabase.ImportPackage(first, false);
            AssetDatabase.ImportPackage(Path.Combine(m_Project, second), true);
            EditorApplication.RunEditorCallbacksNow();

            Assert.Equal(new[] { "started:First:False", "started:Second:False", "completed:First:False", "items:Assets/One.txt", "completed:Second:False", "items:Assets/One.txt" }, m_Events);
            Assert.Equal("2", File.ReadAllText(Asset("Assets/One.txt")));
        }

        [Theory]
        [InlineData("Missing.unitypackage", "Missing")]
        [InlineData("Broken.unitypackage", "Broken")]
        [InlineData("", "")]
        [InlineData(null, "")]
        public void AFileThatIsNoPackageFailsAtOnceWithTwoErrors(string path, string name)
        {
            File.WriteAllText(Asset("Broken.unitypackage"), "not an archive");
            AssetDatabase.ImportPackage(path, false);
            EditorApplication.RunEditorCallbacksNow();

            Assert.Equal(new[] { "failed:" + name + ":Failed to unpack package contents" }, m_Events);
            Assert.Equal(Enumerable.Repeat("Error:Failed to import package with error: Couldn't decompress package", 2), m_Logs);
            Assert.Equal(0, m_Refreshes);
        }

        [Fact]
        public void InPlayModeNothingIsImported()
        {
            var package = Pack();
            EditorSession.IsPlaying = true;
            AssetDatabase.ImportPackage(package, false);
            AssetDatabase.ImportPackage("Missing.unitypackage", false);
            EditorSession.IsPlaying = false;
            EditorApplication.RunEditorCallbacksNow();

            Assert.Equal(new[] { "failed:Pack:Failed to unpack package contents", "failed:Missing:Failed to unpack package contents" }, m_Events);
            Assert.Equal(Enumerable.Repeat("Error:Failed to import package with error: Cannot import package in play mode.", 4), m_Logs);
            Assert.False(Directory.Exists(Asset("Assets/Pack")));
            Assert.Equal(0, m_Refreshes);
        }

        [Fact]
        public void AnItemOutsideTheProjectsAssetsIsNotWritten()
        {
            var package = Package("Out.unitypackage",
                ("c1000000000000000000000000000001", "Assets/../../Escaped.txt", "x", null),
                ("c1000000000000000000000000000002", "ProjectSettings/Mine.asset", "x", null),
                ("c1000000000000000000000000000004", "Packages/com.example.registry/In.txt", "x", null),
                ("c1000000000000000000000000000003", "Assets/Kept.txt", "kept", null));
            AssetDatabase.ImportPackage(package, false);
            EditorApplication.RunEditorCallbacksNow();

            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(m_Project), "Escaped.txt")));
            Assert.False(File.Exists(Asset("ProjectSettings/Mine.asset")));
            Assert.Equal("kept", File.ReadAllText(Asset("Assets/Kept.txt")));
            Assert.Contains("items:Assets/Kept.txt", m_Events);
            Assert.Equal(3, m_Logs.Count(log => log.StartsWith("Error:AssetDatabase.ImportPackage:", StringComparison.Ordinal)));
        }

        [Fact]
        public void AFileThatCannotBeWrittenEndsTheImportAsFailed()
        {
            // A file where the item's folder should be.
            File.WriteAllText(Asset("Assets/Blocked"), "a file");
            var package = Package("Blocked.unitypackage",
                ("e1000000000000000000000000000002", "Assets/Before.txt", "before", null),
                ("e1000000000000000000000000000001", "Assets/Blocked/In.txt", "x", null));
            AssetDatabase.ImportPackage(package, false);
            EditorApplication.RunEditorCallbacksNow();

            Assert.Equal(new[] { "started:Blocked:False", "failed:Blocked:Failed to unpack package contents" }, m_Events);
            Assert.Equal(2, m_Logs.Count(log => log.StartsWith("Error:Failed to import package with error: ", StringComparison.Ordinal)));
            // What was written before is imported all the same.
            Assert.Equal("before", File.ReadAllText(Asset("Assets/Before.txt")));
            Assert.Equal(1, m_Refreshes);
        }

        [Fact]
        public void AnImportAskedForByAnImportsEventEndsWithALaterUpdate()
        {
            var second = Package("Second.unitypackage", ("f1000000000000000000000000000002", "Assets/Two.txt", "2", null));
            var first = Package("First.unitypackage", ("f1000000000000000000000000000001", "Assets/One.txt", "1", null));
            AssetDatabase.ImportPackageCallback chain = name => { if (name == "First") AssetDatabase.ImportPackage(second, false); };
            AssetDatabase.importPackageCompleted += chain;
            try
            {
                AssetDatabase.ImportPackage(first, false);
                EditorApplication.RunEditorCallbacksNow();
                Assert.Equal(new[] { "started:First:False", "completed:First:False", "started:Second:False", "items:Assets/One.txt" }, m_Events);
                Assert.False(File.Exists(Asset("Assets/Two.txt")));
                m_Events.Clear();

                EditorApplication.RunEditorCallbacksNow();
                Assert.Equal(new[] { "completed:Second:False", "items:Assets/Two.txt" }, m_Events);
                Assert.Equal("2", File.ReadAllText(Asset("Assets/Two.txt")));
            }
            finally { AssetDatabase.importPackageCompleted -= chain; }
        }

        [Fact]
        public void EntriesThatAreNoItemsArePassedOver()
        {
            var file = Path.Combine(m_Project, "Odd.unitypackage");
            using (var stream = File.Create(file))
            using (var zipped = new GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest))
            using (var tar = new TarWriter(zipped, TarEntryFormat.Ustar))
            {
                void Add(string entry, string text) =>
                    tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, entry) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
                Add("./d1000000000000000000000000000001/asset", "dotted");
                Add("./d1000000000000000000000000000001/pathname", "Assets/Dotted.txt");
                Add("d1000000000000000000000000000002/asset", "no path");
                Add("readme.txt", "loose");
                Add("d1000000000000000000000000000003/preview.png", "p");
            }
            var items = PackageImports.Unpack(file);

            Assert.Equal(new[] { "d1000000000000000000000000000001:Assets/Dotted.txt:dotted" },
                items.Select(i => i.Guid + ":" + i.Path + ":" + Encoding.UTF8.GetString(i.Asset)));
            Assert.Null(PackageImports.Unpack(Path.Combine(m_Project, "None.unitypackage")));
        }

        // ----------------------------------------------------------------- Raw tar helpers for PAX / GNU / USTAR / negative controls

        static byte[] BuildPaxRecord(string key, byte[] rawValue)
        {
            byte[] keyBytes = Encoding.ASCII.GetBytes(key);
            // Format: "<len> <key>=<rawValue>\n"
            int bodyLen = 1 + keyBytes.Length + 1 + rawValue.Length + 1;
            int digits = 1;
            while (true)
            {
                int total = digits + bodyLen;
                int actualDigits = total.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
                if (actualDigits == digits)
                {
                    byte[] prefix = Encoding.ASCII.GetBytes(total.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + key + "=");
                    var rec = new byte[total];
                    Buffer.BlockCopy(prefix, 0, rec, 0, prefix.Length);
                    Buffer.BlockCopy(rawValue, 0, rec, prefix.Length, rawValue.Length);
                    rec[total - 1] = (byte)'\n';
                    return rec;
                }
                digits = actualDigits;
            }
        }

        static byte[] ConcatBytes(params byte[][] parts)
        {
            int total = 0;
            foreach (var p in parts) total += p.Length;
            var result = new byte[total];
            int off = 0;
            foreach (var p in parts)
            {
                Buffer.BlockCopy(p, 0, result, off, p.Length);
                off += p.Length;
            }
            return result;
        }

        static byte[] BuildTarHeader(
            string name,
            long size,
            byte typeFlag,
            string ustarPrefix = null,
            bool useBase256Size = false,
            bool useSignedChecksum = false,
            bool corruptChecksum = false,
            bool ustarMagic = true,
            bool forceNegativeBase256 = false)
        {
            var header = new byte[512];
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            Buffer.BlockCopy(nameBytes, 0, header, 0, Math.Min(nameBytes.Length, 100));
            Encoding.ASCII.GetBytes("0000644\0").CopyTo(header, 100);
            Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 108);
            Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 116);

            if (forceNegativeBase256)
            {
                for (int i = 0; i < 12; i++) header[124 + i] = 0xFF;
            }
            else if (useBase256Size)
            {
                header[124] = 0x80;
                long v = size;
                for (int i = 11; i >= 1; i--)
                {
                    header[124 + i] = (byte)(v & 0xFF);
                    v >>= 8;
                }
            }
            else
            {
                Encoding.ASCII.GetBytes(Convert.ToString(size, 8).PadLeft(11, '0') + "\0").CopyTo(header, 124);
            }

            Encoding.ASCII.GetBytes("00000000000\0").CopyTo(header, 136);
            for (int i = 148; i < 156; i++) header[i] = (byte)' ';
            header[156] = typeFlag;

            if (ustarMagic)
            {
                Encoding.ASCII.GetBytes("ustar\0").CopyTo(header, 257);
                Encoding.ASCII.GetBytes("00").CopyTo(header, 263);
                if (!string.IsNullOrEmpty(ustarPrefix))
                {
                    byte[] prefBytes = Encoding.UTF8.GetBytes(ustarPrefix);
                    Buffer.BlockCopy(prefBytes, 0, header, 345, Math.Min(prefBytes.Length, 155));
                }
            }

            long sum = 0;
            for (int i = 0; i < 512; i++) sum += useSignedChecksum ? (sbyte)header[i] : header[i];
            if (corruptChecksum) sum += 7;
            Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);
            return header;
        }

        static void WriteTarEntry(MemoryStream tar, byte[] header, byte[] payload)
        {
            tar.Write(header, 0, header.Length);
            if (payload != null && payload.Length > 0)
            {
                tar.Write(payload, 0, payload.Length);
                int pad = (512 - (payload.Length % 512)) % 512;
                if (pad > 0) tar.Write(new byte[pad], 0, pad);
            }
        }

        string WriteGzipBytes(string name, byte[] rawTar)
        {
            var file = Path.Combine(m_Project, name);
            using var fs = File.Create(file);
            using var gz = new GZipStream(fs, System.IO.Compression.CompressionLevel.Fastest);
            gz.Write(rawTar, 0, rawTar.Length);
            return name;
        }

        [Fact]
        public void PaxExtendedHeaderWithBinarySchilyXattrImportsCleanly()
        {
            const string guid = "11000000000000000000000000000001";
            // Apple bplist00-like payload containing embedded '\n' (0x0A), NUL (0x00), '=', and non-UTF-8 bytes (0xFF, 0xFE, 0x80).
            byte[] binaryXattr = { (byte)'b', (byte)'p', (byte)'l', (byte)'i', (byte)'s', (byte)'t', (byte)'0', (byte)'0', 0x0A, 0x00, (byte)'=', 0xFF, 0xFE, 0x80, 0x0A, 0x10 };
            byte[] paxBody = ConcatBytes(
                BuildPaxRecord("mtime", Encoding.ASCII.GetBytes("1700000000.5")),
                BuildPaxRecord("SCHILY.xattr.com.apple.metadata:kMDItemKeyphraseVersion", binaryXattr),
                BuildPaxRecord("LIBARCHIVE.xattr.com.apple.metadata:kMDItemTextContentLanguage", Encoding.ASCII.GetBytes("YnBsaXN0MDA=")));

            var tar = new MemoryStream();
            WriteTarEntry(tar, BuildTarHeader(guid + "/", 0, (byte)'5'), null);
            WriteTarEntry(tar, BuildTarHeader("PaxHeaders.0/asset", paxBody.Length, (byte)'x'), paxBody);
            byte[] assetBytes = Encoding.UTF8.GetBytes("tmp essential resource");
            WriteTarEntry(tar, BuildTarHeader(guid + "/asset", assetBytes.Length, (byte)'0'), assetBytes);
            byte[] pathBytes = Encoding.UTF8.GetBytes("Assets/TMP/Font.txt\n00");
            WriteTarEntry(tar, BuildTarHeader(guid + "/pathname", pathBytes.Length, (byte)'0'), pathBytes);
            byte[] metaBytes = Encoding.UTF8.GetBytes(Meta(guid, "xattr"));
            WriteTarEntry(tar, BuildTarHeader(guid + "/asset.meta", metaBytes.Length, (byte)'0'), metaBytes);
            tar.Write(new byte[1024], 0, 1024);

            string pkg = WriteGzipBytes("PaxXattr.unitypackage", tar.ToArray());
            AssetDatabase.ImportPackage(pkg, false);
            EditorApplication.RunEditorCallbacksNow();

            Assert.Equal(new[] { "started:PaxXattr:False", "completed:PaxXattr:False", "items:Assets/TMP/Font.txt" }, m_Events);
            Assert.Empty(m_Logs);
            Assert.Equal("tmp essential resource", File.ReadAllText(Asset("Assets/TMP/Font.txt")));
            Assert.Equal(Meta(guid, "xattr"), File.ReadAllText(Asset("Assets/TMP/Font.txt.meta")));
        }

        [Fact]
        public void PaxPathAndSizeOverridesAndGlobalHeaderImportCleanly()
        {
            const string guid1 = "22000000000000000000000000000001";
            const string guid2 = "22000000000000000000000000000002";
            byte[] binaryGlobalXattr = { 0xFF, 0x0A, 0x00, 0xFE, 0x0A };
            byte[] globalPax = ConcatBytes(
                BuildPaxRecord("SCHILY.xattr.com.apple.quarantine", binaryGlobalXattr),
                BuildPaxRecord("mtime", Encoding.ASCII.GetBytes("1700000000")));

            byte[] asset1 = Encoding.UTF8.GetBytes("overridden-via-pax-size-and-path");
            byte[] entryPax = ConcatBytes(
                BuildPaxRecord("SCHILY.xattr.com.apple.metadata:kMDItemKeyphraseLabels", new byte[] { 0x62, 0x70, 0x0A, 0xFF, 0x00 }),
                BuildPaxRecord("path", Encoding.UTF8.GetBytes("./" + guid1 + "/asset")),
                BuildPaxRecord("size", Encoding.ASCII.GetBytes(asset1.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))));

            var tar = new MemoryStream();
            // Global PAX 'g' header applies across entries and carries binary xattr.
            WriteTarEntry(tar, BuildTarHeader("pax_global_header", globalPax.Length, (byte)'g'), globalPax);
            // Non-regular entries (symlink/hardlink) skipped cleanly.
            WriteTarEntry(tar, BuildTarHeader(guid1 + "/link", 0, (byte)'2'), null);
            WriteTarEntry(tar, BuildTarHeader(guid1 + "/hardlink", 0, (byte)'1'), null);
            // Per-entry PAX 'x' overrides both header name ("placeholder_name") and header size (0).
            WriteTarEntry(tar, BuildTarHeader("PaxHeaders/e1", entryPax.Length, (byte)'x'), entryPax);
            WriteTarEntry(tar, BuildTarHeader("placeholder_name", 0, (byte)'0'), asset1);
            byte[] path1 = Encoding.UTF8.GetBytes("Assets/Pax/First.txt");
            WriteTarEntry(tar, BuildTarHeader(guid1 + "/pathname", path1.Length, (byte)'0'), path1);

            // Second entry verifies per-entry PAX overrides did NOT leak past the first entry.
            byte[] asset2 = Encoding.UTF8.GetBytes("second-entry");
            byte[] path2 = Encoding.UTF8.GetBytes("Assets/Pax/Second.txt");
            WriteTarEntry(tar, BuildTarHeader(guid2 + "/asset", asset2.Length, (byte)'0'), asset2);
            WriteTarEntry(tar, BuildTarHeader(guid2 + "/pathname", path2.Length, (byte)'0'), path2);

            // Global PAX 'g' path override cleared for a single entry by empty PAX 'x' "path=\n".
            const string guid3 = "22000000000000000000000000000003";
            byte[] globalPathPax = BuildPaxRecord("path", Encoding.UTF8.GetBytes(guid3 + "/ignored"));
            WriteTarEntry(tar, BuildTarHeader("pax_global_header", globalPathPax.Length, (byte)'g'), globalPathPax);
            byte[] clearPathPax = BuildPaxRecord("path", Array.Empty<byte>());
            byte[] asset3 = Encoding.UTF8.GetBytes("cleared-global-path");
            WriteTarEntry(tar, BuildTarHeader("PaxHeaders/clear", clearPathPax.Length, (byte)'x'), clearPathPax);
            WriteTarEntry(tar, BuildTarHeader(guid3 + "/asset", asset3.Length, (byte)'0'), asset3);
            byte[] path3 = Encoding.UTF8.GetBytes("Assets/Pax/Third.txt");
            WriteTarEntry(tar, BuildTarHeader("PaxHeaders/clear2", clearPathPax.Length, (byte)'x'), clearPathPax);
            WriteTarEntry(tar, BuildTarHeader(guid3 + "/pathname", path3.Length, (byte)'0'), path3);

            tar.Write(new byte[1024], 0, 1024);

            string pkg = WriteGzipBytes("PaxOverrides.unitypackage", tar.ToArray());
            AssetDatabase.ImportPackage(pkg, false);
            EditorApplication.RunEditorCallbacksNow();

            Assert.Equal(new[] { "started:PaxOverrides:False", "completed:PaxOverrides:False", "items:Assets/Pax/First.txt,Assets/Pax/Second.txt,Assets/Pax/Third.txt" }, m_Events);
            Assert.Empty(m_Logs);
            Assert.Equal("overridden-via-pax-size-and-path", File.ReadAllText(Asset("Assets/Pax/First.txt")));
            Assert.Equal("second-entry", File.ReadAllText(Asset("Assets/Pax/Second.txt")));
            Assert.Equal("cleared-global-path", File.ReadAllText(Asset("Assets/Pax/Third.txt")));
        }

        [Fact]
        public void GnuLongNameUstarPrefixV7Base256AndSignedChecksumImportCleanly()
        {
            const string guidGnu = "33000000000000000000000000000001";
            const string guidUstar = "33000000000000000000000000000002";
            const string guidV7 = "33000000000000000000000000000003";

            var tar = new MemoryStream();

            // 1. GNU 'L' long name (+ GNU 'K' long linkname that must not clobber 'L') + base-256 size.
            byte[] gnuLongName = Encoding.UTF8.GetBytes(guidGnu + "/asset\0");
            WriteTarEntry(tar, BuildTarHeader("././@LongLink", gnuLongName.Length, (byte)'L', ustarMagic: false), gnuLongName);
            byte[] gnuLink = Encoding.UTF8.GetBytes("ignored-link-target\0");
            WriteTarEntry(tar, BuildTarHeader("././@LongLink", gnuLink.Length, (byte)'K', ustarMagic: false), gnuLink);
            byte[] gnuAsset = Encoding.UTF8.GetBytes("gnu-base256-payload");
            WriteTarEntry(tar, BuildTarHeader("truncated_name", gnuAsset.Length, (byte)'0', useBase256Size: true, ustarMagic: false), gnuAsset);
            byte[] gnuPath = Encoding.UTF8.GetBytes("Assets/TarCompat/Gnu.txt");
            WriteTarEntry(tar, BuildTarHeader(guidGnu + "/pathname", gnuPath.Length, (byte)'0'), gnuPath);

            // 2. USTAR prefix + name split.
            byte[] ustarAsset = Encoding.UTF8.GetBytes("ustar-prefix-payload");
            WriteTarEntry(tar, BuildTarHeader("asset", ustarAsset.Length, (byte)'0', ustarPrefix: guidUstar), ustarAsset);
            byte[] ustarPath = Encoding.UTF8.GetBytes("Assets/TarCompat/Ustar.txt");
            WriteTarEntry(tar, BuildTarHeader("pathname", ustarPath.Length, (byte)'0', ustarPrefix: guidUstar), ustarPath);

            // 3. V7 regular file (typeflag == '\0') with legacy signed checksum (using a non-ASCII UTF-8 byte in header to exercise signed vs unsigned).
            byte[] v7Asset = Encoding.UTF8.GetBytes("v7-signed-payload");
            byte[] v7Header = BuildTarHeader(guidV7 + "/asset", v7Asset.Length, 0, useSignedChecksum: false, ustarMagic: false);
            // Put a high byte in the V7 uname area (unused in V7, offset 265) and compute legacy signed checksum.
            v7Header[265] = 0xE9;
            for (int i = 148; i < 156; i++) v7Header[i] = (byte)' ';
            long signedSum = 0;
            for (int i = 0; i < 512; i++) signedSum += (sbyte)v7Header[i];
            Encoding.ASCII.GetBytes(Convert.ToString(signedSum, 8).PadLeft(6, '0') + "\0 ").CopyTo(v7Header, 148);
            WriteTarEntry(tar, v7Header, v7Asset);
            byte[] v7Path = Encoding.UTF8.GetBytes("Assets/TarCompat/V7.txt");
            WriteTarEntry(tar, BuildTarHeader(guidV7 + "/pathname", v7Path.Length, 0, ustarMagic: false), v7Path);

            tar.Write(new byte[1024], 0, 1024);

            string pkg = WriteGzipBytes("TarCompat.unitypackage", tar.ToArray());
            AssetDatabase.ImportPackage(pkg, false);
            EditorApplication.RunEditorCallbacksNow();

            Assert.Equal(new[] { "started:TarCompat:False", "completed:TarCompat:False", "items:Assets/TarCompat/Gnu.txt,Assets/TarCompat/Ustar.txt,Assets/TarCompat/V7.txt" }, m_Events);
            Assert.Empty(m_Logs);
            Assert.Equal("gnu-base256-payload", File.ReadAllText(Asset("Assets/TarCompat/Gnu.txt")));
            Assert.Equal("ustar-prefix-payload", File.ReadAllText(Asset("Assets/TarCompat/Ustar.txt")));
            Assert.Equal("v7-signed-payload", File.ReadAllText(Asset("Assets/TarCompat/V7.txt")));
        }

        [Fact]
        public void CorruptAndTruncatedTarStreamsFailCleanlyWithDecompressError()
        {
            const string guid = "44000000000000000000000000000001";

            void AssertFails(string pkgName, byte[] rawBytes, bool gzip = true)
            {
                m_Events.Clear();
                m_Logs.Clear();
                string fileName;
                if (gzip)
                {
                    fileName = WriteGzipBytes(pkgName, rawBytes);
                }
                else
                {
                    fileName = pkgName;
                    File.WriteAllBytes(Path.Combine(m_Project, pkgName), rawBytes);
                }

                string expectedName = Path.GetFileNameWithoutExtension(pkgName);
                Assert.Null(PackageImports.Unpack(Path.Combine(m_Project, fileName)));
                AssetDatabase.ImportPackage(fileName, false);
                EditorApplication.RunEditorCallbacksNow();

                Assert.Equal(new[] { "failed:" + expectedName + ":Failed to unpack package contents" }, m_Events);
                Assert.Equal(Enumerable.Repeat("Error:Failed to import package with error: Couldn't decompress package", 2), m_Logs);
            }

            // 1. Corrupt tar header checksum.
            {
                var tar = new MemoryStream();
                byte[] payload = Encoding.UTF8.GetBytes("Assets/Bad.txt");
                WriteTarEntry(tar, BuildTarHeader(guid + "/pathname", payload.Length, (byte)'0', corruptChecksum: true), payload);
                tar.Write(new byte[1024], 0, 1024);
                AssertFails("BadChecksum.unitypackage", tar.ToArray());
            }

            // 2. Truncated tar header (< 512 bytes).
            AssertFails("TruncHeader.unitypackage", new byte[200]);

            // 3. Truncated entry payload (header claims 200 bytes, only 40 bytes follow).
            {
                var tar = new MemoryStream();
                byte[] hdr = BuildTarHeader(guid + "/pathname", 200, (byte)'0');
                tar.Write(hdr, 0, hdr.Length);
                tar.Write(new byte[40], 0, 40);
                AssertFails("TruncPayload.unitypackage", tar.ToArray());
            }

            // 4. Truncated skipped entry payload (preview.png claims 600 bytes, only 100 follow).
            {
                var tar = new MemoryStream();
                byte[] hdr = BuildTarHeader(guid + "/preview.png", 600, (byte)'0');
                tar.Write(hdr, 0, hdr.Length);
                tar.Write(new byte[100], 0, 100);
                AssertFails("TruncSkipped.unitypackage", tar.ToArray());
            }

            // 5. Invalid PAX record length (claims 999 bytes inside a 12-byte PAX payload).
            {
                var tar = new MemoryStream();
                byte[] badPax = Encoding.ASCII.GetBytes("999 path=a\n ");
                WriteTarEntry(tar, BuildTarHeader("PaxHeaders/bad", badPax.Length, (byte)'x'), badPax);
                byte[] pathBytes = Encoding.UTF8.GetBytes("Assets/BadPax.txt");
                WriteTarEntry(tar, BuildTarHeader(guid + "/pathname", pathBytes.Length, (byte)'0'), pathBytes);
                tar.Write(new byte[1024], 0, 1024);
                AssertFails("BadPaxLen.unitypackage", tar.ToArray());
            }

            // 6. Invalid PAX record (missing '=' and invalid terminator).
            {
                var tar = new MemoryStream();
                byte[] badPax = Encoding.ASCII.GetBytes("7 noeq\n");
                WriteTarEntry(tar, BuildTarHeader("PaxHeaders/bad2", badPax.Length, (byte)'x'), badPax);
                tar.Write(new byte[1024], 0, 1024);
                AssertFails("BadPaxNoEq.unitypackage", tar.ToArray());
            }
            {
                var tar = new MemoryStream();
                byte[] badPax = Encoding.ASCII.GetBytes("7 a=bc ");
                WriteTarEntry(tar, BuildTarHeader("PaxHeaders/bad3", badPax.Length, (byte)'x'), badPax);
                tar.Write(new byte[1024], 0, 1024);
                AssertFails("BadPaxTerm.unitypackage", tar.ToArray());
            }

            // 7. Negative base-256 entry size.
            {
                var tar = new MemoryStream();
                byte[] hdr = BuildTarHeader(guid + "/pathname", 0, (byte)'0', forceNegativeBase256: true);
                tar.Write(hdr, 0, hdr.Length);
                tar.Write(new byte[1024], 0, 1024);
                AssertFails("NegBase256.unitypackage", tar.ToArray());
            }

            // 8. Orphaned PAX 'x' header with no following entry before EOF.
            {
                var tar = new MemoryStream();
                byte[] pax = BuildPaxRecord("mtime", Encoding.ASCII.GetBytes("1700000000"));
                WriteTarEntry(tar, BuildTarHeader("PaxHeaders/orphan", pax.Length, (byte)'x'), pax);
                tar.Write(new byte[1024], 0, 1024);
                AssertFails("OrphanPax.unitypackage", tar.ToArray());
            }

            // 9. Non-numeric PAX size value.
            {
                var tar = new MemoryStream();
                byte[] pax = BuildPaxRecord("size", Encoding.ASCII.GetBytes("notanumber"));
                WriteTarEntry(tar, BuildTarHeader("PaxHeaders/badsize", pax.Length, (byte)'x'), pax);
                byte[] pathBytes = Encoding.UTF8.GetBytes("Assets/BadSize.txt");
                WriteTarEntry(tar, BuildTarHeader(guid + "/pathname", pathBytes.Length, (byte)'0'), pathBytes);
                tar.Write(new byte[1024], 0, 1024);
                AssertFails("BadPaxSize.unitypackage", tar.ToArray());
            }

            // 10. Truncated gzip file (valid gzip header cut short).
            {
                using var ms = new MemoryStream();
                using (var gz = new GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                {
                    gz.Write(new byte[1024], 0, 1024);
                }
                byte[] fullGzip = ms.ToArray();
                AssertFails("TruncGzip.unitypackage", fullGzip.Take(Math.Max(4, fullGzip.Length / 2)).ToArray(), gzip: false);
            }
        }
    }
}
