using System;
using System.IO;
using UnityEditor.iOS.Xcode;
using UnityEditor.iOS.Xcode.Extensions;
using Xunit;

namespace UnityEngine.Tests
{
    public sealed class XcodeTests
    {
        const string SamplePbxproj = @"// !$*UTF8*$!
{
	archiveVersion = 1;
	classes = {
	};
	objectVersion = 56;
	objects = {

/* Begin PBXBuildFile section */
		111111111111111111111111 /* main.mm in Sources */ = {isa = PBXBuildFile; fileRef = 222222222222222222222222; };
/* End PBXBuildFile section */

/* Begin PBXFileReference section */
		222222222222222222222222 /* main.mm */ = {isa = PBXFileReference; lastKnownFileType = sourcecode.cpp.objcpp; name = main.mm; path = Classes/main.mm; sourceTree = ""<group>""; };
/* End PBXFileReference section */

/* Begin PBXFrameworksBuildPhase section */
		333333333333333333333333 /* Frameworks */ = {
			isa = PBXFrameworksBuildPhase;
			buildActionMask = 2147483647;
			files = (
			);
			runOnlyForDeploymentPostprocessing = 0;
		};
/* End PBXFrameworksBuildPhase section */

/* Begin PBXGroup section */
		444444444444444444444444 = {
			isa = PBXGroup;
			children = (
				555555555555555555555555,
			);
			sourceTree = ""<group>"";
		};
		555555555555555555555555 = {
			isa = PBXGroup;
			children = (
				222222222222222222222222,
			);
			name = Classes;
			sourceTree = ""<group>"";
		};
/* End PBXGroup section */

/* Begin PBXNativeTarget section */
		666666666666666666666666 /* Unity-iPhone */ = {
			isa = PBXNativeTarget;
			buildConfigurationList = 777777777777777777777777;
			buildPhases = (
				888888888888888888888888,
				333333333333333333333333,
				999999999999999999999999,
			);
			buildRules = (
			);
			dependencies = (
			);
			name = ""Unity-iPhone"";
			productName = SampleApp;
			productType = ""com.apple.product-type.application"";
		};
/* End PBXNativeTarget section */

/* Begin PBXProject section */
		AAAAAAAAAAAAAAAAAAAAAAAA /* Project object */ = {
			isa = PBXProject;
			attributes = {
				LastUpgradeCheck = 1600;
			};
			buildConfigurationList = BBBBBBBBBBBBBBBBBBBBBBBB;
			mainGroup = 444444444444444444444444;
			targets = (
				666666666666666666666666,
			);
		};
/* End PBXProject section */

/* Begin PBXResourcesBuildPhase section */
		999999999999999999999999 /* Resources */ = {
			isa = PBXResourcesBuildPhase;
			buildActionMask = 2147483647;
			files = (
			);
			runOnlyForDeploymentPostprocessing = 0;
		};
/* End PBXResourcesBuildPhase section */

/* Begin PBXSourcesBuildPhase section */
		888888888888888888888888 /* Sources */ = {
			isa = PBXSourcesBuildPhase;
			buildActionMask = 2147483647;
			files = (
				111111111111111111111111,
			);
			runOnlyForDeploymentPostprocessing = 0;
		};
/* End PBXSourcesBuildPhase section */

/* Begin XCBuildConfiguration section */
		CCCCCCCCCCCCCCCCCCCCCCCC /* Release */ = {
			isa = XCBuildConfiguration;
			buildSettings = {
				OTHER_LDFLAGS = (
					""$(inherited)"",
					""-ObjC"",
				);
				PRODUCT_BUNDLE_IDENTIFIER = com.example.sample;
			};
			name = Release;
		};
		DDDDDDDDDDDDDDDDDDDDDDDD /* Release */ = {
			isa = XCBuildConfiguration;
			buildSettings = {
				ENABLE_BITCODE = NO;
			};
			name = Release;
		};
/* End XCBuildConfiguration section */

/* Begin XCConfigurationList section */
		777777777777777777777777 = {
			isa = XCConfigurationList;
			buildConfigurations = (
				CCCCCCCCCCCCCCCCCCCCCCCC,
			);
			defaultConfigurationName = Release;
		};
		BBBBBBBBBBBBBBBBBBBBBBBB = {
			isa = XCConfigurationList;
			buildConfigurations = (
				DDDDDDDDDDDDDDDDDDDDDDDD,
			);
			defaultConfigurationName = Release;
		};
/* End XCConfigurationList section */
	};
	rootObject = AAAAAAAAAAAAAAAAAAAAAAAA;
}
";

        [Fact]
        public void PlistDocumentRoundTripsSdkKeysAndSkAdNetworkItems()
        {
            string dir = Path.Combine(Path.GetTempPath(), "unbound-xcode-plist-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "Info.plist");
                var doc = new PlistDocument();
                doc.Create();
                doc.root.SetString("CFBundleIdentifier", "com.unbound.sample");
                doc.root.SetString("GADApplicationIdentifier", "ca-app-pub-3940256099942544~1458002511");
                doc.root.SetBoolean("ITSAppUsesNonExemptEncryption", false);
                doc.root.SetInteger("CustomPort", 8080);
                doc.root.SetReal("CustomScale", 1.5f);
                var skItems = doc.root.CreateArray("SKAdNetworkItems");
                skItems.AddDict().SetString("SKAdNetworkIdentifier", "cstr6suwn9.skadnetwork");
                skItems.AddDict().SetString("SKAdNetworkIdentifier", "4pfyvq9l8r.skadnetwork");
                doc.WriteToFile(path);

                var loaded = new PlistDocument();
                loaded.ReadFromFile(path);
                Assert.Equal("com.unbound.sample", loaded.root["CFBundleIdentifier"].AsString());
                Assert.Equal("ca-app-pub-3940256099942544~1458002511", loaded.root["GADApplicationIdentifier"].AsString());
                Assert.False(loaded.root["ITSAppUsesNonExemptEncryption"].AsBoolean());
                Assert.Equal(8080, loaded.root["CustomPort"].AsInteger());
                Assert.Equal(1.5f, loaded.root["CustomScale"].AsReal());
                var loadedSk = loaded.root["SKAdNetworkItems"].AsArray();
                Assert.Equal(2, loadedSk.values.Count);
                Assert.Equal("cstr6suwn9.skadnetwork", loadedSk.values[0].AsDict()["SKAdNetworkIdentifier"].AsString());
                Assert.Equal("4pfyvq9l8r.skadnetwork", loadedSk.values[1].AsDict()["SKAdNetworkIdentifier"].AsString());
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void PbxProjectEditsFrameworksFilesBuildPropertiesAndEmbeds()
        {
            string dir = Path.Combine(Path.GetTempPath(), "unbound-xcode-pbx-" + Guid.NewGuid().ToString("N"));
            string projDir = Path.Combine(dir, "Unity-iPhone.xcodeproj");
            Directory.CreateDirectory(projDir);
            try
            {
                string pbxPath = PBXProject.GetPBXProjectPath(dir);
                File.WriteAllText(pbxPath, SamplePbxproj);

                var proj = new PBXProject();
                proj.ReadFromFile(pbxPath);

                string mainGuid = proj.GetUnityMainTargetGuid();
                string fwGuid = proj.GetUnityFrameworkTargetGuid();
                Assert.Equal("666666666666666666666666", mainGuid);
                Assert.Equal(mainGuid, fwGuid);

                proj.AddFrameworkToProject(fwGuid, "AdServices.framework", weak: true);
                proj.AddFrameworkToProject(fwGuid, "StoreKit.framework", weak: false);
                Assert.True(proj.ContainsFramework(fwGuid, "AdServices.framework"));
                Assert.True(proj.ContainsFramework(fwGuid, "StoreKit.framework"));

                string plistFileGuid = proj.AddFile("GoogleService-Info.plist", "GoogleService-Info.plist", PBXSourceTree.Source);
                proj.AddFileToBuild(mainGuid, plistFileGuid);
                Assert.True(proj.ContainsFileByProjectPath("GoogleService-Info.plist"));

                string xcFwGuid = proj.AddFile("Frameworks/CustomSDK.xcframework", "Frameworks/CustomSDK.xcframework", PBXSourceTree.Source);
                proj.AddFileToEmbedFrameworks(mainGuid, xcFwGuid, fwGuid);

                proj.AddBuildProperty(fwGuid, "OTHER_LDFLAGS", "-lsqlite3");
                proj.SetBuildProperty(mainGuid, "ENABLE_BITCODE", "NO");
                proj.SetTeamId(mainGuid, "ABCDE12345");
                proj.WriteToFile(pbxPath);

                var reloaded = new PBXProject();
                reloaded.ReadFromFile(pbxPath);
                Assert.True(reloaded.ContainsFramework(mainGuid, "AdServices.framework"));
                Assert.True(reloaded.ContainsFramework(mainGuid, "StoreKit.framework"));
                Assert.True(reloaded.ContainsFileByProjectPath("GoogleService-Info.plist"));
                Assert.Contains("-lsqlite3", reloaded.GetBuildPropertyForAnyConfig(mainGuid, "OTHER_LDFLAGS"));
                Assert.Equal("NO", reloaded.GetBuildPropertyForAnyConfig(mainGuid, "ENABLE_BITCODE"));
                Assert.Equal("ABCDE12345", reloaded.GetBuildPropertyForAnyConfig(mainGuid, "DEVELOPMENT_TEAM"));

                // Test ProjectCapabilityManager adding PushNotifications & BackgroundModes.
                var capMgr = new ProjectCapabilityManager(pbxPath, "Unity-iPhone.entitlements", null, mainGuid);
                capMgr.AddPushNotifications(development: false);
                capMgr.AddBackgroundModes(BackgroundModesOptions.RemoteNotifications);
                capMgr.WriteToFile();

                Assert.True(File.Exists(Path.Combine(dir, "Unity-iPhone.entitlements")));
                var ent = new PlistDocument();
                ent.ReadFromFile(Path.Combine(dir, "Unity-iPhone.entitlements"));
                Assert.Equal("production", ent.root["aps-environment"].AsString());

                var info = new PlistDocument();
                info.ReadFromFile(Path.Combine(dir, "Info.plist"));
                Assert.Equal("remote-notification", info.root["UIBackgroundModes"].AsArray().values[0].AsString());
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void PBXProject_InternalPostprocessCompatMembers_AndFileTypeUtilsWork()
        {
            var proj = new PBXProject();
            proj.ReadFromString(SamplePbxproj);

            // FileTypeUtils exposes Xcode extension metadata used by postprocess reflection helpers.
            var fileTypeUtils = typeof(PBXProject).Assembly.GetType("UnityEditor.iOS.Xcode.PBX.FileTypeUtils");
            Assert.NotNull(fileTypeUtils);
            var typesField = fileTypeUtils.GetField("types", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            Assert.NotNull(typesField);
            var typesDict = Assert.IsAssignableFrom<System.Collections.IDictionary>(typesField.GetValue(null));
            Assert.True(typesDict.Contains("xcframework"));
            Assert.True(typesDict.Contains("framework"));
            Assert.True(typesDict.Contains("a"));
            Assert.True(typesDict.Contains("tbd"));

            // AddBuildFileImpl adds a PBXBuildFile entry for an added file reference into the target's build phase.
            string targetGuid = proj.GetUnityMainTargetGuid();
            string fileGuid = proj.AddFile("Frameworks/Extra.framework", "Frameworks/Extra.framework", PBXSourceTree.Source);
            var addBuildFileImpl = typeof(PBXProject).GetMethod("AddBuildFileImpl", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(addBuildFileImpl);
            addBuildFileImpl.Invoke(proj, new object[] { targetGuid, fileGuid, false, null });
            Assert.Contains(fileGuid, proj.WriteToString());

            // Internal project.project.entitlementsFile stays synchronized with CODE_SIGN_ENTITLEMENTS and ReadFromString.
            var projectProp = typeof(PBXProject).GetProperty("project", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(projectProp);
            object projData = projectProp.GetValue(proj);
            Assert.NotNull(projData);
            var innerProjectProp = projData.GetType().GetProperty("project", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(innerProjectProp);
            object innerProject = innerProjectProp.GetValue(projData);
            Assert.NotNull(innerProject);
            var entField = innerProject.GetType().GetField("entitlementsFile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(entField);
            Assert.Null(entField.GetValue(innerProject));

            // Setting CODE_SIGN_ENTITLEMENTS synchronizes entitlementsFile and survives ReadFromString round-trip.
            proj.SetBuildProperty(targetGuid, "CODE_SIGN_ENTITLEMENTS", "Unity-iPhone/App.entitlements");
            Assert.Equal("Unity-iPhone/App.entitlements", entField.GetValue(innerProject));
            Assert.Equal("Unity-iPhone/App.entitlements", proj.GetEntitlementFilePathForTarget(targetGuid));

            var reloaded = new PBXProject();
            reloaded.ReadFromString(proj.WriteToString());
            object reloadedInner = innerProjectProp.GetValue(projectProp.GetValue(reloaded));
            Assert.Equal("Unity-iPhone/App.entitlements", entField.GetValue(reloadedInner));

            // Fallback: assigning entitlementsFile directly is surfaced by GetEntitlementFilePathForTarget when no config property is set.
            var fallbackProj = new PBXProject();
            fallbackProj.ReadFromString(SamplePbxproj);
            object fallbackInner = innerProjectProp.GetValue(projectProp.GetValue(fallbackProj));
            entField.SetValue(fallbackInner, "Fallback.entitlements");
            Assert.Equal("Fallback.entitlements", fallbackProj.GetEntitlementFilePathForTarget(fallbackProj.GetUnityMainTargetGuid()));
        }

        [Fact]
        public void PBXProject_AddFileToBuild_SkipsNonBuildableModuleMapsAndEntitlements()
        {
            var proj = new PBXProject();
            proj.ReadFromString(SamplePbxproj);
            string mainGuid = proj.GetUnityMainTargetGuid();

            Assert.True(PBXProject.IsKnownExtension(".modulemap"));
            Assert.False(PBXProject.IsBuildable(".modulemap"));
            Assert.False(PBXProject.IsBuildable(".entitlements"));

            string mmGuid = proj.AddFile("Libraries/Plugin/module.modulemap", "Libraries/Plugin/module.modulemap", PBXSourceTree.Source);
            string entGuid = proj.AddFile("Unity-iPhone/App.entitlements", "Unity-iPhone/App.entitlements", PBXSourceTree.Source);
            proj.AddFileToBuild(mainGuid, mmGuid);
            proj.AddFileToBuild(mainGuid, entGuid);

            string pbx = proj.WriteToString();
            Assert.Contains(mmGuid, pbx);
            Assert.Contains(entGuid, pbx);
            Assert.DoesNotContain("module.modulemap in Resources", pbx);
            Assert.DoesNotContain("App.entitlements in Resources", pbx);
            Assert.DoesNotContain($"fileRef = {mmGuid}", pbx);
            Assert.DoesNotContain($"fileRef = {entGuid}", pbx);
        }
    }
}
