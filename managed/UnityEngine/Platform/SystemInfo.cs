using System;
using Unbound.Runtime;
using System.IO;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>The device as the Editor reports it on this machine, within what Unbound's
    /// renderer does: the run's graphics device (Unbound.Runtime.GraphicsDeviceProfile, chosen at
    /// startup as the Editor chooses it; the Linux Editor's default is OpenGL Core). Answers the
    /// devices share are measured on both (tests/projects/urp CapsProbe).</summary>
    public sealed partial class SystemInfo
    {
        public const string unsupportedIdentifier = "n/a";

        /// <summary>/proc/meminfo's MemTotal in MiB; on macOS hw.memsize in MiB (16384 on a 16 GB
        /// Mac, as the macOS Editor answers).</summary>
        static readonly Lazy<int> s_MemoryMb = new Lazy<int>(() =>
        {
            if (OperatingSystem.IsMacOS() && Unbound.Runtime.MachineIdentity.MacSysctlInteger("hw.memsize") is long bytes and > 0)
                return (int)(bytes / (1024 * 1024));
            try
            {
                foreach (var line in File.ReadLines("/proc/meminfo"))
                    if (line.StartsWith("MemTotal:"))
                        return (int)(long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024);
            }
            catch (Exception) { }
            return 8192;
        });

        /// <summary>/proc/cpuinfo's "model name"; on macOS the CPU's brand string
        /// (<c>Apple M2 Pro</c>, as the macOS Editor answers).</summary>
        static readonly Lazy<string> s_Processor = new Lazy<string>(() =>
        {
            if (OperatingSystem.IsMacOS()) return Unbound.Runtime.MachineIdentity.MacSysctlString("machdep.cpu.brand_string") ?? "Unknown";
            try
            {
                foreach (var line in File.ReadLines("/proc/cpuinfo"))
                    if (line.StartsWith("model name")) return line.Substring(line.IndexOf(':') + 1).Trim();
            }
            catch (Exception) { }
            return "Unknown";
        });

        static readonly Lazy<string> s_DeviceId = new Lazy<string>(() =>
        {
            try
            {
                var id = File.ReadAllText("/etc/machine-id").Trim();
                if (id.Length > 0) return id;
            }
            catch (Exception) { }
            return Environment.MachineName;
        });

        static Unbound.Runtime.MachineIdentity.Gpu Gpu => Unbound.Runtime.MachineIdentity.Graphics;
        static Unbound.Runtime.GraphicsDeviceProfile Device => Unbound.Runtime.GraphicsDeviceProfile.Current;

        /// <summary>Battery charge level in [0, 1] or -1 when unavailable, and battery status.
        /// Measured on Linux without a battery (-1 and Full: tests/projects/appfacts) and on macOS
        /// via IOKit power sources (tests/projects/macsysinfo, Compat.MacSystemInfoMeasured: -1 and
        /// Unknown without an internal battery; Discharging, Full, Charging, NotCharging with one).
        /// On Linux with a battery this follows SDL 2's reader of <c>/sys/class/power_supply</c>
        /// (<see cref="ReadLinuxBattery"/>), unmeasured in the Editor.</summary>
        public static float batteryLevel => ReadBattery().Level;
        public static BatteryStatus batteryStatus => ReadBattery().Status;

        /// <summary>How long a battery reading is reused: the getters are read every frame by
        /// some games, and each reading queries the OS.</summary>
        const long BatteryReadingMilliseconds = 1000;
        static readonly object s_BatteryLock = new object();
        static (float Level, BatteryStatus Status) s_Battery;
        static long s_BatteryReadAt = long.MinValue;
        static bool s_BatteryReadMeasured;

        internal static void ResetBatteryCacheForTests()
        {
            lock (s_BatteryLock)
            {
                s_BatteryReadAt = long.MinValue;
                s_BatteryReadMeasured = false;
            }
        }

        static (float Level, BatteryStatus Status) ReadBattery()
        {
            if (OperatingSystem.IsLinux())
            {
                // The getters may be read from any thread.
                lock (s_BatteryLock)
                {
                    long now = Environment.TickCount64;
                    if (s_BatteryReadAt == long.MinValue || now - s_BatteryReadAt >= BatteryReadingMilliseconds)
                    {
                        s_Battery = ReadLinuxBattery("/sys/class/power_supply", out bool found);
                        s_BatteryReadAt = now;
                        if (found) NoteUnmeasuredBattery();
                    }
                    return s_Battery;
                }
            }
            if (Compat.MacSystemInfoMeasured)
            {
                lock (s_BatteryLock)
                {
                    long now = Environment.TickCount64;
                    if (s_BatteryReadAt == long.MinValue || !s_BatteryReadMeasured || now - s_BatteryReadAt >= BatteryReadingMilliseconds)
                    {
                        s_Battery = Unbound.Runtime.MachineIdentity.ReadMacBattery();
                        s_BatteryReadAt = now;
                        s_BatteryReadMeasured = true;
                    }
                    return s_Battery;
                }
            }
            if (OperatingSystem.IsMacOS())
                Unbound.Runtime.Stubs.Ignored("SystemInfo.batteryLevel/batteryStatus", "do not read the battery on unmeasured macOS releases yet: they answer -1 and Full");
            return (-1f, BatteryStatus.Full);
        }

        /// <summary>A power supply directory as SDL 2 reads it (SDL's sysfs power reader, zlib
        /// licence). Every supply of type Battery counts, except a peripheral's (scope Device).
        /// One marked not present says "no battery"; else its status says charging, on battery,
        /// or charged (Full and Not charging), anything else unknown. Its capacity is the percent
        /// (at most 100), its seconds left are time_to_empty_now, or energy over power while on
        /// battery. Of several batteries the one with the most seconds left is taken; without
        /// seconds, the one with the highest percent. The Editor's statuses for SDL's states:
        /// on battery Discharging, charging Charging, charged and no battery Full, unknown Unknown.</summary>
        internal static (float Level, BatteryStatus Status) ReadLinuxBattery(string powerSupplyRoot) =>
            ReadLinuxBattery(powerSupplyRoot, out _);

        /// <summary>Says once that a battery's own state is read without an Editor measurement.</summary>
        internal static void NoteUnmeasuredBattery() =>
            Unbound.Runtime.Stubs.Ignored("SystemInfo.batteryLevel/batteryStatus",
                "read this machine's battery as SDL 2 reads the power supplies; the Editor's answers on a machine with a battery are not measured");

        /// <param name="found">Whether a system battery was read (false: the measured answer of a machine without one).</param>
        internal static (float Level, BatteryStatus Status) ReadLinuxBattery(string powerSupplyRoot, out bool found)
        {
            found = false;
            string[] dirs;
            try
            {
                if (!Directory.Exists(powerSupplyRoot)) return (-1f, BatteryStatus.Full);
                dirs = Directory.GetDirectories(powerSupplyRoot);
            }
            catch (Exception)
            {
                return (-1f, BatteryStatus.Full);
            }
            var chosenStatus = BatteryStatus.Full;
            long chosenPercent = -1, chosenSeconds = -1;
            foreach (var dir in dirs)
            {
                if (!string.Equals(ReadTrimmed(Path.Combine(dir, "type")), "Battery", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(ReadTrimmed(Path.Combine(dir, "scope")), "Device", StringComparison.OrdinalIgnoreCase))
                    continue;

                found = true;
                bool onBattery = false;
                BatteryStatus status;
                if (ReadTrimmed(Path.Combine(dir, "present")) == "0")
                {
                    status = BatteryStatus.Full;
                }
                else
                {
                    var text = ReadTrimmed(Path.Combine(dir, "status"));
                    onBattery = string.Equals(text, "Discharging", StringComparison.OrdinalIgnoreCase);
                    if (onBattery) status = BatteryStatus.Discharging;
                    else if (string.Equals(text, "Charging", StringComparison.OrdinalIgnoreCase)) status = BatteryStatus.Charging;
                    else if (string.Equals(text, "Full", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "Not charging", StringComparison.OrdinalIgnoreCase))
                        status = BatteryStatus.Full;
                    else status = BatteryStatus.Unknown;
                }
                long percent = TryReadLong(Path.Combine(dir, "capacity"), out long capacity) ? Math.Min(capacity, 100L) : -1;
                long seconds = -1;
                if (TryReadLong(Path.Combine(dir, "time_to_empty_now"), out long left))
                {
                    if (left > 0) seconds = left;
                }
                else if (onBattery && TryReadLong(Path.Combine(dir, "energy_now"), out long energy) &&
                         TryReadLong(Path.Combine(dir, "power_now"), out long power) && energy >= 0 && power > 0)
                {
                    seconds = 3600L * energy / power;
                }

                bool choose = seconds < 0 && chosenSeconds < 0
                    ? (percent < 0 && chosenPercent < 0) || percent > chosenPercent
                    : seconds > chosenSeconds;
                if (!choose) continue;
                chosenSeconds = seconds;
                chosenPercent = percent;
                chosenStatus = status;
            }
            return (chosenPercent >= 0 ? chosenPercent / 100f : -1f, chosenStatus);
        }

        static string ReadTrimmed(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
            catch (Exception) { return null; }
        }

        static bool TryReadLong(string path, out long value)
        {
            var text = ReadTrimmed(path);
            return long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        /// <summary>As the Editor words it: <c>Mac OS X 26.6.2</c> (NSProcessInfo on macOS,
        /// tests/projects/macsysinfo), <c>Linux 7.0 Ubuntu 26.04 64bit</c> (measured:
        /// tests/projects/appfacts).</summary>
        public static string operatingSystem =>
            ProjectInfo.IsAndroidPlayer && !string.IsNullOrEmpty(Unbound.Runtime.MachineIdentity.AndroidOperatingSystem)
                ? Unbound.Runtime.MachineIdentity.AndroidOperatingSystem
                : Compat.MacSystemInfoMeasured
                    ? (Unbound.Runtime.MachineIdentity.MacHost?.OperatingSystem ?? $"Mac OS X {Environment.OSVersion.Version.ToString(3)}")
                    : OperatingSystem.IsMacOS()
                        ? $"Mac OS X {Environment.OSVersion.Version.ToString(3)}"
                        : OperatingSystem.IsWindows()
                            ? WindowsOperatingSystem()
                            : Unbound.Runtime.MachineIdentity.LinuxOperatingSystem();

        static string WindowsOperatingSystem()
        {
            var v = Environment.OSVersion.Version;
            string product = v.Major >= 10 && v.Build >= 22000 ? "Windows 11" : $"Windows {v.Major}";
            string bits = Environment.Is64BitOperatingSystem ? "64bit" : "32bit";
            return $"{product}  ({v.Major}.{v.Minor}.{v.Build}) {bits}";
        }
        public static OperatingSystemFamily operatingSystemFamily =>
            OperatingSystem.IsMacOS() ? OperatingSystemFamily.MacOSX :
            OperatingSystem.IsWindows() ? OperatingSystemFamily.Windows : OperatingSystemFamily.Linux;
        public static string processorType => Compat.MacSystemInfoMeasured
            ? (Unbound.Runtime.MachineIdentity.MacHost?.ProcessorType ?? "<unknown>")
            : s_Processor.Value;
        public static string processorModel => processorType;
        /// <summary>/proc/cpuinfo's vendor_id (<c>AuthenticAMD</c>, <c>GenuineIntel</c>); on macOS
        /// classified from the CPU brand string (<c>Apple</c>, <c>Intel</c>, or <c>&lt;unknown&gt;</c>;
        /// tests/projects/macsysinfo).</summary>
        public static string processorManufacturer
        {
            get
            {
                if (Compat.MacSystemInfoMeasured)
                    return Unbound.Runtime.MachineIdentity.MacHost?.ProcessorManufacturer ?? "<unknown>";
                var vendor = OperatingSystem.IsLinux() ? Unbound.Runtime.MachineIdentity.CpuField("vendor_id")
                    : OperatingSystem.IsMacOS() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "Apple"
                    : null;
                if (vendor == null) Unbound.Runtime.Stubs.Ignored("SystemInfo.processorManufacturer", "is not read on this OS: it answers \"\"");
                return vendor ?? "";
            }
        }

        /// <summary>The first processor's clock when first asked, in whole MHz (/proc/cpuinfo's
        /// "cpu MHz", which follows frequency scaling). On macOS (tests/projects/macsysinfo),
        /// <c>hw.tbfrequency / 10000</c> (2400 on Apple silicon, 0 when unavailable).</summary>
        public static int processorFrequency
        {
            get
            {
                if (Compat.MacSystemInfoMeasured)
                    return Unbound.Runtime.MachineIdentity.MacHost?.ProcessorFrequency ?? 0;
                if (s_AppleSiliconFrequency.Value is int apple) return apple;
                var mhz = OperatingSystem.IsLinux() ? Unbound.Runtime.MachineIdentity.CpuField("cpu MHz") : null;
                if (mhz != null && double.TryParse(mhz, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value))
                    return (int)value;
                Unbound.Runtime.Stubs.Ignored("SystemInfo.processorFrequency", "is not read on this machine: it answers 0");
                return 0;
            }
        }
        /// <summary>Apple silicon's fallback answer on unmeasured releases; null elsewhere.</summary>
        static readonly Lazy<int?> s_AppleSiliconFrequency = new Lazy<int?>(() =>
            OperatingSystem.IsMacOS() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
                && Unbound.Runtime.MachineIdentity.MacSysctlInteger("hw.tbfrequency") is long timebase and > 0
                && Unbound.Runtime.MachineIdentity.MacSysctlInteger("kern.clockrate") is long hz and > 0
                ? (int)(timebase * hz / 1_000_000) : null);
        public static int processorCount
        {
            get
            {
                MainThreadCheck.Check("GetProcessorCount");
                if (Compat.MacSystemInfoMeasured && Unbound.Runtime.MachineIdentity.MacHost is { ProcessorCount: > 0 } mac)
                    return mac.ProcessorCount;
                return Unbound.Runtime.Jobs.JobSystem.ProcessorCount;
            }
        }
        public static int systemMemorySize
        {
            get
            {
                MainThreadCheck.Check("GetPhysicalMemoryMB");
                if (Compat.MacSystemInfoMeasured && Unbound.Runtime.MachineIdentity.MacHost is { SystemMemoryMb: > 0 } mac)
                    return mac.SystemMemoryMb;
                return s_MemoryMb.Value;
            }
        }
        public static string deviceUniqueIdentifier => Compat.MacSystemInfoMeasured
            ? (Unbound.Runtime.MachineIdentity.MacHost?.DeviceUniqueIdentifier ?? "")
            : s_DeviceId.Value;
        public static string deviceName => Compat.MacSystemInfoMeasured
            ? (Unbound.Runtime.MachineIdentity.MacHost?.DeviceName ?? Environment.MachineName)
            : Environment.MachineName;
        /// <summary>"PC" on Linux (measured: tests/projects/appfacts); on macOS the hardware model
        /// (hw.model, <c>Mac14,9</c>, tests/projects/macsysinfo).</summary>
        public static string deviceModel
        {
            get
            {
                MainThreadCheck.Check("GetDeviceModel");
                if (ProjectInfo.IsAndroidPlayer && !string.IsNullOrEmpty(Unbound.Runtime.MachineIdentity.AndroidDeviceModel))
                    return Unbound.Runtime.MachineIdentity.AndroidDeviceModel;
                return Compat.MacSystemInfoMeasured
                    ? (Unbound.Runtime.MachineIdentity.MacHost?.DeviceModel ?? "")
                    : s_DeviceModel.Value;
            }
        }
        static readonly Lazy<string> s_DeviceModel = new Lazy<string>(() =>
            OperatingSystem.IsMacOS() ? Unbound.Runtime.MachineIdentity.MacSysctlString("hw.model") ?? "PC" : "PC");
        public static DeviceType deviceType =>
            (ProjectInfo.IsAndroidPlayer || ProjectInfo.IsIosPlayer || OperatingSystem.IsIOS())
                ? DeviceType.Handheld
                : DeviceType.Desktop;
        [Unbound.EditorFaithful("measured: tests/projects/platform")]
        public static bool supportsAccelerometer => false;
        [Unbound.EditorFaithful("measured: tests/projects/platform")]
        public static bool supportsGyroscope => false;
        [Unbound.EditorFaithful("measured: tests/projects/platform")]
        public static bool supportsLocationService => false;
        [Unbound.EditorFaithful("measured: tests/projects/platform")]
        public static bool supportsVibration => false;
        [Unbound.EditorFaithful("the Editor plays audio")]
        public static bool supportsAudio => true;
        // The GPU as the Editor's device names it (Unbound.Runtime.MachineIdentity).
        public static int graphicsMemorySize => Gpu?.MemoryMb ?? 0;
        public static string graphicsDeviceName => Gpu?.Name ?? "Unbound wgpu";
        public static string graphicsDeviceVendor => Gpu?.Vendor ?? "Unbound";
        public static int graphicsDeviceID => Gpu?.DeviceId ?? 0;
        public static int graphicsDeviceVendorID => Gpu?.VendorId ?? 0;
        public static GraphicsDeviceType graphicsDeviceType { get { MainThreadCheck.Check("GetGraphicsDeviceType"); return Device.Type; } }
        [Unbound.EditorFaithful("measured on both devices: tests/projects/urp CapsProbe")]
        public static bool graphicsUVStartsAtTop => Device.UVStartsAtTop;
        public static string graphicsDeviceVersion => Gpu?.Version ?? (Device.Type == GraphicsDeviceType.Vulkan ? "Vulkan 1.1.0 (Unbound)" : "OpenGL 4.5.0 (Unbound)");
        [Unbound.EditorFaithful("the Editor's OpenGLCore 4.5 device is shader level 5.0")]
        public static int graphicsShaderLevel => 50;
        [Unbound.EditorFaithful("true with the MultiThreaded mode alone (Unity 6000.0.71f1: tests/projects/nativegfx opengl-mt.jsonl, vulkan-mt.jsonl device.multithreaded)")]
        public static bool graphicsMultiThreaded => Unbound.Runtime.GraphicsDeviceProfile.CurrentThreadingMode == RenderingThreadingMode.MultiThreaded;
        [Unbound.EditorFaithful("measured on the three devices (Metal: true, the GPU's own; tests/projects/urp device-metal.jsonl)")]
        public static bool hasHiddenSurfaceRemovalOnGPU => Device.HiddenSurfaceRemovalOnGPU;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool hasDynamicUniformArrayIndexingInFragmentShaders => true;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool supportsShadows => true;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool supportsRawShadowDepthSampling => true;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer draws camera and object motion vectors (tests/projects/builtinrp)")]
        public static bool supportsMotionVectors => true;
        [global::System.@ObsoleteAttribute("supportsRenderTextures always returns true, no need to call it")] [Unbound.EditorFaithful("measured: tests/projects/stubdefaults; render textures are supported")]
        public static bool supportsRenderTextures => true;
        [global::System.@ObsoleteAttribute("supportsRenderToCubemap always returns true, no need to call it")] [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool supportsRenderToCubemap => true;
        [global::System.@ObsoleteAttribute("supportsImageEffects always returns true, no need to call it")] [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool supportsImageEffects => true;
        [global::System.@ObsoleteAttribute("supportsStencil always returns true, no need to call it")] [Unbound.EditorFaithful("measured: tests/projects/stubdefaults; stencil buffers are supported")]
        public static int supportsStencil => 1;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool supports3DTextures => true;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool supports2DArrayTextures => true;
        [Unbound.EditorFaithful("measured on the OpenGL Core device: tests/projects/renderapi volume.supported")]
        public static bool supports3DRenderTextures => true;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool supportsCubemapArrayTextures => true;
        public static CopyTextureSupport copyTextureSupport => CopyTextureSupport.Basic | CopyTextureSupport.Copy3D | CopyTextureSupport.DifferentTypes | CopyTextureSupport.TextureToRT | CopyTextureSupport.RTToTexture;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static bool supportsComputeShaders => true;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool supportsInstancing => true;
        [Unbound.EditorFaithful("The renderer exposes no ray tracing device, matching the measured OpenGL Core device.")]
        public static bool supportsRayTracing => false;
        [Unbound.EditorFaithful("The renderer exposes no ray tracing device, matching the measured OpenGL Core device.")]
        public static bool supportsRayTracingShaders => false;
        [Unbound.EditorFaithful("The renderer exposes no ray tracing device, matching the measured OpenGL Core device.")]
        public static bool supportsInlineRayTracing => false;
        [Unbound.EditorFaithful("No XR device or foveated rendering is exposed, matching cmdbuffers device.* (the Vulkan Editor answers FoveationImage, which Unbound's renderer does not do)")]
        public static UnityEngine.Rendering.FoveatedRenderingCaps foveatedRenderingCaps => UnityEngine.Rendering.FoveatedRenderingCaps.None;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool supportsHardwareQuadTopology => false;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool supports32bitsIndexBuffer => true;
        /// <summary>Every device the Editor runs here answers true (OpenGL Core and Vulkan:
        /// tests/projects/graphicsgaps context.*; Metal: tests/projects/urp device-metal);
        /// <see cref="SparseTexture"/> keeps its tiles in an ordinary texture.</summary>
        [Unbound.EditorFaithful("the Editor's OpenGLCore, Vulkan and Metal devices answer true (tests/projects/graphicsgaps, urp device-metal); SparseTexture is implemented")]
        public static bool supportsSparseTextures => true;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers 8, and adapters with smaller per-sample color attachment budgets report their effective MRT count")]
        public static int supportedRenderTargetCount
        {
            get
            {
                uint caps = Unbound.Runtime.Native.GpuShaderCaps();
                if ((caps & 0x80000000u) != 0)
                {
                    int mrt = (int)((caps >> 16) & 0xFu);
                    if (mrt > 0) return mrt;
                }
                return 8;
            }
        }
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static bool supportsSeparatedRenderTargetsBlend => true;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers this, and the renderer does it")]
        public static int supportsMultisampledTextures
        {
            get
            {
                uint caps = Unbound.Runtime.Native.GpuShaderCaps();
                if ((caps & 0x80000000u) != 0)
                {
                    int mask = (int)((caps >> 20) & 0xFu);
                    if (mask != 0 && (mask & ~1) == 0) return 0;
                }
                return 1;
            }
        }
        /// <summary>The Editor's device's answer (1 on OpenGL Core and Vulkan, tests/projects/graphicsgaps
        /// context.*; 0 on Metal). The renderer samples MirrorOnce with the device's
        /// mirror-clamp-to-edge addressing (tests/projects/samplerstates), and warns once where the
        /// device offers none.</summary>
        [Unbound.EditorFaithful("the Editor's device answers this (tests/projects/graphicsgaps, urp device-metal), and the renderer samples MirrorOnce natively")]
        public static int supportsTextureWrapMirrorOnce => Device.TextureWrapMirrorOnce;
        [Unbound.EditorFaithful("measured on both devices: tests/projects/urp CapsProbe")]
        public static bool usesReversedZBuffer => Device.ReversedZ;
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp device-*.jsonl")]
        public static int maxTextureSize => Device.MaxTextureSize;
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp device-*.jsonl")]
        public static int maxCubemapSize => Device.MaxTextureSize;
        internal static int maxRenderTextureSize => 16384;
        public static NPOTSupport npotSupport => NPOTSupport.Full;
        [Unbound.EditorFaithful("readbacks complete (see AsyncReadbacks), as on the Editor's OpenGLCore device")]
        public static bool supportsAsyncGPUReadback => true;
        [Unbound.EditorFaithful("measured on both devices: tests/projects/urp CapsProbe")]
        public static bool usesLoadStoreActions => Device.UsesLoadStoreActions;

        /// <summary>From the Editor's format table (sampling the format's linear GraphicsFormat), as
        /// <see cref="IsFormatSupported(GraphicsFormat, GraphicsFormatUsage)"/> answers; crunched
        /// formats as their base format.</summary>
        public static bool SupportsTextureFormat(TextureFormat format)
        {
            format = format switch
            {
                TextureFormat.DXT1Crunched => TextureFormat.DXT1,
                TextureFormat.DXT5Crunched => TextureFormat.DXT5,
                TextureFormat.ETC_RGB4Crunched => TextureFormat.ETC_RGB4,
                TextureFormat.ETC2_RGBA8Crunched => TextureFormat.ETC2_RGBA8,
                _ => format,
            };
            // Uncompressed integer and normalized formats count as supported where the device
            // samples them after a CPU conversion; float and compressed formats need the device's
            // own (the Unity 6000.0.71f1 Editor answers true for ARGB4444, EAC and the signed
            // 8- and 16-bit formats, false for ASTC, PVRTC and YUY2: tests/projects/texturecompression
            // sys.tf.*).
            var graphics = GraphicsFormatUtility.GetGraphicsFormat(format, false);
            if (graphics != GraphicsFormat.None && graphics != GraphicsFormat.YUV2
                && !GraphicsFormatUtility.IsIEEE754Format(graphics)
                && !GraphicsFormatUtility.IsCompressedFormat(graphics))
                return true;
            return IsFormatSupported(graphics, GraphicsFormatUsage.Sample);
        }
        /// <summary>Queries the active graphics device format table for render support, allowing
        /// compatible format fallbacks for non-float, non-compressed formats (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/urp CapsProbe).</summary>
        public static bool SupportsRenderTextureFormat(RenderTextureFormat format)
        {
            if (format == RenderTextureFormat.Depth || format == RenderTextureFormat.Shadowmap)
                return true;
            var graphics = GraphicsFormatUtility.GetGraphicsFormat(format, false);
            if (graphics == GraphicsFormat.None)
                return false;
            if (IsFormatSupported(graphics, GraphicsFormatUsage.Render))
                return true;
            if (!GraphicsFormatUtility.IsIEEE754Format(graphics)
                && !GraphicsFormatUtility.IsCompressedFormat(graphics))
                return GetCompatibleFormat(graphics, GraphicsFormatUsage.Render) != GraphicsFormat.None;
            return false;
        }
        /// <summary>From the Editor's format table: blending on the format's linear GraphicsFormat
        /// (integer and depth formats do not blend).</summary>
        public static bool SupportsBlendingOnRenderTextureFormat(RenderTextureFormat format) =>
            IsFormatSupported(GraphicsFormatUtility.GetGraphicsFormat(format, false), GraphicsFormatUsage.Blend);

        /// <summary>The device's formats (Unbound.Runtime.GraphicsDeviceProfile.RandomWriteFormats).</summary>
        public static bool SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat format) =>
            Array.IndexOf(Device.RandomWriteFormats, format) >= 0;

        // ------------------------------------------------------------ graphics formats (the Editor's table)

        public static bool IsFormatSupported(GraphicsFormat format, GraphicsFormatUsage usage)
        {
            int i = (int)format;
            var usages = Device.Caps.Usages;
            if (i <= 0 || i >= usages.Length) return false;
            long supported = usages[i];
            if (Compat.DeviceTextureReadback && format == GraphicsFormatUtility.Texture2DAlpha8)
            {
                // Unnamed Alpha8 (54) capabilities measured on Unity 6000.0.71f1
                // (tests/projects/alpha8storage meta.support.*, tests/projects/nativegfx).
                if (Device.Alpha8Readback == Alpha8ReadbackMode.Unsupported)
                    supported |= (long)(GraphicsFormatUsage.Sample | GraphicsFormatUsage.Linear
                        | GraphicsFormatUsage.GetPixels | GraphicsFormatUsage.SetPixels | GraphicsFormatUsage.SetPixels32);
                else if (Device.Alpha8Readback is Alpha8ReadbackMode.Red or Alpha8ReadbackMode.Alpha)
                    supported |= (long)(GraphicsFormatUsage.Sample | GraphicsFormatUsage.Linear
                        | GraphicsFormatUsage.Render | GraphicsFormatUsage.Blend
                        | GraphicsFormatUsage.GetPixels | GraphicsFormatUsage.SetPixels | GraphicsFormatUsage.SetPixels32
                        | GraphicsFormatUsage.ReadPixels | GraphicsFormatUsage.LoadStore);
            }
            return (supported & (long)usage) == (long)usage;
        }

        [global::System.@ObsoleteAttribute("Use overload with a GraphicsFormatUsage parameter instead", false)]
        public static bool IsFormatSupported(GraphicsFormat format, FormatUsage usage) => IsFormatSupported(format, (GraphicsFormatUsage)(1 << (int)usage));

        public static GraphicsFormat GetCompatibleFormat(GraphicsFormat format, GraphicsFormatUsage usage)
        {
            if (IsFormatSupported(format, usage)) return format;
            int i = (int)format;
            var caps = Device.Caps;
            int[] table = usage switch
            {
                GraphicsFormatUsage.Render => caps.CompatibleRender,
                GraphicsFormatUsage.Blend => caps.CompatibleBlend,
                GraphicsFormatUsage.LoadStore => caps.CompatibleLoadStore,
                _ => caps.CompatibleSample,
            };
            return i > 0 && i < table.Length ? (GraphicsFormat)table[i] : GraphicsFormat.None;
        }

        [global::System.@ObsoleteAttribute("Use overload with a GraphicsFormatUsage parameter instead", false)]
        public static GraphicsFormat GetCompatibleFormat(GraphicsFormat format, FormatUsage usage) => GetCompatibleFormat(format, (GraphicsFormatUsage)(1 << (int)usage));

        public static GraphicsFormat GetGraphicsFormat(DefaultFormat format) => format switch
        {
            DefaultFormat.LDR => Device.Ldr(QualitySettings.activeColorSpace == ColorSpace.Linear),
            DefaultFormat.HDR => GraphicsFormat.R16G16B16A16_SFloat,
            DefaultFormat.DepthStencil => Device.DefaultDepthStencil,
            DefaultFormat.Shadow => GraphicsFormat.D16_UNorm,
            DefaultFormat.Video => GraphicsFormat.YUV2,
            _ => GraphicsFormat.None,
        };

        // Measured on the reference device in cameramsaa: non-power-of-two requests round
        // down, independently of whether a camera chooses quality or target samples.
        // The device's most samples bound it (8; Metal 4: tests/projects/urp CapsProbe).
        public static int GetRenderTextureSupportedMSAASampleCount(RenderTextureDescriptor desc)
        {
            int target = Math.Min(Device.MaxMsaaSamples, desc.msaaSamples >= 8 ? 8 : desc.msaaSamples >= 4 ? 4 : desc.msaaSamples >= 2 ? 2 : 1);
            uint caps = Unbound.Runtime.Native.GpuShaderCaps();
            if ((caps & 0x80000000u) != 0)
            {
                int mask = (int)((caps >> 20) & 0xFu);
                if (mask != 0)
                {
                    while (target > 1 && (mask & target) == 0)
                        target >>= 1;
                }
            }
            return target;
        }

        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static bool supportsMultisampleResolveDepth => true;
        [Unbound.EditorFaithful("measured on both devices: tests/projects/urp CapsProbe")]
        public static bool supportsMultisampleResolveStencil => Device.SupportsMultisampleResolveStencil;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static bool supportsStoreAndResolveAction => true;
        [Unbound.EditorFaithful("measured on both devices: tests/projects/urp CapsProbe")]
        public static bool supportsMultisampleAutoResolve => Device.SupportsMultisampleAutoResolve;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static bool supportsMultisampledBackBuffer => false;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static HDRDisplaySupportFlags hdrDisplaySupportFlags => HDRDisplaySupportFlags.None;
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp CapsProbe")]
        public static bool supportsDepthFetchInRenderPass => Device.DepthFetchInRenderPass;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static bool supportsSetConstantBuffer => true;
        [Unbound.EditorFaithful("measured on both devices: tests/projects/urp CapsProbe")]
        public static int constantBufferOffsetAlignment => Device.ConstantBufferOffsetAlignment;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static int maxConstantBufferSize => 65536;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static int supportedRandomWriteTargetCount => 8;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static bool supportsAsyncCompute => false;
        [Unbound.EditorFaithful("measured on both devices: tests/projects/urp CapsProbe; with -force-gfx-mt: tests/projects/nativegfx opengl-mt.jsonl, vulkan-mt.jsonl device.threading")]
        public static RenderingThreadingMode renderingThreadingMode => Unbound.Runtime.GraphicsDeviceProfile.CurrentThreadingMode;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static bool hasMipMaxLevel => true;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static bool supportsAnisotropicFilter => true;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static int maxAnisotropyLevel => 16;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static int computeSubGroupSize => 32;
        [Unbound.EditorFaithful("measured on the OpenGL Core device: tests/projects/renderapi volumeCompute.limits and wideGroup; the GPU backend requests adapter limits")]
        public static int maxComputeWorkGroupSize => 1024;
        [Unbound.EditorFaithful("measured: tests/projects/renderapi volumeCompute.limits")]
        public static int maxComputeWorkGroupSizeX => 1024;
        [Unbound.EditorFaithful("measured: tests/projects/renderapi volumeCompute.limits")]
        public static int maxComputeWorkGroupSizeY => 1024;
        [Unbound.EditorFaithful("the Editor's OpenGLCore device answers 64, its Metal device 1024 (tests/projects/urp device-metal.jsonl), and the renderer does it")]
        public static int maxComputeWorkGroupSizeZ => Device.MaxComputeWorkGroupSizeZ;
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp CapsProbe (Metal: 2048); the GPU backend requests the adapter's limits")]
        public static int maxTexture3DSize => Device.MaxTexture3DSize;
        [Unbound.EditorFaithful("measured: tests/projects/renderapi volumeCompute.limits; the GPU backend requests adapter limits")]
        public static int maxTextureArraySlices => 2048;
        static bool QueryGpuShaderCap(uint bit, bool fallback)
        {
            uint caps = Unbound.Runtime.Native.GpuShaderCaps();
            return (caps & 0x80000000u) != 0 ? (caps & bit) != 0 : fallback;
        }

        [Unbound.EditorFaithful("measured on OpenGL Core, Vulkan and Metal: tests/projects/geomtess, tests/projects/urp device-*.jsonl")]
        public static bool supportsGeometryShaders => Device.SupportsGeometryShaders && QueryGpuShaderCap(1u << 0, true);
        public static bool supportsTessellationShaders
        {
            get
            {
                if (!Device.SupportsTessellationShaders)
                {
                    Unbound.Runtime.Stubs.Ignored("SystemInfo.supportsTessellationShaders", "answers false on Metal, what Unbound's renderer does (the macOS Editor answers true): games take their fallback path");
                    return false;
                }
                return QueryGpuShaderCap(1u << 1, true);
            }
        }
        [Unbound.EditorFaithful("measured on OpenGL Core, Vulkan and Metal: tests/projects/geomtess, tests/projects/urp device-*.jsonl")]
        public static bool supportsConservativeRaster => Device.SupportsConservativeRaster && QueryGpuShaderCap(1u << 2, true);
        /// <summary>False on OpenGL Core and Metal (matches tests/projects/urp device-opengl.jsonl,
        /// device-metal.jsonl, and tests/projects/graphicscore si.gpuRecorder); on Vulkan the Editor
        /// answers true while Unbound's renderer has no GPU recorder, so it warns and answers false.</summary>
        public static bool supportsGpuRecorder { get { if (Device.EditorGpuRecorder) Unbound.Runtime.Stubs.Ignored("SystemInfo.supportsGpuRecorder", "answers false, what Unbound's renderer does (the Vulkan Editor answers true): games take their fallback path"); return false; } }
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe (the Editor's OpenGLCore device)")]
        public static bool supportsMultiview => false;
        [Unbound.EditorFaithful("measured: tests/projects/urp CapsProbe; indirect draws run (Graphics.DrawMeshInstancedIndirect, DrawProceduralIndirect)")]
        public static bool supportsIndirectArgumentsBuffer => true;
        /// <summary>The Editor's answer on OpenGL Core, Vulkan and Metal (measured: cmdbuffers
        /// fence.supported, graphicsfences); async queue fences cannot be asked whether they
        /// passed while <see cref="supportsAsyncCompute"/> is false.</summary>
        [Unbound.EditorFaithful("measured: tests/projects/cmdbuffers fence.supported, tests/projects/graphicsfences")]
        public static bool supportsGraphicsFence => true;

        [Unbound.EditorFaithful("Unity 6000.0.71f1 obsolete property returning false")]
        [System.Obsolete("SystemInfo.supportsGPUFence has been deprecated, use SystemInfo.supportsGraphicsFence instead (UnityUpgradable) ->  supportsGraphicsFence", true)]
        public static bool supportsGPUFence => false;
        public static bool supportsRenderTargetArrayIndexFromVertexShader { get { Unbound.Runtime.Stubs.Ignored("SystemInfo.supportsRenderTargetArrayIndexFromVertexShader", "answers false, what Unbound's renderer does (the Editor answers true): games take their fallback path"); return false; } }
        public static bool supportsMultisampled2DArrayTextures { get { Unbound.Runtime.Stubs.Ignored("SystemInfo.supportsMultisampled2DArrayTextures", "answers false, what Unbound's renderer does (the Editor answers true): games take their fallback path"); return false; } }

        // Measured on each device (GraphicsDeviceProfile.Limits: tests/projects/urp CapsProbe
        // `device-opengl.jsonl`, `device-vulkan.jsonl`, `device-metal.jsonl`).
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp device-*.jsonl")]
        public static int maxComputeBufferInputsVertex => Measured(static l => l.ComputeBufferInputs, "UnityEngine.SystemInfo.maxComputeBufferInputsVertex");
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp device-*.jsonl")]
        public static int maxComputeBufferInputsFragment => Measured(static l => l.ComputeBufferInputs, "UnityEngine.SystemInfo.maxComputeBufferInputsFragment");
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp device-*.jsonl")]
        public static int maxComputeBufferInputsGeometry => Measured(static l => l.GeometryComputeBufferInputs, "UnityEngine.SystemInfo.maxComputeBufferInputsGeometry");
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp device-*.jsonl")]
        public static int maxComputeBufferInputsDomain => Measured(static l => l.ComputeBufferInputs, "UnityEngine.SystemInfo.maxComputeBufferInputsDomain");
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp device-*.jsonl")]
        public static int maxComputeBufferInputsHull => Measured(static l => l.ComputeBufferInputs, "UnityEngine.SystemInfo.maxComputeBufferInputsHull");
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp device-*.jsonl")]
        public static int maxComputeBufferInputsCompute => Measured(static l => l.ComputeStageBufferInputs, "UnityEngine.SystemInfo.maxComputeBufferInputsCompute");
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp device-*.jsonl, srpmembers tiled.max")]
        public static int maxTiledPixelStorageSize
        {
            get
            {
                if (Device.MaxTiledPixelStorage is int size) return size;
                Unbound.Runtime.Stubs.NotImplemented("UnityEngine.SystemInfo.maxTiledPixelStorageSize");
                return 0;
            }
        }

        /// <summary>A render target's bytes per pixel of tile storage: the format's block size
        /// times the samples (OpenGL Core: tests/projects/srpmembers tiled.*, Vulkan:
        /// tests/projects/corecaps tiled.*, Metal 6000.0: tests/projects/srpmembers metal.jsonl and
        /// tests/projects/metalsparse tiled.*); a stub on unmeasured release families on Metal.</summary>
        public static int GetTiledRenderTargetStorageSize(GraphicsFormat format, int sampleCount)
        {
            if (Device.IsTiledStorageMeasured) return (int)GraphicsFormatUtility.GetBlockSize(format) * sampleCount;
            Unbound.Runtime.Stubs.NotImplemented("UnityEngine.SystemInfo.GetTiledRenderTargetStorageSize");
            return 0;
        }
        /// <summary>The device's Editor's answer: true on Metal and Vulkan (block-compressed volumes are
        /// kept and sampled, or decoded where the renderer's device lacks their blocks in 3D), false
        /// on OpenGL Core.</summary>
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/nativegfx metal.jsonl volume.compressed3d, urp device-opengl.jsonl, device-vulkan.jsonl")]
        public static bool supportsCompressed3DTextures
        {
            get
            {
                if (Device.Compressed3DTextures is bool supported) return supported;
                Unbound.Runtime.Stubs.NotImplemented("UnityEngine.SystemInfo.supportsCompressed3DTextures");
                return false;
            }
        }
        /// <summary>True on Metal and Vulkan, whose Editors answer true and scale buffers
        /// (ScalableBufferManager; tests/projects/nativegfx, tests/projects/corecaps); false on
        /// OpenGL Core, as its Editor answers.</summary>
        [Unbound.EditorFaithful("measured on Metal, Vulkan and OpenGL Core (tests/projects/nativegfx, corecaps, urp device-*.jsonl)")]
        public static bool supportsDynamicResolution
        {
            get
            {
                if (Device.EditorDynamicResolution) return true;
                if (Device.DynamicResolutionMeasured) return false;
                Unbound.Runtime.Stubs.NotImplemented("UnityEngine.SystemInfo.supportsDynamicResolution");
                return false;
            }
        }
        /// <summary>The device's Editor's answer (true on the three devices); textures load whole
        /// (streaming is not simulated).</summary>
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp device-*.jsonl")]
        public static bool supportsMipStreaming => Measured(static l => l.MipStreaming, "UnityEngine.SystemInfo.supportsMipStreaming");
        [Unbound.EditorFaithful("measured on the three devices: tests/projects/urp device-*.jsonl")]
        public static bool supportsParallelPSOCreation => Measured(static l => l.ParallelPSOCreation, "UnityEngine.SystemInfo.supportsParallelPSOCreation");

        /// <summary>maxGraphicsBufferSize where it is measured (Metal: device maxBufferLength;
        /// OpenGL Core and Vulkan: 2 GiB, tests/projects/corecaps bufferLimit.*), else 0, without a warning.</summary>
        internal static long MeasuredMaxGraphicsBufferSize =>
            Device.MaxGraphicsBufferBytes ?? (Device.Type == GraphicsDeviceType.Metal ? Gpu?.MaxBufferBytes ?? 0 : 0);

        /// <summary>The maximum graphics buffer size in bytes: on Metal the device's maxBufferLength
        /// (two captures on an Apple M2 Pro with 16 GB: 9534832640); on Linux OpenGL Core and Vulkan
        /// 2147483648 (2 GiB, tests/projects/corecaps bufferLimit.*).</summary>
        [Unbound.EditorFaithful("measured on Metal (maxBufferLength), OpenGL Core and Vulkan (2 GiB, tests/projects/corecaps bufferLimit.*)")]
        public static long maxGraphicsBufferSize
        {
            get
            {
                long size = MeasuredMaxGraphicsBufferSize;
                if (size > 0) return size;
                Unbound.Runtime.Stubs.NotImplemented("UnityEngine.SystemInfo.maxGraphicsBufferSize");
                return 0;
            }
        }

        /// <summary>A member's answer where the device's Editor was measured, else the stub's.</summary>
        static T Measured<T>(Func<GraphicsDeviceProfile.MeasuredLimits, T> answer, string member)
        {
            var limits = Device.Limits;
            if (limits != null) return answer(limits);
            Unbound.Runtime.Stubs.NotImplemented(member);
            return default;
        }
    }
}
