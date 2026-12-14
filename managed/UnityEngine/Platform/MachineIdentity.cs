using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>
    /// The machine as the Linux Editor's SystemInfo reports it (measured: tests/projects/appfacts).
    /// The graphics device is the Editor's OpenGL Core 4.5 device, so its name, vendor, version
    /// and memory are the OpenGL driver's own strings, read from a context made on the GPU's EGL
    /// device: GL_RENDERER, GL_VENDOR, "OpenGL " + GL_VERSION, and the dedicated video memory
    /// (NVX_gpu_memory_info, or the kernel's VRAM total). The ids are the GPU's PCI vendor and
    /// device. The processor's manufacturer and clock are /proc/cpuinfo's vendor_id and current
    /// "cpu MHz"; the OS is "Linux major.minor NAME VERSION_ID 64bit" from /etc/os-release.
    /// </summary>
    internal static class MachineIdentity
    {
        internal sealed class Gpu
        {
            internal string Name, Vendor, Version;
            internal int VendorId, DeviceId, MemoryMb;
            /// <summary>The largest buffer the device makes, in bytes (0: not read).</summary>
            internal long MaxBufferBytes;
        }

        static readonly Lazy<Dictionary<string, string>> s_Cpu = new Lazy<Dictionary<string, string>>(ReadCpu);

        internal sealed class MacHostInfo
        {
            internal string OperatingSystem, ProcessorType, ProcessorManufacturer;
            internal int ProcessorCount, ProcessorFrequency, SystemMemoryMb;
            internal string DeviceModel, DeviceName, DeviceUniqueIdentifier;
            internal Gpu Metal;
        }

        internal static Func<string, string, string> s_MacHostCallForTests;
        static readonly object s_MacHostLock = new object();
        static bool s_MacHostLoaded;
        static MacHostInfo s_MacHost;

        internal static void ResetMacCacheForTests()
        {
            lock (s_MacHostLock)
            {
                s_MacHostLoaded = false;
                s_MacHost = null;
            }
        }

        static Gpu s_AndroidGpu;
        static string s_AndroidOperatingSystem;
        static string s_AndroidDeviceModel;

        /// <summary>Sets the live Android GPU identity read from `wgpu::Adapter::get_info()`.</summary>
        internal static void SetAndroidGpu(string name, string vendor, string version, int vendorId, int deviceId, int memoryMb = 1024)
        {
            SetMobileGpu(name, vendor, version, vendorId, deviceId, memoryMb > 0 ? memoryMb : 1024, "OpenGL ES 3.0");
        }

        /// <summary>Sets the live iOS Metal GPU identity read from `wgpu::Adapter::get_info()`.</summary>
        internal static void SetIosGpu(string name, string vendor, string version, int vendorId, int deviceId, int memoryMb)
        {
            SetMobileGpu(name, vendor, version, vendorId, deviceId, memoryMb > 0 ? memoryMb : 2048, "Metal");
        }

        static void SetMobileGpu(string name, string vendor, string version, int vendorId, int deviceId, int memoryMb, string defaultVersion)
        {
            if (string.IsNullOrEmpty(name)) return;
            s_AndroidGpu = new Gpu
            {
                Name = name,
                Vendor = string.IsNullOrEmpty(vendor) ? "Unknown" : vendor,
                Version = string.IsNullOrEmpty(version) ? defaultVersion : version,
                VendorId = vendorId,
                DeviceId = deviceId,
                MemoryMb = memoryMb,
            };
        }

        /// <summary>Sets the Android OS and device model strings read from Android system properties.</summary>
        internal static void SetAndroidOs(string operatingSystem, string deviceModel)
        {
            if (!string.IsNullOrEmpty(operatingSystem)) s_AndroidOperatingSystem = operatingSystem;
            if (!string.IsNullOrEmpty(deviceModel)) s_AndroidDeviceModel = deviceModel;
        }

        internal static string AndroidOperatingSystem => s_AndroidOperatingSystem;
        internal static string AndroidDeviceModel => s_AndroidDeviceModel;

        /// <summary>The GPU's identity as the run's graphics device reads it, null when it could
        /// not be read.</summary>
        internal static Gpu Graphics
        {
            get
            {
                if (s_AndroidGpu != null) return s_AndroidGpu;
                if (Compat.MacSystemInfoMeasured && s_MacHostCallForTests != null)
                    return MacHost?.Metal;
                if (OperatingSystem.IsLinux()
                    || (OperatingSystem.IsMacOS() && GraphicsDeviceProfile.Current.Type == UnityEngine.Rendering.GraphicsDeviceType.Metal)
                    || (OperatingSystem.IsWindows() && GraphicsDeviceProfile.Current.Type == UnityEngine.Rendering.GraphicsDeviceType.Vulkan))
                    return GraphicsDeviceProfile.Current.Identity;
                Stubs.Ignored("SystemInfo graphics device", "is not read on this OS yet: the device name, vendor, version, ids and memory answer placeholders");
                return null;
            }
        }

        /// <summary>Cached macOS system identity from the native host (`mac-system-info`), with a
        /// direct OS fallback when running standalone managed tests without a native host.</summary>
        internal static MacHostInfo MacHost
        {
            get
            {
                var call = s_MacHostCallForTests;
                if (call != null)
                {
                    try { return ParseMacSystemInfoJson(call("mac-system-info", "{}")); }
                    catch (Exception) { return null; }
                }
                lock (s_MacHostLock)
                {
                    if (s_MacHostLoaded) return s_MacHost;
                    if (Native.IsReady)
                    {
                        try { s_MacHost = ParseMacSystemInfoJson(Native.Call("mac-system-info", "{}")); }
                        catch (Exception) { s_MacHost = null; }
                    }
                    else if (OperatingSystem.IsMacOS())
                    {
                        s_MacHost = ReadMacInfoDirect();
                    }
                    s_MacHostLoaded = true;
                    return s_MacHost;
                }
            }
        }

        internal static bool TryGetMacHostGpu(out Gpu gpu)
        {
            gpu = MacHost?.Metal;
            return gpu != null;
        }

        /// <summary>Live macOS battery reading from the native host (`mac-battery`), or direct
        /// IOKit fallback in standalone managed tests.</summary>
        internal static (float Level, BatteryStatus Status) ReadMacBattery()
        {
            var call = s_MacHostCallForTests;
            if (call != null)
            {
                try { return ParseMacBatteryJson(call("mac-battery", "{}")); }
                catch (Exception) { return (-1f, BatteryStatus.Unknown); }
            }
            if (Native.IsReady)
            {
                try { return ParseMacBatteryJson(Native.Call("mac-battery", "{}")); }
                catch (Exception) { return (-1f, BatteryStatus.Unknown); }
            }
            if (OperatingSystem.IsMacOS())
                return ReadMacBatteryDirect();
            return (-1f, BatteryStatus.Unknown);
        }

        internal static MacHostInfo ParseMacSystemInfoJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Gpu metal = null;
            if (root.TryGetProperty("metal", out var metalEl) && metalEl.ValueKind == JsonValueKind.Object)
            {
                metal = new Gpu
                {
                    Name = metalEl.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    Vendor = metalEl.TryGetProperty("vendor", out var v) ? v.GetString() ?? "" : "",
                    Version = metalEl.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "",
                    VendorId = metalEl.TryGetProperty("vendorId", out var vid) ? vid.GetInt32() : 0,
                    DeviceId = metalEl.TryGetProperty("deviceId", out var did) ? did.GetInt32() : 0,
                    MemoryMb = metalEl.TryGetProperty("memoryMb", out var mem) ? mem.GetInt32() : 0,
                    MaxBufferBytes = metalEl.TryGetProperty("maxBufferBytes", out var maxBuf) ? maxBuf.GetInt64() : 0,
                };
            }
            return new MacHostInfo
            {
                OperatingSystem = root.TryGetProperty("operatingSystem", out var os) ? os.GetString() ?? "" : "",
                ProcessorType = root.TryGetProperty("processorType", out var pt) ? pt.GetString() ?? "<unknown>" : "<unknown>",
                ProcessorManufacturer = root.TryGetProperty("processorManufacturer", out var pm) ? pm.GetString() ?? "<unknown>" : "<unknown>",
                ProcessorCount = root.TryGetProperty("processorCount", out var pc) ? pc.GetInt32() : 1,
                ProcessorFrequency = root.TryGetProperty("processorFrequency", out var pf) ? pf.GetInt32() : 0,
                SystemMemoryMb = root.TryGetProperty("systemMemoryMb", out var sm) ? sm.GetInt32() : 1024,
                DeviceModel = root.TryGetProperty("deviceModel", out var dm) ? dm.GetString() ?? "" : "",
                DeviceName = root.TryGetProperty("deviceName", out var dn) ? dn.GetString() ?? "" : "",
                DeviceUniqueIdentifier = root.TryGetProperty("deviceUniqueIdentifier", out var du) ? du.GetString() ?? "" : "",
                Metal = metal,
            };
        }

        internal static (float Level, BatteryStatus Status) ParseMacBatteryJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return (-1f, BatteryStatus.Unknown);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            float level = root.TryGetProperty("level", out var lvl) ? lvl.GetSingle() : -1f;
            int statusRaw = root.TryGetProperty("status", out var st) ? st.GetInt32() : (int)BatteryStatus.Unknown;
            var status = statusRaw >= (int)BatteryStatus.Unknown && statusRaw <= (int)BatteryStatus.Full
                ? (BatteryStatus)statusRaw
                : BatteryStatus.Unknown;
            return (level, status);
        }

        internal static string CollapseBrandWhitespace(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return raw ?? "";
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                if (IsAsciiSpace(raw[i]) && i + 1 < raw.Length && IsAsciiSpace(raw[i + 1]))
                    continue;
                sb.Append(raw[i]);
            }
            return sb.ToString();
        }

        static bool IsAsciiSpace(char c) => c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\v' || c == '\f';

        internal static string ClassifyMacProcessorManufacturer(string brand)
        {
            if (string.IsNullOrEmpty(brand)) return "<unknown>";
            var lower = brand.ToLowerInvariant();
            if (lower.Contains("intel")) return "Intel";
            if (lower.Contains("apple")) return "Apple";
            return "<unknown>";
        }

        internal static int MacProcessorFrequencyFromTimebase(long? tbfrequency) =>
            tbfrequency.HasValue ? (int)((double)tbfrequency.Value / 10000.0) : 0;

        internal static string CpuField(string name) => s_Cpu.Value.TryGetValue(name, out var value) ? value : null;

        static Dictionary<string, string> ReadCpu()
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                foreach (var line in File.ReadLines("/proc/cpuinfo"))
                {
                    if (line.Length == 0) break; // the first processor's block
                    int colon = line.IndexOf(':');
                    if (colon > 0) fields.TryAdd(line.Substring(0, colon).Trim(), line.Substring(colon + 1).Trim());
                }
            }
            catch (Exception) { }
            return fields;
        }

        [DllImport("libc", EntryPoint = "sysctlbyname")]
        static extern unsafe int SysctlByName(byte* name, void* value, nuint* length, void* newValue, nuint newLength);

        /// <summary>macOS sysctl <paramref name="name"/> into <paramref name="value"/> (at most
        /// <paramref name="capacity"/> bytes, null to ask the size); its length, or -1.</summary>
        static unsafe long Sysctl(string name, byte* value, nuint capacity)
        {
            if (!OperatingSystem.IsMacOS()) return -1;
            var utf8 = System.Text.Encoding.UTF8.GetBytes(name + "\0");
            nuint length = capacity;
            fixed (byte* key = utf8)
                return SysctlByName(key, value, &length, null, 0) == 0 ? (long)length : -1;
        }

        /// <summary>A macOS sysctl string (<c>machdep.cpu.brand_string</c>, <c>hw.model</c>), null
        /// when it cannot be read.</summary>
        internal static unsafe string MacSysctlString(string name)
        {
            long size = Sysctl(name, null, 0);
            if (size <= 0 || size > 4096) return null;
            var bytes = new byte[size];
            fixed (byte* buffer = bytes)
                size = Sysctl(name, buffer, (nuint)bytes.Length);
            if (size <= 0) return null;
            int end = Array.IndexOf(bytes, (byte)0, 0, (int)size);
            return System.Text.Encoding.UTF8.GetString(bytes, 0, end < 0 ? (int)size : end);
        }

        /// <summary>A macOS sysctl integer of 4 or 8 bytes, or the first int of a structure
        /// (<c>kern.clockrate</c>'s hz); null when it cannot be read.</summary>
        internal static unsafe long? MacSysctlInteger(string name)
        {
            const int Capacity = 64;
            byte* buffer = stackalloc byte[Capacity];
            long length = Sysctl(name, buffer, Capacity);
            return length == 8 ? *(long*)buffer : length >= 4 ? *(int*)buffer : null;
        }

        // ------------------------------------------------------------ direct macOS fallback (standalone tests)

        const string MacCoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        const string MacIOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
        const string MacSysConfig = "/System/Library/Frameworks/SystemConfiguration.framework/SystemConfiguration";
        const string MacFoundation = "/System/Library/Frameworks/Foundation.framework/Foundation";
        const string MacObjC = "/usr/lib/libobjc.A.dylib";
        const uint kCFStringEncodingUTF8 = 0x08000100;
        const int kCFNumberIntType = 9;

        [StructLayout(LayoutKind.Sequential)]
        struct MacOsVersion
        {
            public nint Major;
            public nint Minor;
            public nint Patch;
        }

        [DllImport(MacCoreFoundation)] static extern void CFRelease(IntPtr cf);
        [DllImport(MacCoreFoundation)] static extern nuint CFGetTypeID(IntPtr cf);
        [DllImport(MacCoreFoundation)] static extern nuint CFStringGetTypeID();
        [DllImport(MacCoreFoundation)] static extern nuint CFBooleanGetTypeID();
        [DllImport(MacCoreFoundation)] static extern nuint CFNumberGetTypeID();
        [DllImport(MacCoreFoundation)] static extern unsafe IntPtr CFStringCreateWithCString(IntPtr alloc, byte* cStr, uint encoding);
        [DllImport(MacCoreFoundation)] static extern nint CFStringGetLength(IntPtr str);
        [DllImport(MacCoreFoundation)] static extern nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);
        [DllImport(MacCoreFoundation)] static extern unsafe byte CFStringGetCString(IntPtr str, byte* buffer, nint bufferSize, uint encoding);
        [DllImport(MacCoreFoundation)] static extern nint CFArrayGetCount(IntPtr array);
        [DllImport(MacCoreFoundation)] static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, nint index);
        [DllImport(MacCoreFoundation)] static extern IntPtr CFDictionaryGetValue(IntPtr dict, IntPtr key);
        [DllImport(MacCoreFoundation)] static extern byte CFBooleanGetValue(IntPtr boolean);
        [DllImport(MacCoreFoundation)] static extern unsafe byte CFNumberGetValue(IntPtr number, int type, void* value);

        [DllImport(MacIOKit)] static extern unsafe uint IORegistryEntryFromPath(uint mainPort, byte* path);
        [DllImport(MacIOKit)] static extern IntPtr IORegistryEntryCreateCFProperty(uint entry, IntPtr key, IntPtr allocator, uint options);
        [DllImport(MacIOKit)] static extern int IOObjectRelease(uint obj);
        [DllImport(MacIOKit)] static extern IntPtr IOPSCopyPowerSourcesInfo();
        [DllImport(MacIOKit)] static extern IntPtr IOPSCopyPowerSourcesList(IntPtr blob);
        [DllImport(MacIOKit)] static extern IntPtr IOPSGetPowerSourceDescription(IntPtr blob, IntPtr ps);
        [DllImport(MacSysConfig)] static extern IntPtr SCDynamicStoreCopyComputerName(IntPtr store, IntPtr nameEncoding);

        [DllImport(MacObjC)] static extern unsafe IntPtr objc_getClass(byte* name);
        [DllImport(MacObjC)] static extern unsafe IntPtr sel_registerName(byte* name);
        [DllImport(MacObjC)] static extern IntPtr objc_autoreleasePoolPush();
        [DllImport(MacObjC)] static extern void objc_autoreleasePoolPop(IntPtr pool);
        [DllImport(MacObjC, EntryPoint = "objc_msgSend")] static extern IntPtr ObjCSendPtr(IntPtr receiver, IntPtr selector);
        [DllImport(MacObjC, EntryPoint = "objc_msgSend")] static extern MacOsVersion ObjCSendOsVersion(IntPtr receiver, IntPtr selector);
        [DllImport(MacObjC, EntryPoint = "objc_msgSend_stret")] static extern void ObjCSendOsVersionStret(out MacOsVersion result, IntPtr receiver, IntPtr selector);

        static unsafe IntPtr CfLiteral(ReadOnlySpan<byte> utf8NullTerminated)
        {
            fixed (byte* p = utf8NullTerminated)
                return CFStringCreateWithCString(IntPtr.Zero, p, kCFStringEncodingUTF8);
        }

        static unsafe string CfToManagedString(IntPtr cf)
        {
            if (cf == IntPtr.Zero || CFGetTypeID(cf) != CFStringGetTypeID()) return null;
            nint chars = CFStringGetLength(cf);
            nint maxBytes = CFStringGetMaximumSizeForEncoding(chars, kCFStringEncodingUTF8) + 1;
            if (maxBytes <= 0 || maxBytes > 65536) return "";
            var buf = new byte[maxBytes];
            fixed (byte* p = buf)
                if (CFStringGetCString(cf, p, maxBytes, kCFStringEncodingUTF8) == 0) return null;
            int end = Array.IndexOf(buf, (byte)0);
            return Encoding.UTF8.GetString(buf, 0, end < 0 ? buf.Length : end);
        }

        static unsafe string ReadMacOperatingSystemDirect()
        {
            NativeLibrary.TryLoad(MacFoundation, out _);
            IntPtr pool = objc_autoreleasePoolPush();
            try
            {
                IntPtr cls;
                IntPtr selInfo, selVer;
                fixed (byte* pCls = "NSProcessInfo\0"u8) cls = objc_getClass(pCls);
                fixed (byte* pInfo = "processInfo\0"u8) selInfo = sel_registerName(pInfo);
                fixed (byte* pVer = "operatingSystemVersion\0"u8) selVer = sel_registerName(pVer);
                if (cls == IntPtr.Zero) return $"Mac OS X {Environment.OSVersion.Version.ToString(3)}";
                IntPtr info = ObjCSendPtr(cls, selInfo);
                if (info == IntPtr.Zero) return $"Mac OS X {Environment.OSVersion.Version.ToString(3)}";
                MacOsVersion ver;
                if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
                    ObjCSendOsVersionStret(out ver, info, selVer);
                else
                    ver = ObjCSendOsVersion(info, selVer);
                return $"Mac OS X {ver.Major}.{ver.Minor}.{ver.Patch}";
            }
            catch (Exception)
            {
                return $"Mac OS X {Environment.OSVersion.Version.ToString(3)}";
            }
            finally
            {
                objc_autoreleasePoolPop(pool);
            }
        }

        static string ReadMacComputerNameDirect()
        {
            try
            {
                IntPtr cf = SCDynamicStoreCopyComputerName(IntPtr.Zero, IntPtr.Zero);
                if (cf == IntPtr.Zero) return "";
                try { return CfToManagedString(cf) ?? ""; }
                finally { CFRelease(cf); }
            }
            catch (Exception) { return ""; }
        }

        static unsafe string ReadMacPlatformUuidDirect()
        {
            try
            {
                uint entry;
                fixed (byte* path = "IOService:/\0"u8)
                    entry = IORegistryEntryFromPath(0, path);
                if (entry == 0) return "";
                IntPtr key = CfLiteral("IOPlatformUUID\0"u8);
                try
                {
                    IntPtr prop = key != IntPtr.Zero ? IORegistryEntryCreateCFProperty(entry, key, IntPtr.Zero, 0) : IntPtr.Zero;
                    if (prop == IntPtr.Zero) return "";
                    try { return CfToManagedString(prop) ?? ""; }
                    finally { CFRelease(prop); }
                }
                finally
                {
                    if (key != IntPtr.Zero) CFRelease(key);
                    IOObjectRelease(entry);
                }
            }
            catch (Exception) { return ""; }
        }

        static MacHostInfo ReadMacInfoDirect()
        {
            string rawBrand = MacSysctlString("machdep.cpu.brand_string");
            string brand = rawBrand != null ? CollapseBrandWhitespace(rawBrand) : "<unknown>";
            long? memBytes = MacSysctlInteger("hw.memsize");
            long? ncpu = MacSysctlInteger("hw.ncpu");
            long? tbfreq = MacSysctlInteger("hw.tbfrequency");
            return new MacHostInfo
            {
                OperatingSystem = ReadMacOperatingSystemDirect(),
                ProcessorType = brand,
                ProcessorManufacturer = ClassifyMacProcessorManufacturer(brand),
                ProcessorCount = ncpu is > 0 ? (int)ncpu.Value : 1,
                ProcessorFrequency = MacProcessorFrequencyFromTimebase(tbfreq),
                SystemMemoryMb = memBytes is > 0 ? (int)((ulong)memBytes.Value >> 20) : 1024,
                DeviceModel = MacSysctlString("hw.model") ?? "",
                DeviceName = ReadMacComputerNameDirect(),
                DeviceUniqueIdentifier = ReadMacPlatformUuidDirect(),
            };
        }

        static unsafe (float Level, BatteryStatus Status) ReadMacBatteryDirect()
        {
            try
            {
                IntPtr blob = IOPSCopyPowerSourcesInfo();
                if (blob == IntPtr.Zero) return (-1f, BatteryStatus.Unknown);
                IntPtr list = IntPtr.Zero;
                IntPtr kType = CfLiteral("Type\0"u8);
                IntPtr kCur = CfLiteral("Current Capacity\0"u8);
                IntPtr kMax = CfLiteral("Max Capacity\0"u8);
                IntPtr kState = CfLiteral("Power Source State\0"u8);
                IntPtr kCharged = CfLiteral("Is Charged\0"u8);
                IntPtr kCharging = CfLiteral("Is Charging\0"u8);
                try
                {
                    list = IOPSCopyPowerSourcesList(blob);
                    if (list == IntPtr.Zero) return (-1f, BatteryStatus.Unknown);
                    nint count = CFArrayGetCount(list);
                    for (nint i = 0; i < count; i++)
                    {
                        IntPtr desc = IOPSGetPowerSourceDescription(blob, CFArrayGetValueAtIndex(list, i));
                        if (desc == IntPtr.Zero) continue;
                        if (CfToManagedString(CFDictionaryGetValue(desc, kType)) != "InternalBattery") continue;

                        float level = -1f;
                        IntPtr curObj = CFDictionaryGetValue(desc, kCur);
                        IntPtr maxObj = CFDictionaryGetValue(desc, kMax);
                        int cur = 0, max = 0;
                        if (curObj != IntPtr.Zero && maxObj != IntPtr.Zero
                            && CFGetTypeID(curObj) == CFNumberGetTypeID()
                            && CFGetTypeID(maxObj) == CFNumberGetTypeID()
                            && CFNumberGetValue(curObj, kCFNumberIntType, &cur) != 0
                            && CFNumberGetValue(maxObj, kCFNumberIntType, &max) != 0
                            && max != 0)
                        {
                            level = (float)cur / (float)max;
                        }

                        string state = CfToManagedString(CFDictionaryGetValue(desc, kState));
                        BatteryStatus status;
                        if (state != "AC Power")
                        {
                            status = BatteryStatus.Discharging;
                        }
                        else
                        {
                            IntPtr chargedObj = CFDictionaryGetValue(desc, kCharged);
                            IntPtr chargingObj = CFDictionaryGetValue(desc, kCharging);
                            bool isCharged = chargedObj != IntPtr.Zero && CFGetTypeID(chargedObj) == CFBooleanGetTypeID() && CFBooleanGetValue(chargedObj) != 0;
                            bool isCharging = chargingObj != IntPtr.Zero && CFGetTypeID(chargingObj) == CFBooleanGetTypeID() && CFBooleanGetValue(chargingObj) != 0;
                            status = isCharged ? BatteryStatus.Full
                                : isCharging ? BatteryStatus.Charging
                                : BatteryStatus.NotCharging;
                        }
                        return (level, status);
                    }
                    return (-1f, BatteryStatus.Unknown);
                }
                finally
                {
                    if (kType != IntPtr.Zero) CFRelease(kType);
                    if (kCur != IntPtr.Zero) CFRelease(kCur);
                    if (kMax != IntPtr.Zero) CFRelease(kMax);
                    if (kState != IntPtr.Zero) CFRelease(kState);
                    if (kCharged != IntPtr.Zero) CFRelease(kCharged);
                    if (kCharging != IntPtr.Zero) CFRelease(kCharging);
                    if (list != IntPtr.Zero) CFRelease(list);
                    CFRelease(blob);
                }
            }
            catch (Exception)
            {
                return (-1f, BatteryStatus.Unknown);
            }
        }

        /// <summary>"Linux 7.0 Ubuntu 26.04 64bit": the kernel's major.minor, then the
        /// distribution's NAME and VERSION_ID.</summary>
        internal static string LinuxOperatingSystem()
        {
            var version = Environment.OSVersion.Version;
            string text = $"Linux {version.Major}.{version.Minor}";
            try
            {
                string name = null, id = null;
                foreach (var line in File.ReadLines("/etc/os-release"))
                {
                    if (line.StartsWith("NAME=", StringComparison.Ordinal)) name = line.Substring(5).Trim('"');
                    else if (line.StartsWith("VERSION_ID=", StringComparison.Ordinal)) id = line.Substring(11).Trim('"');
                }
                if (!string.IsNullOrEmpty(name)) text += " " + name;
                if (!string.IsNullOrEmpty(id)) text += " " + id;
            }
            catch (Exception) { }
            return text + (Environment.Is64BitOperatingSystem ? " 64bit" : " 32bit");
        }

        // ------------------------------------------------------------------ GPU through EGL

        const uint EGL_PLATFORM_DEVICE_EXT = 0x313F, EGL_OPENGL_API = 0x30A2;
        const int EGL_DRM_DEVICE_FILE_EXT = 0x3233, EGL_NONE = 0x3038;
        const int EGL_DRAW = 0x3059, EGL_READ = 0x305A;
        const int EGL_CONTEXT_MAJOR_VERSION = 0x3098, EGL_CONTEXT_MINOR_VERSION = 0x30FB;
        const int EGL_CONTEXT_OPENGL_PROFILE_MASK = 0x30FD, EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT = 1;
        const uint GL_VENDOR = 0x1F00, GL_RENDERER = 0x1F01, GL_VERSION = 0x1F02;
        const uint GL_GPU_MEMORY_INFO_DEDICATED_VIDMEM_NVX = 0x9047, GL_NO_ERROR = 0;

        // CoreModule disables runtime marshalling, so every signature is blittable: EGLBoolean and
        // EGLenum are uint, EGLint int, handles (EGLDisplay, EGLContext, EGLSurface, EGLDeviceEXT)
        // IntPtr, strings and lists pointers; extension and GL entry points are function pointers.
        [DllImport("libEGL.so.1")] static extern unsafe IntPtr eglGetProcAddress(byte* name);
        [DllImport("libEGL.so.1")] static extern unsafe uint eglInitialize(IntPtr display, int* major, int* minor);
        [DllImport("libEGL.so.1")] static extern uint eglBindAPI(uint api);
        [DllImport("libEGL.so.1")] static extern uint eglQueryAPI();
        [DllImport("libEGL.so.1")] static extern IntPtr eglGetCurrentDisplay();
        [DllImport("libEGL.so.1")] static extern IntPtr eglGetCurrentContext();
        [DllImport("libEGL.so.1")] static extern IntPtr eglGetCurrentSurface(int readDraw);
        [DllImport("libEGL.so.1")] static extern unsafe IntPtr eglCreateContext(IntPtr display, IntPtr config, IntPtr share, int* attributes);
        [DllImport("libEGL.so.1")] static extern uint eglDestroyContext(IntPtr display, IntPtr context);
        [DllImport("libEGL.so.1")] static extern uint eglMakeCurrent(IntPtr display, IntPtr draw, IntPtr read, IntPtr context);

        static unsafe IntPtr Proc(string name)
        {
            var bytes = System.Text.Encoding.ASCII.GetBytes(name + "\0");
            fixed (byte* p = bytes) return eglGetProcAddress(p);
        }

        /// <summary>The calling thread's EGL state this read changes: the bound client API and the
        /// OpenGL context current on the thread with its display and surfaces.</summary>
        internal struct Binding
        {
            internal IntPtr Display, Draw, Read, Context;
        }

        /// <summary>The OpenGL Core device's identity (read once, by its profile).</summary>
        internal static unsafe Gpu ReadOpenGl()
        {
            if (s_AndroidGpu != null) return s_AndroidGpu;
            try
            {
                var queryDevices = (delegate* unmanaged[Cdecl]<int, IntPtr*, int*, uint>)Proc("eglQueryDevicesEXT");
                var platformDisplay = (delegate* unmanaged[Cdecl]<uint, IntPtr, int*, IntPtr>)Proc("eglGetPlatformDisplayEXT");
                var deviceString = (delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr>)Proc("eglQueryDeviceStringEXT");
                if (queryDevices == null || platformDisplay == null) return Fail("EGL cannot list the GPUs");
                var devices = new IntPtr[16];
                int count = 0;
                fixed (IntPtr* p = devices)
                    if (queryDevices(16, p, &count) == 0 || count <= 0) return Fail("EGL lists no GPU");
                int deviceCount = Math.Min(count, 16);
                var egl = new DriverEgl();
                return WithOpenGl(egl, () =>
                {
                    var previous = new Binding
                    {
                        Display = eglGetCurrentDisplay(), Draw = eglGetCurrentSurface(EGL_DRAW),
                        Read = eglGetCurrentSurface(EGL_READ), Context = eglGetCurrentContext(),
                    };
                    for (int i = 0; i < deviceCount; i++)
                    {
                        var gpu = ReadDevice(devices[i], platformDisplay, deviceString, previous, egl);
                        if (gpu != null) return gpu;
                    }
                    return Fail("no GPU makes an OpenGL 4.5 Core context");
                });
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException || e is InvalidOperationException)
            {
                return Fail("EGL identity read failed: " + e.Message);
            }
        }

        static Gpu Fail(string why)
        {
            Stubs.Ignored("SystemInfo graphics device", $"is not read ({why}): the device name, vendor, version, ids and memory answer placeholders");
            return null;
        }

        // Local injection seam for the identity reader's ownership and failure paths. There is
        // deliberately no Terminate operation: device displays have process-shared lifetimes.
        internal abstract class EglCalls
        {
            internal abstract uint QueryApi();
            internal abstract bool BindApi(uint api);
            internal abstract bool Initialize(IntPtr display);
            internal abstract IntPtr CreateContext(IntPtr display);
            internal abstract bool MakeCurrent(IntPtr display, IntPtr draw, IntPtr read, IntPtr context);
            internal abstract bool DestroyContext(IntPtr display, IntPtr context);
        }

        sealed unsafe class DriverEgl : EglCalls
        {
            internal override uint QueryApi() => eglQueryAPI();
            internal override bool BindApi(uint api) => eglBindAPI(api) != 0;
            internal override bool Initialize(IntPtr display)
            {
                int major, minor;
                return eglInitialize(display, &major, &minor) != 0;
            }
            internal override IntPtr CreateContext(IntPtr display)
            {
                var attributes = stackalloc int[]
                {
                    EGL_CONTEXT_MAJOR_VERSION, 4, EGL_CONTEXT_MINOR_VERSION, 5,
                    EGL_CONTEXT_OPENGL_PROFILE_MASK, EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT, EGL_NONE,
                };
                return eglCreateContext(display, IntPtr.Zero, IntPtr.Zero, attributes);
            }
            internal override bool MakeCurrent(IntPtr display, IntPtr draw, IntPtr read, IntPtr context) =>
                eglMakeCurrent(display, draw, read, context) != 0;
            internal override bool DestroyContext(IntPtr display, IntPtr context) => eglDestroyContext(display, context) != 0;
        }

        internal static Gpu WithOpenGl(EglCalls egl, Func<Gpu> read)
        {
            uint api = egl.QueryApi();
            if (!egl.BindApi(EGL_OPENGL_API)) throw new InvalidOperationException("cannot bind the OpenGL API");
            Gpu gpu = null;
            Exception failure = null;
            try { gpu = read(); }
            catch (Exception e) { failure = e; }
            if (!egl.BindApi(api))
                throw new InvalidOperationException("cannot restore the caller's EGL API" + (failure == null ? "" : ": " + failure.Message), failure);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return gpu;
        }

        internal static Gpu ReadContext(EglCalls egl, IntPtr display, Binding previous, Func<Gpu> read)
        {
            // Initialization is retained for the process, bounded by the single Lazy read of at
            // most 16 devices. Querying a version cannot prove exclusive display ownership.
            if (!egl.Initialize(display)) return null;
            var context = egl.CreateContext(display);
            if (context == IntPtr.Zero) return null;
            bool current = false;
            string cleanupFailure = null;
            Gpu gpu = null;
            Exception readFailure = null;
            try
            {
                current = egl.MakeCurrent(display, IntPtr.Zero, IntPtr.Zero, context);
                if (current) gpu = read();
            }
            catch (Exception e) { readFailure = e; }
            if (current)
            {
                bool restored = previous.Context != IntPtr.Zero
                    ? egl.MakeCurrent(previous.Display, previous.Draw, previous.Read, previous.Context)
                    : egl.MakeCurrent(display, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (!restored)
                {
                    cleanupFailure = "cannot restore the caller's EGL context/surfaces";
                    // A failed restore leaves our context current. Release it before destruction.
                    // On release failure retain it, report failure and never touch foreign state.
                    if (!egl.MakeCurrent(display, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero))
                        throw new InvalidOperationException(cleanupFailure + "; temporary context release failed; current context retained", readFailure);
                }
            }
            if (!egl.DestroyContext(display, context))
                cleanupFailure = (cleanupFailure == null ? "" : cleanupFailure + "; ") + "temporary EGL context destruction failed";
            if (cleanupFailure != null) throw new InvalidOperationException(cleanupFailure, readFailure);
            if (readFailure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(readFailure).Throw();
            return gpu;
        }

        /// <summary>The device's OpenGL strings, using an owned temporary context on a retained
        /// process-shared display. Cleanup failures cannot produce a successful identity.</summary>
        static unsafe Gpu ReadDevice(IntPtr device, delegate* unmanaged[Cdecl]<uint, IntPtr, int*, IntPtr> platformDisplay,
            delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr> deviceString, Binding previous, EglCalls egl)
        {
            int none = EGL_NONE;
            var display = platformDisplay(EGL_PLATFORM_DEVICE_EXT, device, &none);
            if (display == IntPtr.Zero) return null;
            var gpu = ReadContext(egl, display, previous, ReadStrings);
            if (gpu == null) return null;
            string node = deviceString != null ? Marshal.PtrToStringUTF8(deviceString(device, EGL_DRM_DEVICE_FILE_EXT)) : null;
            ReadPci(gpu, node);
            if (gpu.MemoryMb == 0)
                Stubs.Ignored("SystemInfo.graphicsMemorySize", $"is not read for {gpu.Name}: it answers 0");
            return gpu;
        }

        /// <summary>GL_RENDERER, GL_VENDOR, "OpenGL " + GL_VERSION and the dedicated video memory
        /// of the current context; null when the driver does not answer the strings.</summary>
        static unsafe Gpu ReadStrings()
        {
            var getString = (delegate* unmanaged[Cdecl]<uint, IntPtr>)Proc("glGetString");
            var getInteger = (delegate* unmanaged[Cdecl]<uint, int*, void>)Proc("glGetIntegerv");
            var getError = (delegate* unmanaged[Cdecl]<uint>)Proc("glGetError");
            if (getString == null) return null;
            string name = Marshal.PtrToStringUTF8(getString(GL_RENDERER));
            string vendor = Marshal.PtrToStringUTF8(getString(GL_VENDOR));
            string version = Marshal.PtrToStringUTF8(getString(GL_VERSION));
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(vendor) || string.IsNullOrEmpty(version)) return null;
            var gpu = new Gpu { Name = name, Vendor = vendor, Version = "OpenGL " + version };
            if (getInteger != null && getError != null)
            {
                for (int i = 0; i < 64 && getError() != GL_NO_ERROR; i++) { }
                int kib = 0;
                getInteger(GL_GPU_MEMORY_INFO_DEDICATED_VIDMEM_NVX, &kib);
                if (getError() == GL_NO_ERROR && kib > 0) gpu.MemoryMb = kib / 1024;
            }
            return gpu;
        }

        /// <summary>The PCI ids of the device's DRM node (else of the first GPU of the GL vendor),
        /// and the kernel's VRAM total where the driver has no NVX memory query.</summary>
        static void ReadPci(Gpu gpu, string node)
        {
            string directory = null;
            if (!string.IsNullOrEmpty(node)) directory = $"/sys/class/drm/{Path.GetFileName(node)}/device";
            if (directory == null || !File.Exists(directory + "/vendor"))
            {
                string wanted = gpu.Vendor?.StartsWith("NVIDIA", StringComparison.Ordinal) == true ? "0x10de"
                    : gpu.Vendor?.Contains("AMD", StringComparison.Ordinal) == true || gpu.Vendor?.Contains("ATI", StringComparison.Ordinal) == true ? "0x1002"
                    : gpu.Vendor?.Contains("Intel", StringComparison.Ordinal) == true ? "0x8086" : null;
                directory = null;
                try
                {
                    foreach (var card in Directory.GetDirectories("/sys/class/drm", "card*"))
                        if (File.Exists(card + "/device/vendor") && File.ReadAllText(card + "/device/vendor").Trim() == wanted)
                        {
                            directory = card + "/device";
                            break;
                        }
                }
                catch (Exception) { }
            }
            if (directory == null) return;
            gpu.VendorId = Hex(directory + "/vendor");
            gpu.DeviceId = Hex(directory + "/device");
            if (gpu.MemoryMb == 0)
            {
                try { gpu.MemoryMb = (int)(long.Parse(File.ReadAllText(directory + "/mem_info_vram_total").Trim()) >> 20); }
                catch (Exception) { }
            }
        }

        static int Hex(string path)
        {
            try { return Convert.ToInt32(File.ReadAllText(path).Trim(), 16); }
            catch (Exception) { return 0; }
        }
    }
}
