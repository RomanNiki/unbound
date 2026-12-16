#pragma once
#import <Foundation/Foundation.h>
#import <UIKit/UIKit.h>
#include "PluginBase/Unity/IUnityInterface.h"

#ifdef __cplusplus
extern "C" {
#endif

UNITY_INTERFACE_EXPORT UIWindow* UnityGetMainWindow(void);
UNITY_INTERFACE_EXPORT UIViewController* UnityGetGLViewController(void);
UNITY_INTERFACE_EXPORT UIView* UnityGetGLView(void);
UNITY_INTERFACE_EXPORT int UnityIsPaused(void);
UNITY_INTERFACE_EXPORT void UnityPause(int pause);
UNITY_INTERFACE_EXPORT void UnityUpdateMuteState(int mute);
UNITY_INTERFACE_EXPORT void UnitySetAbsoluteURL(const char* url);
UNITY_INTERFACE_EXPORT void UnitySendMessage(const char* obj, const char* method, const char* msg);
UNITY_INTERFACE_EXPORT void UnityRegisterRenderingPlugin(UnityPluginLoadFunc loadPlugin, UnityPluginUnloadFunc unloadPlugin);
UNITY_INTERFACE_EXPORT void UnityRegisterRenderingPluginV5(UnityPluginLoadFunc loadPlugin, UnityPluginUnloadFunc unloadPlugin);

#ifdef __cplusplus
}
#endif
