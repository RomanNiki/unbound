// Android permissions and the application object as the Editor on a desktop answers them: every
// permission counts as granted, requests do nothing and call nothing back, and there is no
// activity, context or player object.
using System;

namespace UnityEngine.Android
{
    public partial struct Permission
    {
        const int PermissionGrantedResult = 0;

        public static bool ShouldShowRequestPermissionRationale(string permission)
        {
            if (string.IsNullOrEmpty(permission)) return false;
            if (!AndroidBridge.IsActive) return true;
            try
            {
                using var activity = AndroidApplication.currentActivity;
                return activity != null && activity.Call<bool>("shouldShowRequestPermissionRationale", permission);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool HasUserAuthorizedPermission(string permission)
        {
            if (string.IsNullOrEmpty(permission)) return false;
            if (!AndroidBridge.IsActive) return true;
            try
            {
                using var activity = AndroidApplication.currentActivity;
                return activity != null && activity.Call<int>("checkSelfPermission", permission) == PermissionGrantedResult;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void RequestUserPermission(string permission) => RequestUserPermission(permission, null);

        public static void RequestUserPermissions(string[] permissions) => RequestUserPermissions(permissions, null);

        public static void RequestUserPermission(string permission, PermissionCallbacks callbacks)
        {
            if (string.IsNullOrEmpty(permission)) return;
            RequestUserPermissions(new[] { permission }, callbacks);
        }

        public static void RequestUserPermissions(string[] permissions, PermissionCallbacks callbacks)
        {
            if (!AndroidBridge.IsActive || permissions == null || permissions.Length == 0) return;
            var pending = new System.Collections.Generic.List<string>(permissions.Length);
            for (int i = 0; i < permissions.Length; i++)
            {
                string perm = permissions[i];
                if (string.IsNullOrEmpty(perm)) continue;
                if (HasUserAuthorizedPermission(perm))
                    callbacks?.RaiseGranted(perm);
                else
                    pending.Add(perm);
            }
            if (pending.Count == 0) return;
            var toRequest = pending.ToArray();
            AndroidApplication.InvokeOnUIThread(() =>
            {
                try
                {
                    using var activity = AndroidApplication.currentActivity;
                    activity?.Call("requestPermissions", toRequest, 0x554E42);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: Android permission request failed: {e.Message}");
                    if (callbacks != null)
                        AndroidApplication.InvokeOnUnityMainThread(() =>
                        {
                            for (int i = 0; i < toRequest.Length; i++)
                                callbacks.RaiseDenied(toRequest[i]);
                        });
                }
            });
        }
    }

    /// <summary>The Java callback a permission request reports to; Unity's player calls it with
    /// the permission's name.</summary>
    public partial class PermissionCallbacks : AndroidJavaProxy
    {
        public PermissionCallbacks() : base("com.unity3d.player.IPermissionRequestCallbacks") { }

        public event Action<string> PermissionGranted;
        public event Action<string> PermissionDenied;
        [global::System.@ObsoleteAttribute("Unreliable. Query ShouldShowRequestPermissionRationale and use PermissionDenied event.", false)]
        public event Action<string> PermissionDeniedAndDontAskAgain;
        public event Action<string> PermissionRequestDismissed;

        internal void RaiseGranted(string permission) => PermissionGranted?.Invoke(permission);
        internal void RaiseDenied(string permission) => PermissionDenied?.Invoke(permission);

        public override IntPtr Invoke(string methodName, IntPtr javaArgs)
        {
            IntPtr element = AndroidJNI.GetObjectArrayElement(javaArgs, 0);
            string permission = AndroidJNI.GetStringUTFChars(element);
            AndroidJNISafe.DeleteLocalRef(element);
            switch (methodName)
            {
                case "onPermissionGranted": PermissionGranted?.Invoke(permission); break;
                case "onPermissionDenied": PermissionDenied?.Invoke(permission); break;
#pragma warning disable CS0618
                case "onPermissionDeniedAndDontAskAgain":
                    if (PermissionDeniedAndDontAskAgain != null) PermissionDeniedAndDontAskAgain(permission);
                    else PermissionDenied?.Invoke(permission);
                    break;
#pragma warning restore CS0618
                case "onPermissionRequestDismissed": PermissionRequestDismissed?.Invoke(permission); break;
                default: return base.Invoke(methodName, javaArgs);
            }
            return IntPtr.Zero;
        }
    }

    [Unbound.EditorFaithful("measured: tests/projects/platform")]
    public static partial class AndroidApplication
    {
        public static void InvokeOnUIThread(Action action)
        {
            if (!AndroidBridge.IsActive || action == null) return;
            using var activity = currentActivity;
            activity?.Call("runOnUiThread", new AndroidJavaRunnable(action));
        }
        public static void InvokeOnUnityMainThread(Action action)
        {
            if (AndroidBridge.IsActive) AndroidBridge.EnqueueMainThread(action);
        }
        internal static IntPtr UnityPlayerRaw => AndroidBridge.IsActive ? AndroidBridge.GetCurrentActivity() : IntPtr.Zero;
        public static AndroidJavaObject currentContext => currentActivity;
        public static AndroidJavaObject currentActivity
        {
            get
            {
                if (!AndroidBridge.IsActive) return null;
                IntPtr raw = AndroidBridge.GetCurrentActivity();
                return raw == IntPtr.Zero ? null : new AndroidJavaObject(raw);
            }
        }
        public static AndroidJavaObject unityPlayer => currentActivity;

        public static AndroidConfiguration currentConfiguration
        {
            get
            {
                if (!AndroidBridge.IsActive) return null;
                try
                {
                    using var activity = currentActivity;
                    using var resources = activity?.Call<AndroidJavaObject>("getResources");
                    using var cfg = resources?.Call<AndroidJavaObject>("getConfiguration");
                    return cfg != null ? AndroidConfiguration.FromJava(cfg) : null;
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        public static event Action<AndroidConfiguration> onConfigurationChanged;

        internal static void RaiseConfigurationChanged(AndroidConfiguration config)
        {
            if (config != null) onConfigurationChanged?.Invoke(config);
        }
    }
}

namespace UnityEngine.Android
{
    /// <summary>The device configuration Android reports (Java's <c>Configuration</c>).</summary>
    public sealed partial class AndroidConfiguration
    {
        public AndroidConfiguration() { }
        public AndroidConfiguration(AndroidConfiguration otherConfiguration) => CopyFrom(otherConfiguration);

        internal static AndroidConfiguration FromJava(AndroidJavaObject javaConfig)
        {
            var c = new AndroidConfiguration();
            if (javaConfig == null) return c;
            c.densityDpi = javaConfig.Get<int>("densityDpi");
            c.fontScale = javaConfig.Get<float>("fontScale");
            c.keyboard = (AndroidKeyboard)javaConfig.Get<int>("keyboard");
            c.hardKeyboardHidden = (AndroidHardwareKeyboardHidden)javaConfig.Get<int>("hardKeyboardHidden");
            c.keyboardHidden = (AndroidKeyboardHidden)javaConfig.Get<int>("keyboardHidden");
            c.mobileCountryCode = javaConfig.Get<int>("mcc");
            c.mobileNetworkCode = javaConfig.Get<int>("mnc");
            c.navigation = (AndroidNavigation)javaConfig.Get<int>("navigation");
            c.navigationHidden = (AndroidNavigationHidden)javaConfig.Get<int>("navigationHidden");
            c.orientation = (AndroidOrientation)javaConfig.Get<int>("orientation");
            c.screenHeightDp = javaConfig.Get<int>("screenHeightDp");
            c.screenWidthDp = javaConfig.Get<int>("screenWidthDp");
            c.smallestScreenWidthDp = javaConfig.Get<int>("smallestScreenWidthDp");
            c.touchScreen = (AndroidTouchScreen)javaConfig.Get<int>("touchscreen");
            int screenLayout = javaConfig.Get<int>("screenLayout");
            c.m_Value_screenLayoutSize = (AndroidScreenLayoutSize)(screenLayout & 0x0F);
            c.m_Value_screenLayoutLong = (AndroidScreenLayoutLong)(screenLayout & 0x30);
            c.m_Value_screenLayoutDirection = (AndroidScreenLayoutDirection)(screenLayout & 0xC0);
            c.m_Value_screenLayoutRound = (AndroidScreenLayoutRound)(screenLayout & 0x300);
            int uiMode = javaConfig.Get<int>("uiMode");
            c.m_Value_uiModeType = (AndroidUIModeType)(uiMode & 0x0F);
            c.m_Value_uiModeNight = (AndroidUIModeNight)(uiMode & 0x30);
            return c;
        }

        public void CopyFrom(AndroidConfiguration otherConfiguration)
        {
            densityDpi = otherConfiguration.densityDpi;
            fontScale = otherConfiguration.fontScale;
            fontWeightAdjustment = otherConfiguration.fontWeightAdjustment;
            keyboard = otherConfiguration.keyboard;
            hardKeyboardHidden = otherConfiguration.hardKeyboardHidden;
            keyboardHidden = otherConfiguration.keyboardHidden;
            mobileCountryCode = otherConfiguration.mobileCountryCode;
            mobileNetworkCode = otherConfiguration.mobileNetworkCode;
            navigation = otherConfiguration.navigation;
            navigationHidden = otherConfiguration.navigationHidden;
            orientation = otherConfiguration.orientation;
            screenHeightDp = otherConfiguration.screenHeightDp;
            screenWidthDp = otherConfiguration.screenWidthDp;
            smallestScreenWidthDp = otherConfiguration.smallestScreenWidthDp;
            touchScreen = otherConfiguration.touchScreen;
            m_Value_colorModeHdr = otherConfiguration.colorModeHdr;
            m_Value_colorModeWideColorGamut = otherConfiguration.colorModeWideColorGamut;
            m_Value_screenLayoutDirection = otherConfiguration.screenLayoutDirection;
            m_Value_screenLayoutLong = otherConfiguration.screenLayoutLong;
            m_Value_screenLayoutRound = otherConfiguration.screenLayoutRound;
            m_Value_screenLayoutSize = otherConfiguration.screenLayoutSize;
            m_Value_uiModeNight = otherConfiguration.uiModeNight;
            m_Value_uiModeType = otherConfiguration.uiModeType;
        }

        public int densityDpi { get; private set; }
        public float fontScale { get; private set; }
        public int fontWeightAdjustment { get; private set; }
        public AndroidKeyboard keyboard { get; private set; }
        public AndroidHardwareKeyboardHidden hardKeyboardHidden { get; private set; }
        public AndroidKeyboardHidden keyboardHidden { get; private set; }
        public int mobileCountryCode { get; private set; }
        public int mobileNetworkCode { get; private set; }
        public AndroidNavigation navigation { get; private set; }
        public AndroidNavigationHidden navigationHidden { get; private set; }
        public AndroidOrientation orientation { get; private set; }
        public int screenHeightDp { get; private set; }
        public int screenWidthDp { get; private set; }
        public int smallestScreenWidthDp { get; private set; }
        public AndroidTouchScreen touchScreen { get; private set; }
        AndroidColorModeHdr m_Value_colorModeHdr;
        public AndroidColorModeHdr colorModeHdr => m_Value_colorModeHdr;
        AndroidColorModeWideColorGamut m_Value_colorModeWideColorGamut;
        public AndroidColorModeWideColorGamut colorModeWideColorGamut => m_Value_colorModeWideColorGamut;
        AndroidScreenLayoutDirection m_Value_screenLayoutDirection;
        public AndroidScreenLayoutDirection screenLayoutDirection => m_Value_screenLayoutDirection;
        AndroidScreenLayoutLong m_Value_screenLayoutLong;
        public AndroidScreenLayoutLong screenLayoutLong => m_Value_screenLayoutLong;
        AndroidScreenLayoutRound m_Value_screenLayoutRound;
        public AndroidScreenLayoutRound screenLayoutRound => m_Value_screenLayoutRound;
        AndroidScreenLayoutSize m_Value_screenLayoutSize;
        public AndroidScreenLayoutSize screenLayoutSize => m_Value_screenLayoutSize;
        AndroidUIModeNight m_Value_uiModeNight;
        public AndroidUIModeNight uiModeNight => m_Value_uiModeNight;
        AndroidUIModeType m_Value_uiModeType;
        public AndroidUIModeType uiModeType => m_Value_uiModeType;
    }
}
