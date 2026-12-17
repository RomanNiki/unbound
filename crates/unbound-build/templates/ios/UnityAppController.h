#pragma once
#import <UIKit/UIKit.h>
#import <QuartzCore/QuartzCore.h>
#import <Metal/Metal.h>
#include "PluginBase/Unity/IUnityInterface.h"
#include "PluginBase/Unity/IUnityGraphics.h"
#import "PluginBase/AppDelegateListener.h"
#import "PluginBase/LifeCycleListener.h"

extern NSString* const kUnityDidFinishLaunchingNotification;
extern NSString* const kUnityOnOpenURLNotification;
extern NSString* const kUnityOnContinueUserActivityNotification;

@interface UnityMetalView : UIView
@end

@interface UnityViewController : UIViewController
@end

@interface UnityAppController : NSObject <UIApplicationDelegate>
@property (nonatomic, strong) UIWindow* window;
@property (nonatomic, strong) UIViewController* rootViewController;
@property (nonatomic, strong) UnityMetalView* unityView;
@property (nonatomic, copy) void (^quitHandler)(void);

- (void)startUnity:(UIApplication*)application;
- (void)repaintDisplayLink;
@end

#ifdef __cplusplus
extern "C" {
#endif

// Standard Unity iOS C ABI exports used by commercial SDKs (Firebase, AppLovin MAX, AppsFlyer,
// AdMob, Facebook, StoreKit, ATT, WebViews).
UNITY_INTERFACE_EXPORT UnityAppController* UnityGetAppDelegate(void);
UNITY_INTERFACE_EXPORT UIWindow* UnityGetMainWindow(void);
UNITY_INTERFACE_EXPORT UIViewController* UnityGetGLViewController(void);
UNITY_INTERFACE_EXPORT UIView* UnityGetGLView(void);
UNITY_INTERFACE_EXPORT id<MTLDevice> UnityGetMetalDevice(void);
UNITY_INTERFACE_EXPORT int UnityIsPaused(void);
UNITY_INTERFACE_EXPORT void UnityPause(int pause);
UNITY_INTERFACE_EXPORT void UnityUpdateMuteState(int mute);
UNITY_INTERFACE_EXPORT void UnitySetAbsoluteURL(const char* url);
UNITY_INTERFACE_EXPORT extern const char* AppControllerClassName;
extern BOOL _didResignActive;

static inline UnityAppController* GetAppController(void) {
    return UnityGetAppDelegate();
}

UNITY_INTERFACE_EXPORT void UnitySendMessage(const char* obj, const char* method, const char* msg);
UNITY_INTERFACE_EXPORT void UnityRegisterRenderingPlugin(UnityPluginLoadFunc loadPlugin, UnityPluginUnloadFunc unloadPlugin);
UNITY_INTERFACE_EXPORT void UnityRegisterRenderingPluginV5(UnityPluginLoadFunc loadPlugin, UnityPluginUnloadFunc unloadPlugin);

// Blittable device metrics, touch points, and managed runtime hooks shared with libunbound_ios.a
// and Unbound.IosHost (NativeAOT).
typedef struct UnboundIosCutoutRect {
    float x;
    float y;
    float width;
    float height;
} UnboundIosCutoutRect;

typedef struct UnboundIosDeviceMetrics {
    const char* system_version_utf8;
    const char* machine_model_utf8;
    const char* vendor_identifier_utf8;
    int32_t low_power_mode;
    int32_t ios_app_on_mac;
    int32_t runs_on_simulator;
    int32_t screen_width;
    int32_t screen_height;
    float screen_dpi;
    float safe_area_x;
    float safe_area_y;
    float safe_area_width;
    float safe_area_height;
    int32_t screen_orientation;
    const UnboundIosCutoutRect* cutouts;
    int32_t cutout_count;
} UnboundIosDeviceMetrics;

typedef struct UnboundIosTouchPoint {
    int32_t finger_id;
    float pos_x;
    float pos_y;
    float raw_pos_x;
    float raw_pos_y;
    float delta_x;
    float delta_y;
    float delta_time;
    int32_t tap_count;
    int32_t phase;
    float pressure;
    float max_pressure;
    float radius;
    float radius_variance;
    int32_t touch_type;
} UnboundIosTouchPoint;

typedef struct UnboundIosFrameState {
    int32_t screen_width;
    int32_t screen_height;
    float screen_dpi;
    float safe_area_x;
    float safe_area_y;
    float safe_area_width;
    float safe_area_height;
    int32_t screen_orientation;
    int32_t low_power_mode;
    const UnboundIosTouchPoint* touches;
    int32_t touch_count;
    const UnboundIosCutoutRect* cutouts;
    int32_t cutout_count;
} UnboundIosFrameState;

typedef struct UnboundIosManagedHooks {
    int32_t (*boot)(const char*, const char*, const char*, const UnboundIosDeviceMetrics*);
    int32_t (*tick)(double, const UnboundIosFrameState*);
    int32_t (*send_message)(const char*, const char*, const char*);
    void (*lifecycle)(int32_t, const char*);
    void (*shutdown)(void);
} UnboundIosManagedHooks;

typedef void (*UnboundIosNativeLogSink)(int32_t level, const char* msg);

// Internal Rust runtime FFI (libunbound_ios.a).
int32_t unbound_ios_init(const char* bundle_data_dir);
int32_t unbound_ios_attach_metal_layer(void* ca_metal_layer, uint32_t width, uint32_t height);
void unbound_ios_resize(uint32_t width, uint32_t height);
int32_t unbound_ios_render_frame(void);
void unbound_ios_pause(void);
void unbound_ios_resume(void);
void unbound_ios_shutdown(void);
void unbound_ios_lifecycle_event(int32_t kind, const char* payload);
void unbound_ios_unity_send_message(const char* obj, const char* method, const char* msg);
void unbound_ios_issue_plugin_event(UnityRenderingEvent callback, int32_t event_id);
void unbound_ios_issue_plugin_event_and_data(UnityRenderingEventAndData callback, int32_t event_id, void* data);
void unbound_ios_set_native_log_sink(UnboundIosNativeLogSink sink);
void unbound_ios_register_managed_hooks(const UnboundIosManagedHooks* hooks);
int32_t unbound_ios_boot_managed(const char* data_dir, const char* docs_dir, const char* cache_dir, const UnboundIosDeviceMetrics* metrics);
void unbound_ios_update_display_metrics(int32_t width, int32_t height, float dpi, float safe_x, float safe_y, float safe_w, float safe_h, int32_t orientation, int32_t low_power_mode);
void unbound_ios_update_display_metrics_from_insets(int32_t width, int32_t height, float scale, float dpi, float inset_left_pt, float inset_top_pt, float inset_right_pt, float inset_bottom_pt, int32_t orientation, int32_t low_power_mode);
void unbound_ios_set_touches(const UnboundIosTouchPoint* touches, int32_t count);
void unbound_ios_set_target_frame_rate(int32_t fps);
int32_t unbound_ios_target_frame_rate(void);
int32_t unbound_ios_effective_target_frame_rate(void);
void unbound_ios_managed_log(int32_t level, const uint8_t* utf8, int32_t length);
void unbound_ios_render_submit_commands(const uint8_t* bytes, int64_t length);
void unbound_ios_render_submit_commands_ex(const uint8_t* bytes, int64_t length, int32_t end_frames, uint32_t flags);
void unbound_ios_render_upload_mesh(uint64_t handle, const void* mesh);
void unbound_ios_render_release_mesh(uint64_t handle);
void unbound_ios_render_upload_texture(uint64_t handle, const void* texture);
int32_t unbound_ios_render_import_texture(uint64_t handle, const uint8_t* guid, int32_t guid_len, void* out_info);
void unbound_ios_render_release_texture(uint64_t handle);
void unbound_ios_render_update_material(uint64_t handle, const void* material);
void unbound_ios_render_release_material(uint64_t handle);
int32_t unbound_ios_render_read_pixels(uint64_t texture, int32_t x, int32_t y, int32_t width, int32_t height, int32_t is_float, void* out_buf);
int32_t unbound_ios_render_read_texture(uint64_t texture, int32_t mip, int32_t layer, int32_t x, int32_t y, int32_t width, int32_t height, int32_t flags, void* out_buf);
int32_t unbound_ios_render_read_buffer(uint64_t buffer, int64_t offset, int64_t size, void* out_buf);
uint64_t unbound_ios_render_read_buffer_async(uint64_t buffer, int64_t offset, int64_t size);
uint64_t unbound_ios_render_read_texture_async(uint64_t texture, int32_t mip, int32_t layer, int32_t x, int32_t y, int32_t width, int32_t height, int32_t flags);
void unbound_ios_render_poll_async_readbacks(void);
int32_t unbound_ios_render_try_take_async_readback(uint64_t id, void* out_buf);
int32_t unbound_ios_render_wait_async_readback(uint64_t id, void* out_buf);
void unbound_ios_render_cancel_async_readback(uint64_t id);
uint64_t unbound_ios_render_gpu_submitted_frame_id(void);
uint64_t unbound_ios_render_gpu_frame_time_ns(uint64_t gpu_frame_id);
uint64_t unbound_ios_render_graphics_fence_completed(void);
uint32_t unbound_ios_render_build_and_upload_particle_meshes_batch(const void* request);
uint32_t unbound_ios_render_build_and_upload_sprite_batch(const void* items, uint32_t item_count, void* out_chunks, uint32_t max_chunks);
void unbound_ios_render_sprite_batch_end_frame(int32_t release_all);
uint32_t unbound_ios_render_gpu_shader_caps(void);
uint64_t unbound_ios_display_version(void);
uint64_t unbound_ios_render_native_texture(uint64_t texture, int32_t depth);
int32_t unbound_ios_render_external_texture(uint64_t texture, uint64_t native, const void* info, void* out_buf);
int32_t unbound_ios_call_binary(const uint8_t* method, int32_t method_len, const uint8_t* req, int32_t req_len, const uint8_t* blob, int64_t blob_len, void* out_json, void* out_blob);
int32_t unbound_ios_texture_decode_blocks(int32_t format, uint32_t width, uint32_t height, uint32_t flags, const uint8_t* blocks, int64_t blocks_len, void* out_buf);
int32_t unbound_ios_decode_block_texel(int32_t format, const uint8_t* block, uint32_t index, float* output);
int32_t unbound_ios_image_encode(int32_t encoding, int32_t quality, const uint8_t* pixels, int32_t width, int32_t height, int32_t is_float, void* out_buf);
int32_t unbound_ios_font_glyph(uint64_t font, uint32_t codepoint, float size, int32_t style, void* out_info, void* out_buf);
uint32_t unbound_ios_font_glyph_index(uint64_t font, uint32_t codepoint);
int32_t unbound_ios_font_render_glyph(uint64_t font, uint32_t glyph, int32_t pixel_size, int32_t load_flags, int32_t render_mode, int32_t padding, void* out_info, void* out_buf);
int32_t unbound_ios_decode_image(const uint8_t* data, int32_t data_len, int32_t* out_width, int32_t* out_height, int32_t* out_is_jpeg, uint8_t** out_pixels, int32_t* out_pixels_len);
void unbound_ios_free_bytes(uint8_t* ptr);

UNITY_INTERFACE_EXPORT void UnboundSetAppControllerClass(Class cls);
UNITY_INTERFACE_EXPORT Class UnboundGetAppControllerClass(void);

#ifdef __cplusplus
}
#endif

// Standard Unity macro allowing native iOS plugins to subclass UnityAppController.
#define IMPL_APP_CONTROLLER_SUBCLASS(ClassName) \
    @interface ClassName (UnboundOverrideAppDelegate) \
    @end \
    @implementation ClassName (UnboundOverrideAppDelegate) \
    + (void)load { \
        UnboundSetAppControllerClass([ClassName class]); \
    } \
    @end
