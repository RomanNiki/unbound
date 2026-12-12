using System;
using System.IO;

namespace UnityEditor.iOS.Xcode
{
    [Serializable]
    [Flags]
    public enum BackgroundModesOptions
    {
        None = 0,
        AudioAirplayPiP = 1,
        LocationUpdates = 2,
        VoiceOverIP = 4,
        NewsstandDownloads = 8,
        ExternalAccessoryCommunication = 16,
        UsesBluetoothLEAccessory = 32,
        ActsAsABluetoothLEAccessory = 64,
        BackgroundFetch = 128,
        RemoteNotifications = 256,
        Processing = 512,
        NearbyInteraction = 1024,
        NetworkAuthentication = 2048,
        PushToTalk = 4096,
    }

    public sealed partial class PBXCapabilityType
    {
        readonly bool m_RequiresEntitlements;
        readonly string[] m_Frameworks;
        readonly bool m_OptionalFramework;

        public bool optionalFramework => m_OptionalFramework;
        public string[] frameworks => m_Frameworks;
        public bool requiresEntitlements => m_RequiresEntitlements;

        public PBXCapabilityType(bool requiresEntitlements, string framework = null, bool optionalFramework = false)
        {
            m_RequiresEntitlements = requiresEntitlements;
            m_Frameworks = string.IsNullOrEmpty(framework) ? Array.Empty<string>() : new[] { framework };
            m_OptionalFramework = optionalFramework;
        }

        public PBXCapabilityType(bool requiresEntitlements, string[] frameworks, bool optionalFrameworks = false)
        {
            m_RequiresEntitlements = requiresEntitlements;
            m_Frameworks = frameworks ?? Array.Empty<string>();
            m_OptionalFramework = optionalFrameworks;
        }

        public static readonly PBXCapabilityType ApplePay = new PBXCapabilityType(true, "PassKit.framework");
        public static readonly PBXCapabilityType AppGroups = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType AssociatedDomains = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType BackgroundModes = new PBXCapabilityType(false);
        public static readonly PBXCapabilityType DataProtection = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType GameCenter = new PBXCapabilityType(false, "GameKit.framework");
        public static readonly PBXCapabilityType HealthKit = new PBXCapabilityType(true, "HealthKit.framework");
        public static readonly PBXCapabilityType HomeKit = new PBXCapabilityType(true, "HomeKit.framework");
        public static readonly PBXCapabilityType iCloud = new PBXCapabilityType(true, "CloudKit.framework", true);
        public static readonly PBXCapabilityType InAppPurchase = new PBXCapabilityType(false, "StoreKit.framework");
        public static readonly PBXCapabilityType InterAppAudio = new PBXCapabilityType(true, "AudioToolbox.framework");
        public static readonly PBXCapabilityType KeychainSharing = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType Maps = new PBXCapabilityType(false, "MapKit.framework");
        public static readonly PBXCapabilityType PersonalVPN = new PBXCapabilityType(true, "NetworkExtension.framework");
        public static readonly PBXCapabilityType PushNotifications = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType Siri = new PBXCapabilityType(true, "Intents.framework");
        public static readonly PBXCapabilityType Wallet = new PBXCapabilityType(true, "PassKit.framework");
        public static readonly PBXCapabilityType WirelessAccessoryConfiguration = new PBXCapabilityType(true, "ExternalAccessory.framework");
        public static readonly PBXCapabilityType AccessWiFiInformation = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType SignInWithApple = new PBXCapabilityType(true, "AuthenticationServices.framework", true);
        public static readonly PBXCapabilityType GameControllersTVOS = new PBXCapabilityType(false, "GameController.framework");
        public static readonly PBXCapabilityType AppAttest = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType ApplePayLaterMerchandising = new PBXCapabilityType(false);
        public static readonly PBXCapabilityType AutoFillCredentialProvider = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType ClassKit = new PBXCapabilityType(true, "ClassKit.framework");
        public static readonly PBXCapabilityType CommunicationNotifications = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType ExtendedVirtualAddressing = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType FamilyControls = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType FileProviderTestingMode = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType Fonts = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType GroupActivities = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType HealthKitEstimateRecalibration = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType Hotspot = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType MDMManagedAssociatedDomains = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType Multipath = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType NearFieldCommunication = new PBXCapabilityType(true, "CoreNFC.framework");
        public static readonly PBXCapabilityType NetworkExtensions = new PBXCapabilityType(true, "NetworkExtension.framework");
        public static readonly PBXCapabilityType SensitiveContentAnalysis = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType TapToPresentIDOniPhone = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType TimeSensitiveNotifications = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType NetworkSlicing5G = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType AppTransportSecurityException = new PBXCapabilityType(false);
        public static readonly PBXCapabilityType DriverKitCommunicatesWithDrivers = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType GameControllers = new PBXCapabilityType(false, "GameController.framework");
        public static readonly PBXCapabilityType IncreasedMemoryLimit = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType MatterAllowSetupPayload = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType MessagesCollaboration = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType PushToTalk = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType ShallowDepthAndPressure = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType SharedWithYou = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType SustainedExecution = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType WeatherKit = new PBXCapabilityType(true, "WeatherKit.framework");
        public static readonly PBXCapabilityType JournalingSuggestions = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType ManageThreadNetworkCredentials = new PBXCapabilityType(true);
        public static readonly PBXCapabilityType ManagedAppInstallationUI = new PBXCapabilityType(true);
    }

    public partial class ProjectCapabilityManager
    {
        readonly string m_BuildPath;
        readonly string m_TargetGuid;
        readonly string m_PBXProjectPath;
        readonly string m_EntitlementFilePath;
        PlistDocument m_Entitlements;
        PlistDocument m_InfoPlist;
        protected internal PBXProject project;

        public PlistDocument Entitlements => GetOrCreateEntitlementDoc();

        public ProjectCapabilityManager(string pbxProjectPath, string entitlementFilePath, string targetName = null, string targetGuid = null)
        {
            m_PBXProjectPath = pbxProjectPath;
            m_EntitlementFilePath = entitlementFilePath;
            m_BuildPath = Path.GetDirectoryName(Path.GetDirectoryName(pbxProjectPath ?? string.Empty)) ?? string.Empty;

            project = new PBXProject();
            if (!string.IsNullOrEmpty(pbxProjectPath) && File.Exists(pbxProjectPath))
                project.ReadFromFile(pbxProjectPath);

            m_TargetGuid = !string.IsNullOrEmpty(targetGuid)
                ? targetGuid
                : (!string.IsNullOrEmpty(targetName) ? project.TargetGuidByName(targetName) : project.GetUnityMainTargetGuid());
        }

        internal ProjectCapabilityManager(PBXProject _project, string entitlementFilePath, string targetName = null, string targetGuid = null)
        {
            project = _project ?? new PBXProject();
            m_EntitlementFilePath = entitlementFilePath;
            m_BuildPath = string.Empty;
            m_TargetGuid = !string.IsNullOrEmpty(targetGuid)
                ? targetGuid
                : (!string.IsNullOrEmpty(targetName) ? project.TargetGuidByName(targetName) : project.GetUnityMainTargetGuid());
        }

        PlistDocument GetOrCreateEntitlementDoc()
        {
            if (m_Entitlements != null) return m_Entitlements;
            m_Entitlements = new PlistDocument();
            string fullPath = ResolveEntitlementsPath();
            if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath))
                m_Entitlements.ReadFromFile(fullPath);
            else
                m_Entitlements.Create();
            return m_Entitlements;
        }

        PlistDocument GetOrCreateInfoDoc()
        {
            if (m_InfoPlist != null) return m_InfoPlist;
            m_InfoPlist = new PlistDocument();
            string infoPath = Path.Combine(m_BuildPath, "Info.plist");
            if (File.Exists(infoPath))
                m_InfoPlist.ReadFromFile(infoPath);
            else
                m_InfoPlist.Create();
            return m_InfoPlist;
        }

        string ResolveEntitlementsPath()
        {
            if (string.IsNullOrEmpty(m_EntitlementFilePath)) return null;
            return Path.IsPathRooted(m_EntitlementFilePath)
                ? m_EntitlementFilePath
                : Path.Combine(m_BuildPath, m_EntitlementFilePath);
        }

        public void WriteToFile()
        {
            if (!string.IsNullOrEmpty(m_PBXProjectPath))
                project.WriteToFile(m_PBXProjectPath);
            if (m_Entitlements != null)
            {
                string path = ResolveEntitlementsPath();
                if (!string.IsNullOrEmpty(path))
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    m_Entitlements.WriteToFile(path);
                }
            }
            if (m_InfoPlist != null && !string.IsNullOrEmpty(m_BuildPath))
            {
                m_InfoPlist.WriteToFile(Path.Combine(m_BuildPath, "Info.plist"));
            }
        }

        public void AddPushNotifications(bool development)
        {
            project.AddCapability(m_TargetGuid, PBXCapabilityType.PushNotifications, m_EntitlementFilePath);
            GetOrCreateEntitlementDoc().root.SetString("aps-environment", development ? "development" : "production");
        }

        public void AddInAppPurchase()
        {
            project.AddCapability(m_TargetGuid, PBXCapabilityType.InAppPurchase);
        }

        public void AddGameCenter()
        {
            project.AddCapability(m_TargetGuid, PBXCapabilityType.GameCenter);
            var info = GetOrCreateInfoDoc();
            var caps = info.root["UIRequiredDeviceCapabilities"] as PlistElementArray
                ?? info.root.CreateArray("UIRequiredDeviceCapabilities");
            bool has = false;
            foreach (var v in caps.values)
                if (v is PlistElementString s && s.value == "gamekit") { has = true; break; }
            if (!has) caps.AddString("gamekit");
        }

        public void AddSignInWithApple()
        {
            project.AddCapability(m_TargetGuid, PBXCapabilityType.SignInWithApple, m_EntitlementFilePath, addOptionalFramework: true);
            var arr = GetOrCreateEntitlementDoc().root.CreateArray("com.apple.developer.applesignin");
            arr.AddString("Default");
        }

        public void AddAssociatedDomains(string[] domains)
        {
            project.AddCapability(m_TargetGuid, PBXCapabilityType.AssociatedDomains, m_EntitlementFilePath);
            var arr = GetOrCreateEntitlementDoc().root.CreateArray("com.apple.developer.associated-domains");
            if (domains != null)
            {
                foreach (var d in domains)
                    if (!string.IsNullOrEmpty(d))
                        arr.AddString(d);
            }
        }

        public void AddAppGroups(string[] groups)
        {
            project.AddCapability(m_TargetGuid, PBXCapabilityType.AppGroups, m_EntitlementFilePath);
            var arr = GetOrCreateEntitlementDoc().root.CreateArray("com.apple.security.application-groups");
            if (groups != null)
            {
                foreach (var g in groups)
                    if (!string.IsNullOrEmpty(g))
                        arr.AddString(g);
            }
        }

        public void AddKeychainSharing(string[] accessGroups)
        {
            project.AddCapability(m_TargetGuid, PBXCapabilityType.KeychainSharing, m_EntitlementFilePath);
            var arr = GetOrCreateEntitlementDoc().root.CreateArray("keychain-access-groups");
            if (accessGroups != null)
            {
                foreach (var g in accessGroups)
                    if (!string.IsNullOrEmpty(g))
                        arr.AddString(g);
            }
        }

        public void AddBackgroundModes(BackgroundModesOptions options)
        {
            project.AddCapability(m_TargetGuid, PBXCapabilityType.BackgroundModes);
            var info = GetOrCreateInfoDoc();
            var arr = info.root["UIBackgroundModes"] as PlistElementArray ?? info.root.CreateArray("UIBackgroundModes");
            void AddIf(BackgroundModesOptions flag, string mode)
            {
                if ((options & flag) == 0) return;
                foreach (var v in arr.values)
                    if (v is PlistElementString s && s.value == mode) return;
                arr.AddString(mode);
            }
            AddIf(BackgroundModesOptions.AudioAirplayPiP, "audio");
            AddIf(BackgroundModesOptions.LocationUpdates, "location");
            AddIf(BackgroundModesOptions.VoiceOverIP, "voip");
            AddIf(BackgroundModesOptions.NewsstandDownloads, "newsstand-content");
            AddIf(BackgroundModesOptions.ExternalAccessoryCommunication, "external-accessory");
            AddIf(BackgroundModesOptions.UsesBluetoothLEAccessory, "bluetooth-central");
            AddIf(BackgroundModesOptions.ActsAsABluetoothLEAccessory, "bluetooth-peripheral");
            AddIf(BackgroundModesOptions.BackgroundFetch, "fetch");
            AddIf(BackgroundModesOptions.RemoteNotifications, "remote-notification");
            AddIf(BackgroundModesOptions.Processing, "processing");
            AddIf(BackgroundModesOptions.NearbyInteraction, "nearby-interaction");
            AddIf(BackgroundModesOptions.NetworkAuthentication, "network-authentication");
            AddIf(BackgroundModesOptions.PushToTalk, "push-to-talk");
        }
    }
}
