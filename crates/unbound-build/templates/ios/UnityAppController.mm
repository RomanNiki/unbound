#import "UnityAppController.h"
#import "UnityFramework/UnityFramework.h"
#import <AVFoundation/AVFoundation.h>
#import <AudioToolbox/AudioToolbox.h>
#import <Metal/Metal.h>
#import <TargetConditionals.h>
#import <objc/runtime.h>
#import <os/log.h>
#include <sys/utsname.h>
#include <math.h>
#include <limits.h>
#include <stdlib.h>

extern "C" {
void unbound_ios_audio_set_paused(int32_t paused);
int32_t unbound_ios_audio_import_clip(uint64_t handle, const uint8_t* guid, int32_t guid_len, void* out_info);
int32_t unbound_ios_audio_decode_clip(uint64_t handle, const uint8_t* data, int32_t len, int32_t audio_type, int32_t header_only, void* out_info);
void unbound_ios_audio_create_clip(uint64_t handle, int32_t frames, int32_t channels, int32_t frequency, int32_t stream);
int32_t unbound_ios_audio_clip_data(uint64_t handle, int32_t offset_frames, float* data, int32_t len, int32_t write);
void unbound_ios_audio_release_clip(uint64_t handle);
int32_t unbound_ios_audio_update_source(uint64_t handle, const void* packet);
int32_t unbound_ios_audio_source_command(uint64_t handle, const void* cmd);
void unbound_ios_audio_source_state(uint64_t handle, void* out_state);
void unbound_ios_audio_release_source(uint64_t handle);
void unbound_ios_audio_update_group(uint64_t handle, float gain, float pitch);
void unbound_ios_audio_frame(const void* packet, void* out_status);
double unbound_ios_audio_dsp_time(void);
void unbound_ios_audio_advance(double real_delta);
int32_t unbound_ios_audio_output_data(uint64_t handle, int32_t channel, float* data, int32_t len, int32_t window);
void unbound_ios_audio_set_callback(void* cb);
typedef struct UnboundIosNativeBuffer {
    uint8_t* data;
    int64_t length;
} UnboundIosNativeBuffer;
void unbound_ios_free_buffer(UnboundIosNativeBuffer buf);
UnboundIosNativeBuffer unbound_ios_alloc_buffer(const uint8_t* src, int32_t len);
int32_t unbound_ios_call(const uint8_t* method, int32_t method_len, const uint8_t* req, int32_t req_len, UnboundIosNativeBuffer* out_buf);
int32_t unbound_ios_load_documents(const uint8_t* key, int32_t key_len, UnboundIosNativeBuffer* out_buf);
const void* unbound_ios_jobs_api(void);
const void* unbound_ios_world_api(void);
}

#if defined(UNBOUND_IOS_HAS_MANAGED) && UNBOUND_IOS_HAS_MANAGED
extern "C" {
int32_t unbound_ios_managed_boot(const char* data_dir, const char* docs_dir, const char* cache_dir, const UnboundIosDeviceMetrics* metrics);
int32_t unbound_ios_managed_tick(double delta_time, const UnboundIosFrameState* frame);
int32_t unbound_ios_managed_send_message(const char* obj, const char* method, const char* msg);
void unbound_ios_managed_lifecycle(int32_t kind, const char* payload);
void unbound_ios_managed_shutdown(void);
}
#endif

NSString* const kUnityDidFinishLaunchingNotification = @"kUnityDidFinishLaunchingNotification";
NSString* const kUnityOnOpenURLNotification = @"kUnityOnOpenURLNotification";
NSString* const kUnityOnContinueUserActivityNotification = @"kUnityOnContinueUserActivityNotification";
NSString* const kUnityDidReceiveLocalNotification = @"kUnityDidReceiveLocalNotification";
NSString* const kUnityDidReceiveRemoteNotification = @"kUnityDidReceiveRemoteNotification";
NSString* const kUnityDidRegisterForRemoteNotificationsWithDeviceToken = @"kUnityDidRegisterForRemoteNotificationsWithDeviceToken";
NSString* const kUnityDidFailToRegisterForRemoteNotificationsWithError = @"kUnityDidFailToRegisterForRemoteNotificationsWithError";
NSString* const kUnityOnOpenURL = @"kUnityOnOpenURL";
NSString* const kUnityWillFinishLaunchingWithOptions = @"kUnityWillFinishLaunchingWithOptions";
NSString* const kUnityDidFinishLaunchingWithOptions = @"kUnityDidFinishLaunchingWithOptions";

static Class s_appControllerClass = nil;
const char* AppControllerClassName = "UnityAppController";
static __weak UnityAppController* s_appController = nil;
static id<MTLDevice> s_metalDevice = nil;
static int s_unityPaused = 0;
static os_log_t s_unboundLog = nil;
BOOL _didResignActive = NO;

@implementation UnityFramework
+ (instancetype)getInstance {
    static UnityFramework* shared = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        shared = [[UnityFramework alloc] init];
    });
    return shared;
}
- (UnityAppController*)appController {
    return UnityGetAppDelegate();
}
@end

static void UnboundRegisterNotificationSelector(id obj, NSString* name, SEL sel) {
    if (obj != nil && [obj respondsToSelector:sel]) {
        [[NSNotificationCenter defaultCenter] addObserver:obj selector:sel name:name object:nil];
    }
}

extern "C" void UnityRegisterAppDelegateListener(id<AppDelegateListener> obj) {
    if (obj == nil) return;
    UnboundRegisterNotificationSelector(obj, kUnityDidReceiveLocalNotification, @selector(didReceiveLocalNotification:));
    UnboundRegisterNotificationSelector(obj, kUnityDidReceiveRemoteNotification, @selector(didReceiveRemoteNotification:));
    UnboundRegisterNotificationSelector(obj, kUnityDidRegisterForRemoteNotificationsWithDeviceToken, @selector(didRegisterForRemoteNotificationsWithDeviceToken:));
    UnboundRegisterNotificationSelector(obj, kUnityDidFailToRegisterForRemoteNotificationsWithError, @selector(didFailToRegisterForRemoteNotificationsWithError:));
    UnboundRegisterNotificationSelector(obj, kUnityOnOpenURL, @selector(onOpenURL:));
    UnboundRegisterNotificationSelector(obj, kUnityWillFinishLaunchingWithOptions, @selector(applicationWillFinishLaunchingWithOptions:));
    UnboundRegisterNotificationSelector(obj, kUnityDidFinishLaunchingWithOptions, @selector(applicationDidFinishLaunchingWithOptions:));
}

extern "C" void UnityUnregisterAppDelegateListener(id<AppDelegateListener> obj) {
    if (obj != nil) {
        [[NSNotificationCenter defaultCenter] removeObserver:obj];
    }
}

extern "C" void UnityRegisterLifeCycleListener(id<LifeCycleListener> obj) {
    if (obj == nil) return;
    UnboundRegisterNotificationSelector(obj, UIApplicationDidFinishLaunchingNotification, @selector(didFinishLaunching:));
    UnboundRegisterNotificationSelector(obj, UIApplicationDidBecomeActiveNotification, @selector(didBecomeActive:));
    UnboundRegisterNotificationSelector(obj, UIApplicationWillResignActiveNotification, @selector(willResignActive:));
    UnboundRegisterNotificationSelector(obj, UIApplicationDidEnterBackgroundNotification, @selector(didEnterBackground:));
    UnboundRegisterNotificationSelector(obj, UIApplicationWillEnterForegroundNotification, @selector(willEnterForeground:));
    UnboundRegisterNotificationSelector(obj, UIApplicationWillTerminateNotification, @selector(willTerminate:));
}

extern "C" void UnityUnregisterLifeCycleListener(id<LifeCycleListener> obj) {
    if (obj != nil) {
        [[NSNotificationCenter defaultCenter] removeObserver:obj];
    }
}

static void UnboundNativeOsLogSink(int32_t level, const char* msg) {
    if (msg == NULL) {
        return;
    }
    if (s_unboundLog == nil) {
        s_unboundLog = os_log_create("com.unbound.engine", "runtime");
    }
    os_log_type_t logType = OS_LOG_TYPE_DEFAULT;
    if (level == 0 || level == 1 || level == 4) {
        logType = OS_LOG_TYPE_ERROR;
    } else if (level == 2) {
        logType = OS_LOG_TYPE_INFO;
    }
    os_log_with_type(s_unboundLog, logType, "%{public}s", msg);
}

extern "C" int32_t unbound_ios_decode_image(
    const uint8_t* data,
    int32_t data_len,
    int32_t* out_width,
    int32_t* out_height,
    int32_t* out_is_jpeg,
    uint8_t** out_pixels,
    int32_t* out_pixels_len)
{
    if (data == NULL || data_len <= 0 || out_width == NULL || out_height == NULL ||
        out_is_jpeg == NULL || out_pixels == NULL || out_pixels_len == NULL) {
        return 0;
    }
    @autoreleasepool {
        NSData* nsData = [NSData dataWithBytesNoCopy:(void*)data length:(NSUInteger)data_len freeWhenDone:NO];
        UIImage* image = [UIImage imageWithData:nsData];
        CGImageRef cgImg = image.CGImage;
        if (cgImg == NULL) {
            return 0;
        }
        size_t width = CGImageGetWidth(cgImg);
        size_t height = CGImageGetHeight(cgImg);
        if (width == 0 || height == 0 || width > 16384 || height > 16384) {
            return 0;
        }
        size_t byteLen = width * height * 4;
        uint8_t* buf = (uint8_t*)calloc(1, byteLen);
        if (buf == NULL) {
            return 0;
        }
        CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
        CGContextRef ctx = CGBitmapContextCreate(
            buf,
            width,
            height,
            8,
            width * 4,
            cs,
            kCGImageAlphaPremultipliedLast | kCGBitmapByteOrder32Big);
        CGColorSpaceRelease(cs);
        if (ctx == NULL) {
            free(buf);
            return 0;
        }
        // Flip vertically so row 0 is the bottom row, matching Unity Texture2D.GetPixels32 layout.
        CGContextTranslateCTM(ctx, 0.0, (CGFloat)height);
        CGContextScaleCTM(ctx, 1.0, -1.0);
        CGContextDrawImage(ctx, CGRectMake(0.0, 0.0, (CGFloat)width, (CGFloat)height), cgImg);
        CGContextRelease(ctx);

        // Un-premultiply alpha for straight-alpha Color32 fidelity.
        for (size_t i = 0; i < byteLen; i += 4) {
            uint8_t a = buf[i + 3];
            if (a > 0 && a < 255) {
                buf[i]     = (uint8_t)MIN(255, ((uint32_t)buf[i] * 255 + (a >> 1)) / a);
                buf[i + 1] = (uint8_t)MIN(255, ((uint32_t)buf[i + 1] * 255 + (a >> 1)) / a);
                buf[i + 2] = (uint8_t)MIN(255, ((uint32_t)buf[i + 2] * 255 + (a >> 1)) / a);
            }
        }

        int32_t isJpeg = (data_len >= 2 && data[0] == 0xFF && data[1] == 0xD8) ? 1 : 0;
        *out_width = (int32_t)width;
        *out_height = (int32_t)height;
        *out_is_jpeg = isJpeg;
        *out_pixels = buf;
        *out_pixels_len = (int32_t)byteLen;
        return 1;
    }
}

extern "C" void unbound_ios_free_bytes(uint8_t* ptr) {
    if (ptr != NULL) {
        free(ptr);
    }
}

extern "C" void unbound_ios_vibrate(void) {
    AudioServicesPlaySystemSound(kSystemSoundID_Vibrate);
}

static NSString* UnboundMachineModelIdentifier(void) {
#if TARGET_OS_SIMULATOR
    const char* simModel = getenv("SIMULATOR_MODEL_IDENTIFIER");
    if (simModel != NULL && simModel[0] != '\0') {
        return [NSString stringWithUTF8String:simModel];
    }
#endif
    struct utsname sysinfo;
    if (uname(&sysinfo) == 0 && sysinfo.machine[0] != '\0') {
        return [NSString stringWithUTF8String:sysinfo.machine];
    }
    return @"iPhoneUnknown";
}

static float UnboundEstimateScreenDpi(CGFloat scale) {
    if ([UIDevice currentDevice].userInterfaceIdiom == UIUserInterfaceIdiomPad) {
        return 264.0f;
    }
    if (scale >= 3.0) {
        return 460.0f;
    }
    if (scale >= 2.0) {
        return 326.0f;
    }
    return 163.0f;
}

static int32_t UnboundCurrentScreenOrientation(UIView* view) {
    UIInterfaceOrientation iface = UIInterfaceOrientationPortrait;
    if (view.window.windowScene != nil) {
        iface = view.window.windowScene.interfaceOrientation;
    }
    // UIKit UIInterfaceOrientationLandscapeRight equals UIDeviceOrientationLandscapeLeft
    // (counter-clockwise from portrait, matching Unity ScreenOrientation.LandscapeLeft = 3),
    // and UIInterfaceOrientationLandscapeLeft matches Unity ScreenOrientation.LandscapeRight = 4.
    switch (iface) {
        case UIInterfaceOrientationPortrait: return 1;
        case UIInterfaceOrientationPortraitUpsideDown: return 2;
        case UIInterfaceOrientationLandscapeRight: return 3;
        case UIInterfaceOrientationLandscapeLeft: return 4;
        default: return 1;
    }
}

static CGFloat UnboundViewScale(UIView* view) {
    CGFloat scale = view.window.screen.nativeScale;
    if (scale <= 0.0) {
        scale = [UIScreen mainScreen].nativeScale;
    }
    if (scale <= 0.0) {
        scale = [UIScreen mainScreen].scale;
    }
    if (scale <= 0.0) {
        scale = 1.0;
    }
    return scale;
}

static CGSize UnboundDrawableSizeForView(UIView* view, CGFloat scale) {
    long widthPx = lround((double)view.bounds.size.width * (double)scale);
    long heightPx = lround((double)view.bounds.size.height * (double)scale);
    return CGSizeMake((CGFloat)(widthPx > 1 ? widthPx : 1), (CGFloat)(heightPx > 1 ? heightPx : 1));
}

static void UnboundSyncViewMetrics(UIView* view) {
    if (view == nil) {
        return;
    }
    CGFloat scale = UnboundViewScale(view);
    CGSize drawableSize = UnboundDrawableSizeForView(view, scale);
    int32_t width = (int32_t)drawableSize.width;
    int32_t height = (int32_t)drawableSize.height;
    UIEdgeInsets insets = view.safeAreaInsets;
    int32_t lowPower = [NSProcessInfo processInfo].lowPowerModeEnabled ? 1 : 0;
    unbound_ios_update_display_metrics_from_insets(
        width,
        height,
        (float)scale,
        UnboundEstimateScreenDpi(scale),
        (float)insets.left,
        (float)insets.top,
        (float)insets.right,
        (float)insets.bottom,
        UnboundCurrentScreenOrientation(view),
        lowPower);
}

// Lifecycle codes matching `crates/unbound-ios/src/messages.rs`.
enum {
    UNBOUND_LIFECYCLE_DID_FINISH_LAUNCHING = 0,
    UNBOUND_LIFECYCLE_DID_BECOME_ACTIVE = 1,
    UNBOUND_LIFECYCLE_WILL_RESIGN_ACTIVE = 2,
    UNBOUND_LIFECYCLE_DID_ENTER_BACKGROUND = 3,
    UNBOUND_LIFECYCLE_WILL_ENTER_FOREGROUND = 4,
    UNBOUND_LIFECYCLE_WILL_TERMINATE = 5,
    UNBOUND_LIFECYCLE_OPEN_URL = 6,
    UNBOUND_LIFECYCLE_CONTINUE_USER_ACTIVITY = 7,
    UNBOUND_LIFECYCLE_MEMORY_WARNING = 8,
};

// Keep core Unity C ABI entry points strongly referenced so -dead_strip preserves them for
// dynamic / managed __Internal lookups.
__attribute__((used))
static const void* s_retainedUnityAbiSymbols[] = {
    (const void*)&UnitySendMessage,
    (const void*)&UnitySetAbsoluteURL,
    (const void*)&UnityRegisterRenderingPlugin,
    (const void*)&UnityRegisterRenderingPluginV5,
    (const void*)&unbound_ios_unity_send_message,
    (const void*)&unbound_ios_issue_plugin_event,
    (const void*)&unbound_ios_issue_plugin_event_and_data,
    (const void*)&unbound_ios_managed_log,
    (const void*)&unbound_ios_render_submit_commands,
    (const void*)&unbound_ios_render_submit_commands_ex,
    (const void*)&unbound_ios_render_upload_mesh,
    (const void*)&unbound_ios_render_release_mesh,
    (const void*)&unbound_ios_render_upload_texture,
    (const void*)&unbound_ios_render_import_texture,
    (const void*)&unbound_ios_render_release_texture,
    (const void*)&unbound_ios_render_update_material,
    (const void*)&unbound_ios_render_release_material,
    (const void*)&unbound_ios_render_read_pixels,
    (const void*)&unbound_ios_render_read_texture,
    (const void*)&unbound_ios_render_read_buffer,
    (const void*)&unbound_ios_render_read_buffer_async,
    (const void*)&unbound_ios_render_read_texture_async,
    (const void*)&unbound_ios_render_poll_async_readbacks,
    (const void*)&unbound_ios_render_try_take_async_readback,
    (const void*)&unbound_ios_render_wait_async_readback,
    (const void*)&unbound_ios_render_cancel_async_readback,
    (const void*)&unbound_ios_render_gpu_submitted_frame_id,
    (const void*)&unbound_ios_render_gpu_frame_time_ns,
    (const void*)&unbound_ios_render_graphics_fence_completed,
    (const void*)&unbound_ios_render_build_and_upload_particle_meshes_batch,
    (const void*)&unbound_ios_render_build_and_upload_sprite_batch,
    (const void*)&unbound_ios_render_sprite_batch_end_frame,
    (const void*)&unbound_ios_render_gpu_shader_caps,
    (const void*)&unbound_ios_display_version,
    (const void*)&unbound_ios_render_native_texture,
    (const void*)&unbound_ios_render_external_texture,
    (const void*)&unbound_ios_call_binary,
    (const void*)&unbound_ios_texture_decode_blocks,
    (const void*)&unbound_ios_decode_block_texel,
    (const void*)&unbound_ios_image_encode,
    (const void*)&unbound_ios_font_glyph,
    (const void*)&unbound_ios_font_glyph_index,
    (const void*)&unbound_ios_font_render_glyph,
    (const void*)&unbound_ios_audio_set_paused,
    (const void*)&unbound_ios_audio_import_clip,
    (const void*)&unbound_ios_audio_decode_clip,
    (const void*)&unbound_ios_audio_create_clip,
    (const void*)&unbound_ios_audio_clip_data,
    (const void*)&unbound_ios_audio_release_clip,
    (const void*)&unbound_ios_audio_update_source,
    (const void*)&unbound_ios_audio_source_command,
    (const void*)&unbound_ios_audio_source_state,
    (const void*)&unbound_ios_audio_release_source,
    (const void*)&unbound_ios_audio_update_group,
    (const void*)&unbound_ios_audio_frame,
    (const void*)&unbound_ios_audio_dsp_time,
    (const void*)&unbound_ios_audio_advance,
    (const void*)&unbound_ios_audio_output_data,
    (const void*)&unbound_ios_audio_set_callback,
    (const void*)&unbound_ios_free_buffer,
    (const void*)&unbound_ios_alloc_buffer,
    (const void*)&unbound_ios_call,
    (const void*)&unbound_ios_load_documents,
    (const void*)&unbound_ios_jobs_api,
    (const void*)&unbound_ios_world_api,
    (const void*)&unbound_ios_vibrate,
    (const void*)&unbound_ios_set_target_frame_rate,
    (const void*)&unbound_ios_target_frame_rate,
    (const void*)&unbound_ios_effective_target_frame_rate,
};

static void UnboundConfigureAudioSession(BOOL activate) {
    AVAudioSession* session = [AVAudioSession sharedInstance];
    NSError* err = nil;
    if (![session setCategory:AVAudioSessionCategoryAmbient
                  withOptions:AVAudioSessionCategoryOptionMixWithOthers
                        error:&err]) {
        err = nil;
        [session setCategory:AVAudioSessionCategorySoloAmbient error:&err];
    }
    [session setPreferredSampleRate:48000.0 error:nil];
    if (activate) {
        [session setActive:YES error:nil];
    }
}

extern "C" void UnboundSetAppControllerClass(Class cls) {
    if (cls != nil) {
        s_appControllerClass = cls;
        const char* name = class_getName(cls);
        if (name != NULL && name[0] != '\0') {
            AppControllerClassName = name;
        }
    }
}

extern "C" Class UnboundGetAppControllerClass(void) {
    if (AppControllerClassName != NULL && AppControllerClassName[0] != '\0') {
        Class byName = objc_getClass(AppControllerClassName);
        if (byName != nil) {
            return byName;
        }
    }
    return s_appControllerClass != nil ? s_appControllerClass : [UnityAppController class];
}

extern "C" UnityAppController* UnityGetAppDelegate(void) {
    if (s_appController != nil) {
        return s_appController;
    }
    id<UIApplicationDelegate> delegate = [UIApplication sharedApplication].delegate;
    if ([delegate isKindOfClass:[UnityAppController class]]) {
        return (UnityAppController*)delegate;
    }
    return nil;
}

extern "C" UIWindow* UnityGetMainWindow(void) {
    return UnityGetAppDelegate().window;
}

extern "C" UIViewController* UnityGetGLViewController(void) {
    return UnityGetAppDelegate().rootViewController;
}

extern "C" UIView* UnityGetGLView(void) {
    return UnityGetAppDelegate().unityView;
}

extern "C" id<MTLDevice> UnityGetMetalDevice(void) {
    if (s_metalDevice == nil) {
        s_metalDevice = MTLCreateSystemDefaultDevice();
    }
    return s_metalDevice;
}

extern "C" int UnityIsPaused(void) {
    return s_unityPaused;
}

extern "C" void UnitySetAbsoluteURL(const char* url) {
    unbound_ios_lifecycle_event(UNBOUND_LIFECYCLE_OPEN_URL, url != NULL ? url : "");
}

extern "C" void UnityPause(int pause) {
    s_unityPaused = pause ? 1 : 0;
    if (s_unityPaused) {
        unbound_ios_pause();
    } else {
        unbound_ios_resume();
    }
    UnityAppController* ctrl = UnityGetAppDelegate();
    if (ctrl != nil && [ctrl respondsToSelector:@selector(setPaused:)]) {
        [(id)ctrl setPaused:s_unityPaused != 0];
    }
}

static int s_unityMuted = 0;

extern "C" void UnityUpdateMuteState(int mute) {
    s_unityMuted = mute ? 1 : 0;
}

typedef struct {
    void* touchPtr;
    int32_t fingerId;
    uint64_t order;
    float rawX;
    float rawY;
    NSTimeInterval lastTimestamp;
    BOOL active;
} UnboundActiveTouchSlot;

@implementation UnityMetalView {
    UnboundActiveTouchSlot _touchSlots[16];
    uint64_t _nextTouchOrder;
}

+ (Class)layerClass {
    return [CAMetalLayer class];
}

- (instancetype)initWithFrame:(CGRect)frame {
    self = [super initWithFrame:frame];
    if (self != nil) {
        self.multipleTouchEnabled = YES;
        self.contentScaleFactor = UnboundViewScale(self);
        memset(_touchSlots, 0, sizeof(_touchSlots));
        _nextTouchOrder = 0;
    }
    return self;
}

- (void)didMoveToWindow {
    [super didMoveToWindow];
    if (self.window != nil) {
        CGFloat scale = UnboundViewScale(self);
        self.contentScaleFactor = scale;
        CAMetalLayer* metalLayer = (CAMetalLayer*)self.layer;
        metalLayer.contentsScale = scale;
        CGSize drawableSize = UnboundDrawableSizeForView(self, scale);
        metalLayer.drawableSize = drawableSize;
        unbound_ios_resize((uint32_t)drawableSize.width, (uint32_t)drawableSize.height);
        UnboundSyncViewMetrics(self);
    }
}

- (int)unboundFindOrAllocTouchSlot:(UITouch*)touch rawX:(float)px rawY:(float)py isBegan:(BOOL)isBegan {
    void* ptr = (__bridge void*)touch;
    for (int i = 0; i < 16; i++) {
        if (_touchSlots[i].active && _touchSlots[i].touchPtr == ptr) {
            if (isBegan) {
                _touchSlots[i].order = ++_nextTouchOrder;
                _touchSlots[i].rawX = px;
                _touchSlots[i].rawY = py;
                _touchSlots[i].lastTimestamp = touch.timestamp;
            }
            return i;
        }
    }
    for (int i = 0; i < 16; i++) {
        if (!_touchSlots[i].active) {
            _touchSlots[i].active = YES;
            _touchSlots[i].touchPtr = ptr;
            _touchSlots[i].fingerId = i;
            _touchSlots[i].order = ++_nextTouchOrder;
            _touchSlots[i].rawX = px;
            _touchSlots[i].rawY = py;
            _touchSlots[i].lastTimestamp = touch.timestamp;
            return i;
        }
    }
    return -1;
}

- (void)layoutSubviews {
    [super layoutSubviews];
    CGFloat scale = UnboundViewScale(self);
    self.contentScaleFactor = scale;
    CAMetalLayer* metalLayer = (CAMetalLayer*)self.layer;
    metalLayer.contentsScale = scale;
    CGSize drawableSize = UnboundDrawableSizeForView(self, scale);
    metalLayer.drawableSize = drawableSize;
    unbound_ios_resize((uint32_t)drawableSize.width, (uint32_t)drawableSize.height);
    UnboundSyncViewMetrics(self);
}

- (void)safeAreaInsetsDidChange {
    [super safeAreaInsetsDidChange];
    UnboundSyncViewMetrics(self);
}

- (void)unboundForwardTouches:(NSSet<UITouch*>*)callbackTouches event:(UIEvent*)event {
    NSSet<UITouch*>* viewTouches = [event touchesForView:self];
    if (viewTouches == nil || viewTouches.count == 0) {
        viewTouches = callbackTouches;
    }
    if (viewTouches.count == 0) {
        memset(_touchSlots, 0, sizeof(_touchSlots));
        unbound_ios_set_touches(NULL, 0);
        return;
    }
    CGFloat scale = UnboundViewScale(self);
    CGRect bounds = self.bounds;
    CAMetalLayer* metalLayer = (CAMetalLayer*)self.layer;
    CGSize drawableSize = metalLayer.drawableSize;
    if (drawableSize.width <= 0.0 || drawableSize.height <= 0.0) {
        drawableSize = UnboundDrawableSizeForView(self, scale);
    }
    CGFloat scaleX = (bounds.size.width > 0.0) ? (drawableSize.width / bounds.size.width) : scale;
    CGFloat scaleY = (bounds.size.height > 0.0) ? (drawableSize.height / bounds.size.height) : scale;
    CGFloat radiusScale = 0.5 * (scaleX + scaleY);
    CGFloat viewHeightPx = MAX(1.0, drawableSize.height);
    UnboundIosTouchPoint points[16];
    uint64_t orders[16];
    BOOL seenInEvent[16];
    memset(seenInEvent, 0, sizeof(seenInEvent));
    int32_t count = 0;
    for (UITouch* t in viewTouches) {
        if (count >= 16) {
            break;
        }
        CGPoint loc = [t locationInView:self];
        CGPoint prev = [t previousLocationInView:self];
        float px = (float)((loc.x - bounds.origin.x) * scaleX);
        float py = (float)(viewHeightPx - (loc.y - bounds.origin.y) * scaleY);
        float ppx = (float)((prev.x - bounds.origin.x) * scaleX);
        float ppy = (float)(viewHeightPx - (prev.y - bounds.origin.y) * scaleY);
        int32_t phase = 2; // Stationary
        switch (t.phase) {
            case UITouchPhaseBegan: phase = 0; break;
            case UITouchPhaseMoved: phase = 1; break;
            case UITouchPhaseStationary: phase = 2; break;
            case UITouchPhaseEnded: phase = 3; break;
            case UITouchPhaseCancelled: phase = 4; break;
            default: phase = 2; break;
        }
        int slotIdx = [self unboundFindOrAllocTouchSlot:t rawX:px rawY:py isBegan:(phase == 0)];
        float rawX = px;
        float rawY = py;
        float dt = 1.0f / 60.0f;
        int32_t fingerId = count;
        uint64_t order = UINT64_MAX;
        if (slotIdx >= 0) {
            seenInEvent[slotIdx] = YES;
            fingerId = _touchSlots[slotIdx].fingerId;
            order = _touchSlots[slotIdx].order;
            rawX = _touchSlots[slotIdx].rawX;
            rawY = _touchSlots[slotIdx].rawY;
            NSTimeInterval elapsed = t.timestamp - _touchSlots[slotIdx].lastTimestamp;
            if (elapsed > 0.0 && elapsed < 1.0) {
                dt = (float)elapsed;
            }
            _touchSlots[slotIdx].lastTimestamp = t.timestamp;
        }
        float dx = (phase == 0) ? 0.0f : (px - ppx);
        float dy = (phase == 0) ? 0.0f : (py - ppy);
        if (phase == 1 && dx == 0.0f && dy == 0.0f) {
            phase = 2;
        }
        UnboundIosTouchPoint pt;
        pt.finger_id = fingerId;
        pt.pos_x = px;
        pt.pos_y = py;
        pt.raw_pos_x = rawX;
        pt.raw_pos_y = rawY;
        pt.delta_x = dx;
        pt.delta_y = dy;
        pt.delta_time = dt;
        pt.tap_count = MAX(1, (int32_t)t.tapCount);
        pt.phase = phase;
        pt.pressure = (float)t.force;
        pt.max_pressure = (float)t.maximumPossibleForce;
        pt.radius = (float)(t.majorRadius * radiusScale);
        pt.radius_variance = (float)(t.majorRadiusTolerance * radiusScale);
        pt.touch_type = (t.type == UITouchTypePencil) ? 2 : 0;
        points[count] = pt;
        orders[count] = order;
        count++;
        if (slotIdx >= 0 && (phase == 3 || phase == 4)) {
            _touchSlots[slotIdx].active = NO;
            _touchSlots[slotIdx].touchPtr = NULL;
        }
    }
    // Sort touches by monotonic insertion order so `NSSet` hash iteration never reorders
    // `Input.GetTouch(0)` or flips the primary touch across frames.
    for (int32_t i = 1; i < count; i++) {
        UnboundIosTouchPoint keyPt = points[i];
        uint64_t keyOrder = orders[i];
        int32_t j = i - 1;
        while (j >= 0 && orders[j] > keyOrder) {
            points[j + 1] = points[j];
            orders[j + 1] = orders[j];
            j--;
        }
        points[j + 1] = keyPt;
        orders[j + 1] = keyOrder;
    }
    // Clear any stale slots no longer referenced by UIKit.
    for (int i = 0; i < 16; i++) {
        if (_touchSlots[i].active && !seenInEvent[i]) {
            _touchSlots[i].active = NO;
            _touchSlots[i].touchPtr = NULL;
        }
    }
    unbound_ios_set_touches(points, count);
}

- (void)touchesBegan:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    [self unboundForwardTouches:touches event:event];
}

- (void)touchesMoved:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    [self unboundForwardTouches:touches event:event];
}

- (void)touchesEnded:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    [self unboundForwardTouches:touches event:event];
}

- (void)touchesCancelled:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    [self unboundForwardTouches:touches event:event];
}

@end

@implementation UnityViewController

- (BOOL)prefersStatusBarHidden {
    return YES;
}

- (UIInterfaceOrientationMask)supportedInterfaceOrientations {
    NSArray<NSString*>* list = [[NSBundle mainBundle] objectForInfoDictionaryKey:@"UISupportedInterfaceOrientations"];
    UIInterfaceOrientationMask mask = 0;
    for (NSString* item in list) {
        if ([item isEqualToString:@"UIInterfaceOrientationPortrait"]) {
            mask |= UIInterfaceOrientationMaskPortrait;
        } else if ([item isEqualToString:@"UIInterfaceOrientationPortraitUpsideDown"]) {
            mask |= UIInterfaceOrientationMaskPortraitUpsideDown;
        } else if ([item isEqualToString:@"UIInterfaceOrientationLandscapeLeft"]) {
            mask |= UIInterfaceOrientationMaskLandscapeLeft;
        } else if ([item isEqualToString:@"UIInterfaceOrientationLandscapeRight"]) {
            mask |= UIInterfaceOrientationMaskLandscapeRight;
        }
    }
    return mask != 0 ? mask : UIInterfaceOrientationMaskAllButUpsideDown;
}

@end

@interface UnityAppController ()
@property (nonatomic, strong) CADisplayLink* displayLink;
@property (nonatomic, assign) BOOL metalAttached;
@property (nonatomic, assign) int32_t lastAppliedTargetFps;
@end

@implementation UnityAppController

- (BOOL)application:(UIApplication*)application
    willFinishLaunchingWithOptions:(NSDictionary<UIApplicationLaunchOptionsKey, id>*)launchOptions {
    (void)application;
    s_appController = self;
    [[NSNotificationCenter defaultCenter]
        postNotificationName:kUnityWillFinishLaunchingWithOptions
                      object:self
                    userInfo:launchOptions];
    return YES;
}

- (BOOL)application:(UIApplication*)application
    didFinishLaunchingWithOptions:(NSDictionary<UIApplicationLaunchOptionsKey, id>*)launchOptions {
    s_appController = self;
    (void)s_retainedUnityAbiSymbols;
    unbound_ios_set_native_log_sink(&UnboundNativeOsLogSink);
    [[NSNotificationCenter defaultCenter]
        postNotificationName:kUnityDidFinishLaunchingWithOptions
                      object:self
                    userInfo:launchOptions];

#if defined(UNBOUND_IOS_HAS_MANAGED) && UNBOUND_IOS_HAS_MANAGED
    UnboundIosManagedHooks managedHooks;
    managedHooks.boot = &unbound_ios_managed_boot;
    managedHooks.tick = &unbound_ios_managed_tick;
    managedHooks.send_message = &unbound_ios_managed_send_message;
    managedHooks.lifecycle = &unbound_ios_managed_lifecycle;
    managedHooks.shutdown = &unbound_ios_managed_shutdown;
    unbound_ios_register_managed_hooks(&managedHooks);
#endif

    NSString* dataPath = [[[NSBundle mainBundle] resourcePath] stringByAppendingPathComponent:@"Data"];
    UnboundConfigureAudioSession(YES);
    [[NSNotificationCenter defaultCenter]
        addObserver:self
           selector:@selector(unboundAudioSessionInterrupted:)
               name:AVAudioSessionInterruptionNotification
             object:[AVAudioSession sharedInstance]];
    unbound_ios_init(dataPath.UTF8String);
    unbound_ios_lifecycle_event(UNBOUND_LIFECYCLE_DID_FINISH_LAUNCHING, NULL);

    CGRect bounds = [UIScreen mainScreen].bounds;
    if (CGRectIsEmpty(bounds)) {
        bounds = CGRectMake(0, 0, 390, 844);
    }

    self.window = [[UIWindow alloc] initWithFrame:bounds];
    self.rootViewController = [[UnityViewController alloc] init];
    self.unityView = [[UnityMetalView alloc] initWithFrame:bounds];
    self.unityView.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
    self.rootViewController.view = self.unityView;
    self.window.rootViewController = self.rootViewController;
    [self.window makeKeyAndVisible];
    [self.window layoutIfNeeded];

    [self startUnity:application];

    [[NSNotificationCenter defaultCenter]
        postNotificationName:kUnityDidFinishLaunchingNotification
                      object:self
                    userInfo:launchOptions];
    return YES;
}

- (void)startUnity:(UIApplication*)application {
    (void)application;
    if (self.metalAttached) {
        return;
    }
    CGFloat scale = UnboundViewScale(self.unityView);
    self.unityView.contentScaleFactor = scale;
    CAMetalLayer* metalLayer = (CAMetalLayer*)self.unityView.layer;
    metalLayer.contentsScale = scale;
    CGSize drawableSize = UnboundDrawableSizeForView(self.unityView, scale);
    uint32_t width = (uint32_t)drawableSize.width;
    uint32_t height = (uint32_t)drawableSize.height;
    metalLayer.drawableSize = drawableSize;

    if (unbound_ios_attach_metal_layer((__bridge void*)metalLayer, width, height) == 0) {
        self.metalAttached = YES;

        NSString* dataPath = [[[NSBundle mainBundle] resourcePath] stringByAppendingPathComponent:@"Data"];
        NSString* docsPath = NSSearchPathForDirectoriesInDomains(NSDocumentDirectory, NSUserDomainMask, YES).firstObject ?: NSTemporaryDirectory();
        NSString* cachePath = NSSearchPathForDirectoriesInDomains(NSCachesDirectory, NSUserDomainMask, YES).firstObject ?: NSTemporaryDirectory();
        NSString* sysVersion = [UIDevice currentDevice].systemVersion ?: @"";
        NSString* modelId = UnboundMachineModelIdentifier();
        NSString* vendorId = [UIDevice currentDevice].identifierForVendor.UUIDString ?: @"";

        // Populate Rust's single-source-of-truth display metrics & cutouts before booting managed code.
        UnboundSyncViewMetrics(self.unityView);

        UnboundIosDeviceMetrics metrics;
        memset(&metrics, 0, sizeof(metrics));
        metrics.system_version_utf8 = sysVersion.UTF8String;
        metrics.machine_model_utf8 = modelId.UTF8String;
        metrics.vendor_identifier_utf8 = vendorId.UTF8String;
        metrics.low_power_mode = [NSProcessInfo processInfo].lowPowerModeEnabled ? 1 : 0;
        if (@available(iOS 14.0, *)) {
            metrics.ios_app_on_mac = [NSProcessInfo processInfo].isiOSAppOnMac ? 1 : 0;
        } else {
            metrics.ios_app_on_mac = 0;
        }
#if TARGET_OS_SIMULATOR
        metrics.runs_on_simulator = 1;
#else
        metrics.runs_on_simulator = 0;
#endif
        metrics.screen_width = (int32_t)width;
        metrics.screen_height = (int32_t)height;
        metrics.screen_dpi = UnboundEstimateScreenDpi(scale);
        metrics.screen_orientation = UnboundCurrentScreenOrientation(self.unityView);

        unbound_ios_boot_managed(
            dataPath.UTF8String,
            docsPath.UTF8String,
            cachePath.UTF8String,
            &metrics);

        // Render an immediate initial frame so Start()/Update(), plugins, and surface output are ready right away.
        unbound_ios_render_frame();
    }

    self.lastAppliedTargetFps = INT32_MIN;
    self.displayLink = [CADisplayLink displayLinkWithTarget:self selector:@selector(repaintDisplayLink)];
    [self unboundSyncDisplayLinkFrameRate];
    [self.displayLink addToRunLoop:[NSRunLoop mainRunLoop] forMode:NSRunLoopCommonModes];
}

- (void)unboundSyncDisplayLinkFrameRate {
    if (self.displayLink == nil) {
        return;
    }
    int32_t effective = unbound_ios_effective_target_frame_rate();
    UIScreen* screen = self.window.screen ?: [UIScreen mainScreen];
    int32_t maxFps = (int32_t)screen.maximumFramesPerSecond;
    if (maxFps <= 0) {
        maxFps = 60;
    }
    int32_t clamped = MAX(1, MIN(effective, maxFps));
    if (clamped == self.lastAppliedTargetFps) {
        return;
    }
    self.lastAppliedTargetFps = clamped;
    if (@available(iOS 15.0, *)) {
        float fps = (float)clamped;
        self.displayLink.preferredFrameRateRange = CAFrameRateRangeMake(fps, fps, fps);
    } else {
        self.displayLink.preferredFramesPerSecond = clamped;
    }
}

- (void)repaintDisplayLink {
    if (self.metalAttached) {
        unbound_ios_render_frame();
        [self unboundSyncDisplayLinkFrameRate];
    }
}

- (void)setPaused:(BOOL)paused {
    self.displayLink.paused = paused;
}

- (void)unboundAudioSessionInterrupted:(NSNotification*)notification {
    NSNumber* typeValue = notification.userInfo[AVAudioSessionInterruptionTypeKey];
    if (typeValue == nil) {
        return;
    }
    AVAudioSessionInterruptionType type = (AVAudioSessionInterruptionType)typeValue.unsignedIntegerValue;
    if (type == AVAudioSessionInterruptionTypeBegan) {
        unbound_ios_audio_set_paused(1);
    } else if (type == AVAudioSessionInterruptionTypeEnded) {
        UnboundConfigureAudioSession(YES);
        if (!s_unityPaused && !_didResignActive) {
            unbound_ios_audio_set_paused(0);
        }
    }
}

- (void)applicationDidBecomeActive:(UIApplication*)application {
    (void)application;
    _didResignActive = NO;
    UnboundConfigureAudioSession(YES);
    unbound_ios_lifecycle_event(UNBOUND_LIFECYCLE_DID_BECOME_ACTIVE, NULL);
    if (!s_unityPaused) {
        unbound_ios_resume();
        self.displayLink.paused = NO;
    }
}

- (void)applicationWillResignActive:(UIApplication*)application {
    (void)application;
    _didResignActive = YES;
    unbound_ios_lifecycle_event(UNBOUND_LIFECYCLE_WILL_RESIGN_ACTIVE, NULL);
    self.displayLink.paused = YES;
    unbound_ios_pause();
}

- (void)applicationDidEnterBackground:(UIApplication*)application {
    (void)application;
    unbound_ios_lifecycle_event(UNBOUND_LIFECYCLE_DID_ENTER_BACKGROUND, NULL);
    self.displayLink.paused = YES;
    unbound_ios_pause();
}

- (void)applicationWillEnterForeground:(UIApplication*)application {
    (void)application;
    unbound_ios_lifecycle_event(UNBOUND_LIFECYCLE_WILL_ENTER_FOREGROUND, NULL);
}

- (void)applicationWillTerminate:(UIApplication*)application {
    (void)application;
    unbound_ios_lifecycle_event(UNBOUND_LIFECYCLE_WILL_TERMINATE, NULL);
    [self.displayLink invalidate];
    self.displayLink = nil;
    unbound_ios_shutdown();
}

- (void)applicationDidReceiveMemoryWarning:(UIApplication*)application {
    (void)application;
    unbound_ios_lifecycle_event(UNBOUND_LIFECYCLE_MEMORY_WARNING, NULL);
}

- (BOOL)unboundHandleOpenURL:(NSURL*)url
                     options:(NSDictionary<UIApplicationOpenURLOptionsKey, id>*)options {
    NSString* urlString = url.absoluteString ?: @"";
    unbound_ios_lifecycle_event(UNBOUND_LIFECYCLE_OPEN_URL, urlString.UTF8String);
    NSMutableDictionary* info = [NSMutableDictionary dictionary];
    if (url != nil) {
        info[@"url"] = url;
    }
    if (options != nil) {
        info[@"options"] = options;
    }
    [[NSNotificationCenter defaultCenter]
        postNotificationName:kUnityOnOpenURLNotification
                      object:self
                    userInfo:info];
    return YES;
}

- (BOOL)application:(UIApplication*)app
            openURL:(NSURL*)url
            options:(NSDictionary<UIApplicationOpenURLOptionsKey, id>*)options {
    (void)app;
    return [self unboundHandleOpenURL:url options:options];
}

- (BOOL)application:(UIApplication*)app
            openURL:(NSURL*)url
  sourceApplication:(NSString*)sourceApplication
         annotation:(id)annotation {
    (void)app;
    NSMutableDictionary<UIApplicationOpenURLOptionsKey, id>* options = [NSMutableDictionary dictionary];
    if (sourceApplication != nil) {
        options[UIApplicationOpenURLOptionsSourceApplicationKey] = sourceApplication;
    }
    if (annotation != nil) {
        options[UIApplicationOpenURLOptionsAnnotationKey] = annotation;
    }
    return [self unboundHandleOpenURL:url options:options];
}

- (BOOL)application:(UIApplication*)application
    continueUserActivity:(NSUserActivity*)userActivity
      restorationHandler:(void (^)(NSArray<id<UIUserActivityRestoring>>* _Nullable))restorationHandler {
    (void)application;
    (void)restorationHandler;
    NSString* link = userActivity.webpageURL.absoluteString ?: userActivity.activityType ?: @"";
    unbound_ios_lifecycle_event(UNBOUND_LIFECYCLE_CONTINUE_USER_ACTIVITY, link.UTF8String);
    NSMutableDictionary* info = [NSMutableDictionary dictionary];
    if (userActivity != nil) {
        info[@"userActivity"] = userActivity;
    }
    [[NSNotificationCenter defaultCenter]
        postNotificationName:kUnityOnContinueUserActivityNotification
                      object:self
                    userInfo:info];
    return YES;
}

@end
