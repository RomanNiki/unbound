using System;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Unbound.Runtime;
using UnityEngine.UIElements;

namespace UnityEditor.Connect
{
    internal enum COPPACompliance
    {
        COPPAUndefined = 0,
        COPPACompliant = 1,
        COPPANotCompliant = 2,
    }

    internal enum CloudConfigUrl
    {
        CloudCore = 0,
        CloudCollab = 1,
        CloudWebauth = 2,
        CloudLogin = 3,
        CloudLicense = 4,
        CloudActivation = 5,
        CloudIdentity = 6,
        CloudPortal = 7,
        CloudPerfEvents = 8,
        CloudAdsDashboard = 9,
        CloudServicesDashboard = 10,
        CloudPackagesApi = 11,
        CloudPackagesKey = 12,
        CloudAssetStoreUrl = 13,
    }

    internal partial struct ConnectInfo
    {
        internal bool m_Initialized;
        internal bool m_Ready;
        internal bool m_Online;
        internal bool m_LoggedIn;
        internal bool m_WorkOffline;
        internal bool m_ShowLoginWindow;
        internal bool m_Error;
        internal string m_LastErrorMsg;
        internal bool m_Maintenance;

        public bool initialized => m_Initialized;
        public bool ready => m_Ready;
        public bool loggedIn => m_LoggedIn;
        public bool workOffline => m_WorkOffline;
        public bool showLoginWindow => m_ShowLoginWindow;
        public bool error => m_Error;
        public string lastErrorMsg => m_LastErrorMsg;
        public bool maintenance => m_Maintenance;
    }

    internal partial struct ProjectInfo
    {
        internal bool m_Valid;
        internal bool m_BuildAllowed;
        internal bool m_ProjectBound;
        internal string m_ProjectId;
        internal string m_ProjectGUID;
        internal string m_ProjectName;
        internal string m_OrganizationId;
        internal string m_OrganizationName;
        internal string m_OrganizationForeignKey;
        internal CoppaCompliance m_COPPA;
        internal bool m_CoppaLock;
        internal bool m_MoveLock;

        public bool valid => m_Valid;
        public bool buildAllowed => m_BuildAllowed;
        public bool projectBound => m_ProjectBound;
        public string projectId => m_ProjectId;
        public string projectGUID => m_ProjectGUID;
        public string projectName => m_ProjectName;
        public string organizationId => m_OrganizationId;
        public string organizationName => m_OrganizationName;
        public string organizationForeignKey => m_OrganizationForeignKey;
        public CoppaCompliance COPPA => m_COPPA;
        public bool coppaLock => m_CoppaLock;
        public bool moveLock => m_MoveLock;
    }

    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    internal partial class UserInfo
    {
        internal bool m_Valid;
        internal string m_UserId;
        internal string m_UserName;
        internal string m_DisplayName;
        internal string m_PrimaryOrg;
        internal bool m_Whitelisted = true;
        internal string m_OrganizationForeignKeys;
        internal string m_AccessToken;
        internal string[] m_OrganizationNames;

        public UserInfo() { }

        public bool valid => m_Valid;
        public string userId => m_UserId;
        public string userName => m_UserName;
        public string displayName => m_DisplayName;
        public string primaryOrg => m_PrimaryOrg;
        public bool whitelisted => m_Whitelisted;
        public string organizationForeignKeys => m_OrganizationForeignKeys;
        public string accessToken => m_AccessToken;
        public string[] organizationNames => m_OrganizationNames;
    }

    internal delegate void StateChangedDelegate(ConnectInfo state);
    internal delegate void ProjectRefreshedDelegate(ProjectInfo state);
    internal delegate void ProjectStateChangedDelegate(ProjectInfo state);
    internal delegate void UserStateChangedDelegate(UserInfo state);

    /// <summary>
    /// Unbound's offline/unauthenticated Unity Connect state matching the unauthenticated
    /// Unity 6000.0.71f1 Editor (measured: tests/projects/xrservices, uc.*).
    /// </summary>
    [InitializeOnLoad]
    internal partial class UnityConnect
    {
        static readonly UnityConnect s_Instance = new UnityConnect();
        internal readonly UserInfo m_UserInfo = new UserInfo
        {
            m_Valid = false,
            m_UserId = "anonymous",
            m_UserName = "anonymous",
            m_DisplayName = "anonymous",
            m_PrimaryOrg = "",
            m_Whitelisted = false,
            m_OrganizationForeignKeys = "",
            m_AccessToken = "",
            m_OrganizationNames = Array.Empty<string>(),
        };
        internal readonly ProjectInfo m_ProjectInfo = new ProjectInfo
        {
            m_Valid = false,
            m_BuildAllowed = false,
            m_ProjectBound = false,
            m_ProjectId = "",
            m_ProjectGUID = "",
            m_ProjectName = "",
            m_OrganizationId = "",
            m_OrganizationName = "",
            m_OrganizationForeignKey = "",
            m_COPPA = CoppaCompliance.CoppaUndefined,
            m_CoppaLock = false,
            m_MoveLock = false,
        };
        readonly ConnectInfo m_ConnectInfo = new ConnectInfo
        {
            m_Initialized = true,
            m_Ready = true,
            m_Online = false,
            m_LoggedIn = false,
            m_WorkOffline = false,
            m_ShowLoginWindow = false,
            m_Error = false,
            m_LastErrorMsg = "",
            m_Maintenance = false,
        };

        UnityConnect() { }

        static bool Measured(string member)
        {
            if (Compat.EditorUnityConnectMeasured) return true;
            Stubs.NotImplemented("UnityEditor.Connect.UnityConnect." + member);
            return false;
        }

        public static UnityConnect instance => s_Instance;
        public static bool preferencesEnabled => Measured(nameof(preferencesEnabled)) && false;
        public static bool skipMissingUPID => Measured(nameof(skipMissingUPID)) && false;

        public bool loggedIn => Measured(nameof(loggedIn)) && m_ConnectInfo.loggedIn;
        public bool projectValid => Measured(nameof(projectValid)) && m_ProjectInfo.valid;
        public bool workingOffline => Measured(nameof(workingOffline)) && m_ConnectInfo.workOffline;
        public string configuration => Measured(nameof(configuration)) ? "production" : default;
        public bool isDisableServicesWindow => Measured(nameof(isDisableServicesWindow)) && false;
        public bool isDisableUserLogin => Measured(nameof(isDisableUserLogin)) && false;
        public string lastErrorMessage => Measured(nameof(lastErrorMessage)) ? "Unknown Unity Connect error (0). Please contact support at support@unity.com" : default;
        public int lastErrorCode => Measured(nameof(lastErrorCode)) ? 0 : default;
        public UserInfo userInfo => Measured(nameof(userInfo)) ? m_UserInfo : default;
        public bool isUserInfoReady => Measured(nameof(isUserInfoReady)) && false;
        public ProjectInfo projectInfo => Measured(nameof(projectInfo)) ? m_ProjectInfo : default;
        public ConnectInfo connectInfo => Measured(nameof(connectInfo)) ? m_ConnectInfo : default;
        public bool canBuildWithUPID => Measured(nameof(canBuildWithUPID));

        public ProjectInfo GetProjectInfo() => Measured(nameof(GetProjectInfo)) ? m_ProjectInfo : default;
        public UserInfo GetUserInfo() => Measured(nameof(GetUserInfo)) ? m_UserInfo : default;
        public ConnectInfo GetConnectInfo() => Measured(nameof(GetConnectInfo)) ? m_ConnectInfo : default;
        public string GetEnvironment() => Measured(nameof(GetEnvironment)) ? "production" : default;
        public string GetAPIVersion() => Measured(nameof(GetAPIVersion)) ? "0.2" : default;
        public string GetUserId() => Measured(nameof(GetUserId)) ? m_UserInfo.userId : default;
        public string GetUserName() => Measured(nameof(GetUserName)) ? m_UserInfo.userName : default;
        public string GetUserDisplayName() => Measured(nameof(GetUserDisplayName)) ? m_UserInfo.displayName : default;
        public string GetAccessToken() => Measured(nameof(GetAccessToken)) ? m_UserInfo.accessToken : default;
        public string GetProjectGUID() => Measured(nameof(GetProjectGUID)) ? m_ProjectInfo.projectGUID : default;
        public string GetProjectName() => Measured(nameof(GetProjectName)) ? m_ProjectInfo.projectName : default;
        public string GetOrganizationId() => Measured(nameof(GetOrganizationId)) ? m_ProjectInfo.organizationId : default;
        public string GetOrganizationName() => Measured(nameof(GetOrganizationName)) ? m_ProjectInfo.organizationName : default;
        public string GetOrganizationForeignKey() => Measured(nameof(GetOrganizationForeignKey)) ? m_ProjectInfo.organizationForeignKey : default;

        StateChangedDelegate m_StateChanged;
        ProjectRefreshedDelegate m_ProjectRefreshed;
        ProjectStateChangedDelegate m_ProjectStateChanged;
        UserStateChangedDelegate m_UserStateChanged;

        public event StateChangedDelegate StateChanged
        {
            add { if (Measured(nameof(StateChanged))) m_StateChanged += value; }
            remove { m_StateChanged -= value; }
        }

        public event ProjectRefreshedDelegate ProjectRefreshed
        {
            add { if (Measured(nameof(ProjectRefreshed))) m_ProjectRefreshed += value; }
            remove { m_ProjectRefreshed -= value; }
        }

        public event ProjectStateChangedDelegate ProjectStateChanged
        {
            add { if (Measured(nameof(ProjectStateChanged))) m_ProjectStateChanged += value; }
            remove { m_ProjectStateChanged -= value; }
        }

        public event UserStateChangedDelegate UserStateChanged
        {
            add { if (Measured(nameof(UserStateChanged))) m_UserStateChanged += value; }
            remove { m_UserStateChanged -= value; }
        }

        internal static void RemoveDomainDelegates(AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            s_Instance.m_StateChanged = StripDelegate(s_Instance.m_StateChanged, oldContext);
            s_Instance.m_ProjectRefreshed = StripDelegate(s_Instance.m_ProjectRefreshed, oldContext);
            s_Instance.m_ProjectStateChanged = StripDelegate(s_Instance.m_ProjectStateChanged, oldContext);
            s_Instance.m_UserStateChanged = StripDelegate(s_Instance.m_UserStateChanged, oldContext);
        }

        static T StripDelegate<T>(T current, AssemblyLoadContext oldContext) where T : Delegate
        {
            if (current == null) return null;
            Delegate kept = null;
            foreach (var item in current.GetInvocationList())
                if (!GameDomain.BelongsTo(item, oldContext))
                    kept = Delegate.Combine(kept, item);
            return (T)kept;
        }
    }

    public partial interface IProjectEditorDrawer
    {
        VisualElement GetVisualElement();
        event Action stateChangeButtonFired;
    }

    /// <summary>
    /// Project settings COPPA compliance drawer UI wrapper (measured: tests/projects/xrservices, drawer.coppa).
    /// </summary>
    public partial class CoppaDrawer : IProjectEditorDrawer, IDisposable
    {
        VisualElement m_Root;
        bool m_Disposed;

        public CoppaDrawer()
        {
            Stubs.Ignored("UnityEditor.Connect.CoppaDrawer", "creates a minimal VisualElement/TemplateContainer placeholder without UXML controls or button callbacks");
            m_Root = new VisualElement();
            m_Root.Add(new TemplateContainer());
        }

        public VisualElement GetVisualElement() => m_Root;

        public void Dispose()
        {
            if (m_Disposed) return;
            m_Disposed = true;
            m_Root = null;
            stateChangeButtonFired = null;
            exceptionCallback = null;
        }

#pragma warning disable CS0067
        public event Action stateChangeButtonFired;
        public event Action<CoppaCompliance, Exception> exceptionCallback;
#pragma warning restore CS0067
    }

    /// <summary>
    /// Project settings cloud project bind drawer UI wrapper (measured: tests/projects/xrservices, drawer.bind).
    /// </summary>
    public partial class ProjectBindDrawer : IProjectEditorDrawer, IDisposable
    {
        VisualElement m_Root;
        bool m_Disposed;

        public ProjectBindDrawer()
        {
            Stubs.Ignored("UnityEditor.Connect.ProjectBindDrawer", "creates a minimal VisualElement/TemplateContainer placeholder without UXML controls or button callbacks");
            m_Root = new VisualElement();
            m_Root.Add(new TemplateContainer());
        }

        public VisualElement GetVisualElement() => m_Root;

        public void Dispose()
        {
            if (m_Disposed) return;
            m_Disposed = true;
            m_Root = null;
            stateChangeButtonFired = null;
            exceptionCallback = null;
        }

#pragma warning disable CS0067
        public event Action stateChangeButtonFired;
        public event Action<Exception> exceptionCallback;
#pragma warning restore CS0067
    }
}
