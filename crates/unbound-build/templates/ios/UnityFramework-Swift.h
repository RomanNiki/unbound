#pragma once
#ifndef UNBOUND_UNITY_FRAMEWORK_SWIFT_H
#define UNBOUND_UNITY_FRAMEWORK_SWIFT_H

// Compatibility bridge for Objective-C/Objective-C++ plugins importing
// <UnityFramework/UnityFramework-Swift.h> or "UnityFramework/UnityFramework-Swift.h".
// When Swift iOS plugins are present, Xcode generates $(DERIVED_FILE_DIR)/UnityFramework-Swift.h
// via SWIFT_OBJC_INTERFACE_HEADER_NAME and this header forwards directly to it.
// When no Swift sources are present, it falls back to Foundation so unconditional imports compile.
#if __has_include(<UnityFramework-Swift.h>)
#import <UnityFramework-Swift.h>
#else
#import <Foundation/Foundation.h>
#endif

#endif // UNBOUND_UNITY_FRAMEWORK_SWIFT_H
