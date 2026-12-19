package com.unity3d.player;

import android.app.Activity;
import android.app.NativeActivity;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.content.res.Configuration;
import android.graphics.Insets;
import android.graphics.Rect;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.VibrationEffect;
import android.os.Vibrator;
import android.os.VibratorManager;
import android.util.DisplayMetrics;
import android.view.Display;
import android.view.DisplayCutout;
import android.view.KeyEvent;
import android.view.Surface;
import android.view.View;
import android.view.ViewGroup;
import android.view.Window;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.WindowManager;
import android.widget.FrameLayout;
import java.util.List;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * Extensible base Activity matching Unity's com.unity3d.player.UnityPlayerActivity.
 *
 * Hosts libunbound.so via NativeActivity while providing:
 * - UnityPlayer.currentActivity and mUnityPlayer FrameLayout overlay container (banners/WebViews)
 * - Full lifecycle forwarding to native and registered Java SDK listeners
 * - Deep link / onNewIntent forwarding (AppsFlyer OneLink, Firebase Dynamic Links)
 * - onActivityResult and onRequestPermissionsResult bridging
 */
public class UnityPlayerActivity extends NativeActivity implements IUnityPlayerLifecycleEvents {
    public interface ActivityLifecycleListener {
        default void onCreate(Activity activity, Bundle savedInstanceState) {}
        default void onNewIntent(Activity activity, Intent intent) {}
        default void onStart(Activity activity) {}
        default void onResume(Activity activity) {}
        default void onPause(Activity activity) {}
        default void onStop(Activity activity) {}
        default void onDestroy(Activity activity) {}
        default void onWindowFocusChanged(Activity activity, boolean hasFocus) {}
        default void onConfigurationChanged(Activity activity, Configuration newConfig) {}
        default void onActivityResult(Activity activity, int requestCode, int resultCode, Intent data) {}
        default void onRequestPermissionsResult(
                Activity activity, int requestCode, String[] permissions, int[] grantResults) {}
        default void onLowMemory(Activity activity) {}
        default void onTrimMemory(Activity activity, int level) {}
    }

    private static final CopyOnWriteArrayList<ActivityLifecycleListener> sListeners =
            new CopyOnWriteArrayList<ActivityLifecycleListener>();
    private static final AtomicInteger sNextPermissionCode = new AtomicInteger(1000);
    private static final ConcurrentHashMap<Integer, IPermissionRequestCallbacks> sPermissionCallbacks =
            new ConcurrentHashMap<Integer, IPermissionRequestCallbacks>();

    protected UnityPlayer mUnityPlayer;

    /**
     * Override in custom UnityPlayerActivity subclasses to adjust command-line arguments
     * stored in the launch intent's "unity" extra.
     */
    protected String updateUnityCommandLineArguments(String cmdLine) {
        return cmdLine;
    }

    static {
        System.loadLibrary("unbound");
        try {
            // Initialize .NET Android CoreCLR native crypto/TLS JNI bindings on the app classloader
            // (where net.dot.android.crypto.* classes reside) before libcoreclr.so boots.
            System.loadLibrary("System.Security.Cryptography.Native.Android");
        } catch (UnsatisfiedLinkError ignored) {
            // 32-bit MonoVM ABIs ship OpenSSL instead of Native.Android crypto.
        }
        UnityPlayer.markNativeLoaded();
    }

    public static void registerLifecycleListener(ActivityLifecycleListener listener) {
        if (listener != null) {
            sListeners.addIfAbsent(listener);
        }
    }

    public static void unregisterLifecycleListener(ActivityLifecycleListener listener) {
        if (listener != null) {
            sListeners.remove(listener);
        }
    }

    public int requestPermissionsWithCallback(
            String[] permissions, IPermissionRequestCallbacks callbacks) {
        int code = sNextPermissionCode.getAndIncrement();
        if (callbacks != null) {
            sPermissionCallbacks.put(code, callbacks);
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M && permissions != null) {
            requestPermissions(permissions, code);
        }
        return code;
    }

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        UnityPlayer.currentActivity = this;
        nativeSetActivity(this, getClassLoader());
        super.onCreate(savedInstanceState);
        applyImmersiveFullscreen();
        installDisplayMetricsListener();
        reportDisplayMetrics(null);

        mUnityPlayer = new UnityPlayer(this, this);
        addContentView(
                mUnityPlayer,
                new FrameLayout.LayoutParams(
                        ViewGroup.LayoutParams.MATCH_PARENT,
                        ViewGroup.LayoutParams.MATCH_PARENT));

        Intent launchIntent = getIntent();
        if (launchIntent != null) {
            String cmdLine =
                    updateUnityCommandLineArguments(launchIntent.getStringExtra("unity"));
            launchIntent.putExtra("unity", cmdLine);
            forwardIntentToNative(launchIntent);
        }
        nativeOnLifecycleEvent("onCreate");
        for (ActivityLifecycleListener l : sListeners) {
            l.onCreate(this, savedInstanceState);
        }
    }

    private static final int DISPLAY_CUTOUT_MODE_ALWAYS = 3;
    private boolean mDisplayMetaLoaded = false;
    private boolean mRenderOutsideSafeArea = false;
    private int mAppTargetSdkVersion = 0;

    private void ensureDisplayMetaLoaded() {
        if (mDisplayMetaLoaded) {
            return;
        }
        mDisplayMetaLoaded = true;
        try {
            ApplicationInfo appInfo =
                    getPackageManager()
                            .getApplicationInfo(getPackageName(), PackageManager.GET_META_DATA);
            if (appInfo != null) {
                mAppTargetSdkVersion = appInfo.targetSdkVersion;
                if (appInfo.metaData != null) {
                    mRenderOutsideSafeArea =
                            appInfo.metaData.getBoolean("unity.render-outside-safearea", false);
                }
            }
        } catch (Exception ignored) {
            // Fall through to Unity's default when metadata is absent.
        }
    }

    @SuppressWarnings("deprecation")
    private void applyImmersiveFullscreen() {
        Window window = getWindow();
        if (window == null) {
            return;
        }
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            ensureDisplayMetaLoaded();
            WindowManager.LayoutParams lp = window.getAttributes();
            if (Build.VERSION.SDK_INT >= 35 && mAppTargetSdkVersion >= 35) {
                // Android 15 (API 35) enforces cutout rendering for apps targeting API 35+ (matches Unity 6000.0).
                lp.layoutInDisplayCutoutMode = DISPLAY_CUTOUT_MODE_ALWAYS;
            } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                lp.layoutInDisplayCutoutMode =
                        mRenderOutsideSafeArea
                                ? DISPLAY_CUTOUT_MODE_ALWAYS
                                : WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_DEFAULT;
            } else {
                lp.layoutInDisplayCutoutMode =
                        mRenderOutsideSafeArea
                                ? WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
                                : WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_DEFAULT;
            }
            window.setAttributes(lp);
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            window.setDecorFitsSystemWindows(false);
            WindowInsetsController controller = window.getInsetsController();
            if (controller != null) {
                controller.hide(
                        WindowInsets.Type.statusBars() | WindowInsets.Type.navigationBars());
                controller.setSystemBarsBehavior(
                        WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
            }
        } else {
            View decor = window.getDecorView();
            if (decor != null) {
                decor.setSystemUiVisibility(
                        View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                                | View.SYSTEM_UI_FLAG_LAYOUT_STABLE
                                | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
                                | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN
                                | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                                | View.SYSTEM_UI_FLAG_FULLSCREEN);
            }
        }
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        if (mUnityPlayer != null) {
            mUnityPlayer.newIntent(intent);
        }
        if (intent != null) {
            forwardIntentToNative(intent);
        }
        for (ActivityLifecycleListener l : sListeners) {
            l.onNewIntent(this, intent);
        }
    }

    @Override
    protected void onStart() {
        super.onStart();
        UnityPlayer.currentActivity = this;
        nativeOnLifecycleEvent("onStart");
        for (ActivityLifecycleListener l : sListeners) {
            l.onStart(this);
        }
    }

    @Override
    protected void onResume() {
        UnityPlayer.currentActivity = this;
        nativeSetActivity(this, getClassLoader());
        super.onResume();
        if (mUnityPlayer != null) {
            mUnityPlayer.resume();
        }
        reportDisplayMetrics(null);
        nativeOnLifecycleEvent("onResume");
        for (ActivityLifecycleListener l : sListeners) {
            l.onResume(this);
        }
    }

    @Override
    protected void onPause() {
        nativeOnLifecycleEvent("onPause");
        for (ActivityLifecycleListener l : sListeners) {
            l.onPause(this);
        }
        if (mUnityPlayer != null) {
            mUnityPlayer.pause();
        }
        super.onPause();
    }

    @Override
    protected void onStop() {
        nativeOnLifecycleEvent("onStop");
        for (ActivityLifecycleListener l : sListeners) {
            l.onStop(this);
        }
        super.onStop();
    }

    @Override
    protected void onDestroy() {
        nativeOnLifecycleEvent("onDestroy");
        for (ActivityLifecycleListener l : sListeners) {
            l.onDestroy(this);
        }
        if (mUnityPlayer != null) {
            mUnityPlayer.destroy();
        }
        if (UnityPlayer.currentActivity == this) {
            UnityPlayer.currentActivity = null;
        }
        super.onDestroy();
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (hasFocus) {
            applyImmersiveFullscreen();
        }
        reportDisplayMetrics(null);
        if (mUnityPlayer != null) {
            mUnityPlayer.windowFocusChanged(hasFocus);
        }
        nativeOnWindowFocusChanged(hasFocus);
        for (ActivityLifecycleListener l : sListeners) {
            l.onWindowFocusChanged(this, hasFocus);
        }
    }

    @Override
    public void onConfigurationChanged(Configuration newConfig) {
        super.onConfigurationChanged(newConfig);
        if (mUnityPlayer != null) {
            mUnityPlayer.configurationChanged(newConfig);
        }
        reportDisplayMetrics(null);
        nativeOnLifecycleEvent("onConfigurationChanged");
        for (ActivityLifecycleListener l : sListeners) {
            l.onConfigurationChanged(this, newConfig);
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        nativeOnActivityResult(requestCode, resultCode, data);
        for (ActivityLifecycleListener l : sListeners) {
            l.onActivityResult(this, requestCode, resultCode, data);
        }
    }

    @Override
    public void onRequestPermissionsResult(
            int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        IPermissionRequestCallbacks cb = sPermissionCallbacks.remove(requestCode);
        if (cb != null && permissions != null && grantResults != null) {
            int n = Math.min(permissions.length, grantResults.length);
            for (int i = 0; i < n; i++) {
                String perm = permissions[i];
                if (grantResults[i] == PackageManager.PERMISSION_GRANTED) {
                    cb.onPermissionGranted(perm);
                } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M
                        && !shouldShowRequestPermissionRationale(perm)) {
                    cb.onPermissionDeniedAndDontAskAgain(perm);
                } else {
                    cb.onPermissionDenied(perm);
                }
            }
        }
        nativeOnRequestPermissionsResult(requestCode, permissions, grantResults);
        for (ActivityLifecycleListener l : sListeners) {
            l.onRequestPermissionsResult(this, requestCode, permissions, grantResults);
        }
    }

    @Override
    public void onLowMemory() {
        super.onLowMemory();
        if (mUnityPlayer != null) {
            mUnityPlayer.lowMemory();
        }
        nativeOnLowMemory();
        for (ActivityLifecycleListener l : sListeners) {
            l.onLowMemory(this);
        }
    }

    @Override
    public void onTrimMemory(int level) {
        super.onTrimMemory(level);
        nativeOnTrimMemory(level);
        for (ActivityLifecycleListener l : sListeners) {
            l.onTrimMemory(this, level);
        }
    }

    @Override
    public boolean dispatchKeyEvent(KeyEvent event) {
        if (event != null && event.getKeyCode() == KeyEvent.KEYCODE_BACK) {
            int action = event.getAction();
            if (action == KeyEvent.ACTION_DOWN && event.getRepeatCount() == 0) {
                nativeOnKeyEvent(27, true); // UnityEngine.KeyCode.Escape
            } else if (action == KeyEvent.ACTION_UP) {
                nativeOnKeyEvent(27, false);
            }
            if (!nativeBackButtonLeavesApp()) {
                return true;
            }
        }
        return super.dispatchKeyEvent(event);
    }

    @SuppressWarnings("deprecation")
    public void vibrateDevice(long durationMs) {
        long ms = durationMs > 0 ? durationMs : 400L;
        try {
            Vibrator vibrator = null;
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                VibratorManager vm =
                        (VibratorManager) getSystemService(Context.VIBRATOR_MANAGER_SERVICE);
                if (vm != null) {
                    vibrator = vm.getDefaultVibrator();
                }
            }
            if (vibrator == null) {
                vibrator = (Vibrator) getSystemService(Context.VIBRATOR_SERVICE);
            }
            if (vibrator != null && vibrator.hasVibrator()) {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                    vibrator.vibrate(
                            VibrationEffect.createOneShot(ms, VibrationEffect.DEFAULT_AMPLITUDE));
                } else {
                    vibrator.vibrate(ms);
                }
            }
        } catch (Throwable ignored) {
            // Device may lack a vibrator motor or VIBRATE permission.
        }
    }

    @Override
    public void onUnityPlayerUnloaded() {
        moveTaskToBack(true);
    }

    @Override
    public void onUnityPlayerQuitted() {
        finish();
    }

    private void installDisplayMetricsListener() {
        Window window = getWindow();
        if (window == null) {
            return;
        }
        View decor = window.getDecorView();
        if (decor == null) {
            return;
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
            decor.setOnApplyWindowInsetsListener(
                    new View.OnApplyWindowInsetsListener() {
                        @Override
                        public WindowInsets onApplyWindowInsets(View v, WindowInsets insets) {
                            reportDisplayMetrics(insets);
                            return v.onApplyWindowInsets(insets);
                        }
                    });
            decor.requestApplyInsets();
        }
    }

    @SuppressWarnings("deprecation")
    private int currentUnityOrientation(int widthPx, int heightPx) {
        int rotation = Surface.ROTATION_0;
        try {
            Display display = null;
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                display = getDisplay();
            }
            if (display == null) {
                WindowManager wm = getWindowManager();
                if (wm != null) {
                    display = wm.getDefaultDisplay();
                }
            }
            if (display != null) {
                rotation = display.getRotation();
            }
        } catch (Throwable ignored) {
        }
        boolean rot0Or180 = (rotation == Surface.ROTATION_0 || rotation == Surface.ROTATION_180);
        boolean naturalPortrait = (rot0Or180 && heightPx >= widthPx)
                || (!rot0Or180 && widthPx > heightPx);
        if (naturalPortrait) {
            switch (rotation) {
                case Surface.ROTATION_90: return 3; // LandscapeLeft
                case Surface.ROTATION_180: return 2; // PortraitUpsideDown
                case Surface.ROTATION_270: return 4; // LandscapeRight
                default: return 1; // Portrait
            }
        } else {
            switch (rotation) {
                case Surface.ROTATION_90: return 2; // PortraitUpsideDown
                case Surface.ROTATION_180: return 4; // LandscapeRight
                case Surface.ROTATION_270: return 1; // Portrait
                default: return 3; // LandscapeLeft
            }
        }
    }

    @SuppressWarnings("deprecation")
    private void reportDisplayMetrics(WindowInsets explicitInsets) {
        try {
            DisplayMetrics dm = getResources().getDisplayMetrics();
            float dpi = (dm.xdpi >= 72f && dm.ydpi >= 72f)
                    ? 0.5f * (dm.xdpi + dm.ydpi)
                    : (float) dm.densityDpi;
            int widthPx = dm.widthPixels;
            int heightPx = dm.heightPixels;
            Window window = getWindow();
            View decor = window != null ? window.getDecorView() : null;
            if (decor != null && decor.getWidth() > 0 && decor.getHeight() > 0) {
                widthPx = decor.getWidth();
                heightPx = decor.getHeight();
            }
            int orientation = currentUnityOrientation(widthPx, heightPx);

            int insetLeft = 0;
            int insetTop = 0;
            int insetRight = 0;
            int insetBottom = 0;
            int[] cutoutRects = null;

            WindowInsets insets = explicitInsets;
            if (insets == null && decor != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                insets = decor.getRootWindowInsets();
            }
            if (insets != null) {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    Insets cut = insets.getInsets(WindowInsets.Type.displayCutout());
                    Insets bars = insets.getInsets(WindowInsets.Type.systemBars());
                    insetLeft = Math.max(cut.left, bars.left);
                    insetTop = Math.max(cut.top, bars.top);
                    insetRight = Math.max(cut.right, bars.right);
                    insetBottom = Math.max(cut.bottom, bars.bottom);
                }
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                    DisplayCutout dc = insets.getDisplayCutout();
                    if (dc != null) {
                        insetLeft = Math.max(insetLeft, dc.getSafeInsetLeft());
                        insetTop = Math.max(insetTop, dc.getSafeInsetTop());
                        insetRight = Math.max(insetRight, dc.getSafeInsetRight());
                        insetBottom = Math.max(insetBottom, dc.getSafeInsetBottom());
                        List<Rect> rects = dc.getBoundingRects();
                        if (rects != null && !rects.isEmpty()) {
                            int n = Math.min(rects.size(), 8);
                            cutoutRects = new int[n * 4];
                            for (int i = 0; i < n; i++) {
                                Rect r = rects.get(i);
                                cutoutRects[i * 4] = r.left;
                                cutoutRects[i * 4 + 1] = r.top;
                                cutoutRects[i * 4 + 2] = r.right;
                                cutoutRects[i * 4 + 3] = r.bottom;
                            }
                        }
                    }
                }
            }
            nativeOnDisplayMetricsChanged(
                    dpi, insetLeft, insetTop, insetRight, insetBottom, orientation, cutoutRects);
        } catch (Throwable ignored) {
        }
    }

    private void forwardIntentToNative(Intent intent) {
        String action = intent.getAction();
        Uri data = intent.getData();
        nativeOnNewIntent(action != null ? action : "", data != null ? data.toString() : "");
    }

    /**
     * Queries Android ConnectivityManager for Unity's Application.internetReachability enum:
     * 0 = NotReachable, 1 = ReachableViaCarrierDataNetwork, 2 = ReachableViaLocalAreaNetwork.
     */
    public int getInternetReachability() {
        try {
            ConnectivityManager cm =
                    (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);
            if (cm == null) {
                return 0;
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                Network active = cm.getActiveNetwork();
                if (active == null) {
                    return 0;
                }
                NetworkCapabilities caps = cm.getNetworkCapabilities(active);
                if (caps == null
                        || !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)) {
                    return 0;
                }
                if (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                        || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) {
                    return 2;
                }
                if (caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)) {
                    return 1;
                }
                return 2;
            }
            return 2;
        } catch (SecurityException ignored) {
            // App manifest omitted ACCESS_NETWORK_STATE; fall back to reachable.
            return 2;
        } catch (Throwable ignored) {
            return 0;
        }
    }

    private static native void nativeSetActivity(Activity activity, ClassLoader classLoader);
    private static native void nativeOnLifecycleEvent(String event);
    private static native void nativeOnNewIntent(String action, String dataUri);
    private static native void nativeOnWindowFocusChanged(boolean hasFocus);
    private static native void nativeOnActivityResult(int requestCode, int resultCode, Intent data);
    private static native void nativeOnRequestPermissionsResult(
            int requestCode, String[] permissions, int[] grantResults);
    private static native void nativeOnLowMemory();
    private static native void nativeOnTrimMemory(int level);
    private static native void nativeOnDisplayMetricsChanged(
            float dpi,
            int insetLeft,
            int insetTop,
            int insetRight,
            int insetBottom,
            int orientation,
            int[] cutoutLtrbFlat);
    private static native void nativeOnKeyEvent(int unityKeyCode, boolean pressed);
    private static native boolean nativeBackButtonLeavesApp();
}
