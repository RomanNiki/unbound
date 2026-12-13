using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using UnityEngine;
using UnityEngineInternal.Input;

namespace Unbound.Runtime
{
    /// <summary>
    /// What Unity's native input module does for the Input System package
    /// (<see cref="NativeInputSystem"/>), as the Linux Editor does it: it reports the window's
    /// keyboard and mouse as devices, turns each frame's window input into the events the native
    /// layer queues (keyboard and mouse state events, text events), keeps the event queue, answers
    /// device commands, and runs the input updates at their places in the player loop. Recorded
    /// against the Editor in tests/projects/input.
    /// </summary>
    internal static unsafe class NativeInput
    {
        // Device ids the native layer gives its built-in devices (managed allocations follow).
        internal const int MouseId = 1;
        internal const int KeyboardId = 2;
        internal const int PenId = 3;
        // The descriptions it reports (the "Gtk" interface for Mouse/Keyboard as measured on Linux;
        // the "OSX" interface for Pen as measured on macOS 6000.0.71f1).
        const string MouseDescription = "{\"interface\":\"Gtk\",\"type\":\"Mouse\",\"product\":\"\",\"manufacturer\":\"\",\"serial\":\"\",\"version\":\"\",\"capabilities\":\"\"}";
        const string KeyboardDescription = "{\"interface\":\"Gtk\",\"type\":\"Keyboard\",\"product\":\"\",\"manufacturer\":\"\",\"serial\":\"\",\"version\":\"\",\"capabilities\":\"\"}";
        const string PenDescription = "{\"interface\":\"OSX\",\"type\":\"Pen\",\"product\":\"\",\"manufacturer\":\"\",\"serial\":\"\",\"version\":\"\"}";
        const string KeyboardLayout = "English (US)";

        // Event types and state formats (FourCCs, as the package reads them).
        const int StateEventType = 0x53544154; // 'STAT'
        const int TextEventType = 0x54455854; // 'TEXT'
        const int ImeCompositionEventType = 0x494D4553; // 'IMES'
        const int ImeCharBufferSize = 64;
        const int ConfigurationEventType = 0x44434647; // 'DCFG'
        const int KeyboardFormat = 0x4B455953; // 'KEYS'
        const int MouseFormat = 0x4D4F5553; // 'MOUS'
        const int PenFormat = 0x50454E20; // 'PEN '
        const int GamepadFormat = 0x47504144; // 'GPAD'
        const int LinuxJoystickFormat = 0x4C4A4F59; // 'LJOY'
        const int DeviceRemoveEventType = 0x4452454D; // 'DREM'
        const int EventHeaderSize = 20;
        // The native keyboard state is 160 bits (the package's Key enum fits in its first 127);
        // the mouse state 32 bytes: position, delta, scroll, buttons, display index, click count.
        const int KeyboardStateSize = 20;
        const int MouseStateSize = 32;
        // The pen state (PenState): position, delta, tilt, pressure, twist, buttons, display index.
        const int PenStateSize = 36;
        // The gamepad state: buttons (32 bits), the sticks, the triggers.
        const int GamepadStateSize = 28;

        // Device command results.
        const long GenericFailure = -1;
        const long GenericSuccess = 1;
        const int KeyboardLayoutCommand = 0x4B424C54; // 'KBLT'
        const int KeyNameCommand = 0x4B594346; // 'KYCF'
        // Keyboard.SetIMEEnabled: a single byte payload.
        const int EnableImeCompositionCommand = 0x494D454D; // 'IMEM'
        // Keyboard.SetIMECursorPosition: a Vector2 payload.
        const int SetImeCursorPositionCommand = 0x494D4550; // 'IMEP'
        // Mouse.WarpCursorPosition: a Vector2 payload, the position in player window space.
        const int WarpMousePositionCommand = 0x57504D53; // 'WPMS'
        // RequestResetCommand: resets the macOS Pen device state and queues a zeroed state event.
        const int RequestResetCommand = 0x52534554; // 'RSET'
        // Gamepad dual-motor rumble: two floats (lowFrequency, highFrequency).
        const int DualMotorRumbleCommand = 0x524D424C; // 'RMBL'

        /// <summary>Whether the project lets the Input System's native backends run
        /// (Player Settings' active input handling is the Input System package or both).</summary>
        internal static bool Enabled = false;

        static int FirstDynamicDeviceId => Compat.MacPenMeasured ? PenId + 1 : KeyboardId + 1;
        static int s_NextDeviceId;
        static bool s_DevicesReported;
        static bool s_KeyboardConfigurationRead;
        static string s_KeyboardLayout;
        static readonly string[] s_HostKeyNames = new string[127];
        static readonly object s_Lock = new object();
        // Events queued since the last update (any thread), then the buffer an update hands out:
        // the events the last update left in it first, then the newly queued ones.
        static byte* s_Pending;
        static int s_PendingSize, s_PendingCapacity, s_PendingCount;
        static byte* s_Buffer;
        static int s_BufferSize, s_BufferCapacity, s_BufferCount;
        static int s_NextEventId = 1;
        static bool s_InUpdate;

        // The window's devices as the native layer last reported them.
        static readonly byte[] s_Keys = new byte[KeyboardStateSize];
        static Vector2 s_MousePosition;
        static ushort s_MouseButtons;
        static bool s_HaveWindowMouse;
        static Vector2 s_WindowMouse;
        internal static Vector2 PreservedWindowMouse => (Enabled && s_HaveWindowMouse)
            ? s_WindowMouse
            : new Vector2(Input.s_MousePosition.x, Screen.height - Input.s_MousePosition.y);
        static int s_MouseFrames;
        // IME state last queued to the Input System keyboard device.
        static ulong s_ImeVersionSeen = ulong.MaxValue;
        static bool s_LastImeSelected;
        static string s_LastImeComposition = "";
        // macOS Pen state last queued to the Input System pen device.
        static Vector2 s_PenPosition;
        static Vector2 s_PenTilt;
        static float s_PenPressure;
        static float s_PenTwist;
        static ushort s_PenButtons;
        static ushort s_PenDisplayIndex;
        static bool s_PenIsEraser;

        sealed class Pad
        {
            internal int SdlId;
            internal int DeviceId;
            internal bool IsGamepad;
            internal bool Reported;
            internal uint Buttons;
            internal float[] Values = new float[6];
            internal byte[] JoystickState = Array.Empty<byte>();
            internal byte[] JoystickEventBuffer = Array.Empty<byte>();
        }

        // The SDL devices (mapped gamepads and, on Linux 6000.0, unmapped joysticks) by SDL instance id.
        static readonly System.Collections.Generic.Dictionary<int, Pad> s_Pads = new System.Collections.Generic.Dictionary<int, Pad>();
        static bool s_WarnedJoystick;

        internal static bool HasDiscoveryCallback { get; set; }
        internal static float PollingFrequency { get; set; } = 60f;
        internal static bool NormalizeScrollWheelDelta { get; set; } = true;

        /// <summary>A wheel notch is one unit of scroll on Linux, normalized or not (measured).</summary>
        internal static float ScrollWheelDeltaPerTick => 1f;

        /// <summary>The input clock: the frame's unscaled time. Unity's runs on the real time since
        /// startup, which its unscaled time follows from the second frame on; Unbound's unscaled time
        /// is the frame clock (exact with --fixed-fps), and the package times fixed-update input
        /// against <c>Time.fixedUnscaledTime</c>, so input runs on it too.</summary>
        internal static double CurrentTime => Time.unscaledTimeAsDouble;

        internal static double TimeOffsetToRealtimeSinceStartup => 0.0;

        internal static int AllocateDeviceId()
        {
            lock (s_Lock)
            {
                if (s_NextDeviceId == 0) s_NextDeviceId = FirstDynamicDeviceId;
                return s_NextDeviceId++;
            }
        }

        // ------------------------------------------------------------------ events

        internal static void QueueEvent(IntPtr inputEvent)
        {
            if (inputEvent == IntPtr.Zero) throw new ArgumentNullException(nameof(inputEvent));
            var header = (NativeInputEvent*)inputEvent;
            int size = header->sizeInBytes;
            if (size < EventHeaderSize) throw new ArgumentException($"Input event of {size} bytes is smaller than its header", nameof(inputEvent));
            lock (s_Lock)
            {
                int aligned = Align(size);
                Reserve(ref s_Pending, ref s_PendingCapacity, s_PendingSize + aligned);
                var target = s_Pending + s_PendingSize;
                Buffer.MemoryCopy((void*)inputEvent, target, aligned, size);
                ((NativeInputEvent*)target)->eventId = s_NextEventId++;
                s_PendingSize += aligned;
                s_PendingCount++;
            }
        }

        static int Align(int size) => (size + 3) & ~3;

        static void Reserve(ref byte* buffer, ref int capacity, int needed)
        {
            if (needed <= capacity) return;
            int grown = Math.Max(needed, Math.Max(4096, capacity * 2));
            buffer = buffer == null ? (byte*)Marshal.AllocHGlobal(grown) : (byte*)Marshal.ReAllocHGlobal((IntPtr)buffer, (IntPtr)grown);
            capacity = grown;
        }

        /// <summary>An input update: the package prepares (<c>onBeforeUpdate</c>), then processes the
        /// queued events (<c>onUpdate</c>), leaving those it does not consume for the next update.
        /// Devices not yet reported are reported first.</summary>
        internal static void Update(NativeInputUpdateType updateType)
        {
            // An update the package asks for while it processes one has nothing new to process.
            if (s_InUpdate) return;
            s_InUpdate = true;
            try
            {
                ReportDevices();
                ReportPads();
                NativeInputSystem.NotifyBeforeUpdate(updateType);
                lock (s_Lock)
                {
                    Reserve(ref s_Buffer, ref s_BufferCapacity, s_BufferSize + s_PendingSize);
                    if (s_PendingSize > 0) Buffer.MemoryCopy(s_Pending, s_Buffer + s_BufferSize, s_BufferCapacity - s_BufferSize, s_PendingSize);
                    s_BufferSize += s_PendingSize;
                    s_BufferCount += s_PendingCount;
                    s_PendingSize = s_PendingCount = 0;
                }
                var buffer = new NativeInputEventBuffer
                {
                    eventBuffer = s_Buffer,
                    eventCount = s_BufferCount,
                    sizeInBytes = s_BufferSize,
                    capacityInBytes = s_BufferCapacity,
                };
                NativeInputSystem.NotifyUpdate(updateType, (IntPtr)(&buffer));
                // What the package left (compacted to the front of the buffer, or in its own).
                if (buffer.eventCount > 0 && buffer.sizeInBytes > 0)
                {
                    if (buffer.eventBuffer != s_Buffer)
                    {
                        Reserve(ref s_Buffer, ref s_BufferCapacity, buffer.sizeInBytes);
                        Buffer.MemoryCopy(buffer.eventBuffer, s_Buffer, s_BufferCapacity, buffer.sizeInBytes);
                    }
                    s_BufferCount = buffer.eventCount;
                    s_BufferSize = buffer.sizeInBytes;
                }
                else
                {
                    s_BufferCount = s_BufferSize = 0;
                }
            }
            finally
            {
                s_InUpdate = false;
            }
        }

        /// <summary>An update the player loop runs: only when the package wants it.</summary>
        internal static void RunUpdate(NativeInputUpdateType updateType)
        {
            NativeInputSystem.ShouldRunUpdate(updateType, out bool run);
            if (run) Update(updateType);
        }

        internal static void DynamicUpdate() => RunUpdate(NativeInputUpdateType.Dynamic);
        internal static void FixedUpdate() => RunUpdate(NativeInputUpdateType.Fixed);
        internal static void BeforeRenderUpdate() => RunUpdate(NativeInputUpdateType.BeforeRender);
        /// <summary>The Editor's own input update, after each frame of Play mode.
        /// Player builds compile the Input System package without <c>UNITY_EDITOR</c>, where
        /// <see cref="NativeInputUpdateType.Editor"/> is not registered and throws.</summary>
        internal static void EditorUpdate()
        {
            if (!Application.isEditor) return;
            RunUpdate(NativeInputUpdateType.Editor);
        }

        static void ReportDevices()
        {
            if (s_DevicesReported || !Enabled || !HasDiscoveryCallback) return;
            s_DevicesReported = true;
            NativeInputSystem.NotifyDeviceDiscovered(MouseId, MouseDescription);
            NativeInputSystem.NotifyDeviceDiscovered(KeyboardId, KeyboardDescription);
            if (Compat.MacPenMeasured)
                NativeInputSystem.NotifyDeviceDiscovered(PenId, PenDescription);
        }

        // ------------------------------------------------------------------ device commands

        internal static long DeviceCommand(int deviceId, int code, IntPtr data, int sizeInBytes)
        {
            if (!Enabled) return GenericFailure;
            if (deviceId == PenId && Compat.MacPenMeasured) return PenCommand(code);
            if (data == IntPtr.Zero) return GenericFailure;
            if (deviceId == MouseId) return MouseCommand(code, (byte*)data, sizeInBytes);
            if (deviceId != KeyboardId) return GamepadCommand(deviceId, code, (byte*)data, sizeInBytes);
            // data points at the command's payload, after its 8-byte header.
            switch (code)
            {
                case KeyboardLayoutCommand:
                    EnsureKeyboardConfiguration();
                    return WriteString((byte*)data, sizeInBytes, s_KeyboardLayout ?? KeyboardLayout) ? GenericSuccess : GenericFailure;
                case KeyNameCommand:
                {
                    if (sizeInBytes < 4) return GenericFailure;
                    int key = *(int*)data;
                    if (!KeyNames.TryGet(key, out int scanCode, out string name)) return GenericFailure;
                    EnsureKeyboardConfiguration();
                    name = s_HostKeyNames[key] ?? name;
                    *(int*)data = scanCode;
                    return WriteString((byte*)data + 4, sizeInBytes - 4, name) ? GenericSuccess : GenericFailure;
                }
                case EnableImeCompositionCommand:
                {
                    if (!Compat.MacImeMeasured || !Input.ImeAvailable || sizeInBytes < 1) return GenericFailure;
                    Input.SetTextFieldInput(((byte*)data)[0] != 0);
                    return GenericSuccess;
                }
                case SetImeCursorPositionCommand:
                {
                    if (!Compat.MacImeMeasured || !Input.ImeAvailable || sizeInBytes < 8) return GenericFailure;
                    var pos = new Vector2(((float*)data)[0], ((float*)data)[1]);
                    Input.SetCompositionCursorPos(pos, warn: false);
                    return GenericSuccess;
                }
                default:
                    return GenericFailure;
            }
        }

        /// <summary>Forwards dual-motor rumble commands to a mapped gamepad; tests replace it.</summary>
        internal static Func<int, float, float, bool> RequestRumble = Gamepads.Rumble;

        static long GamepadCommand(int deviceId, int code, byte* data, int sizeInBytes)
        {
            if (code != DualMotorRumbleCommand || sizeInBytes < 8) return GenericFailure;
            foreach (var pad in s_Pads.Values)
            {
                if (pad.DeviceId != deviceId || !pad.IsGamepad || !pad.Reported) continue;
                if (!Compat.LinuxSdlGamepadRumbleMeasured)
                {
                    Stubs.Ignored("NativeInput.DualMotorRumble", "SDL gamepad dual-motor rumble is only measured on Linux 6000.0");
                    return GenericFailure;
                }
                float low = ((float*)data)[0];
                float high = ((float*)data)[1];
                return RequestRumble(pad.SdlId, low, high) ? GenericSuccess : GenericFailure;
            }
            return GenericFailure;
        }

        static void EnsureKeyboardConfiguration()
        {
            if (!s_KeyboardConfigurationRead) ReadKeyboardConfiguration();
        }

        static void ReadKeyboardConfiguration()
        {
            if (!Native.IsReady || !Compat.KeyboardConfigurationMeasured) return;
            s_KeyboardConfigurationRead = true;
            using var document = JsonDocument.Parse(Native.Call("keyboard-configuration", ""));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return;
            s_KeyboardLayout = document.RootElement.GetProperty("layout").GetString();
            Array.Clear(s_HostKeyNames);
            foreach (var entry in document.RootElement.GetProperty("names").EnumerateObject())
                if (int.TryParse(entry.Name, out int key) && (uint)key < s_HostKeyNames.Length)
                    s_HostKeyNames[key] = entry.Value.GetString();
        }

        /// <summary>The mouse answers only the warp command (Input System 1.19
        /// <c>Mouse.WarpCursorPosition</c>: the position in player window space, Unity's screen
        /// coordinates as <c>Mouse.position</c> reports them, from the bottom left). The window
        /// moves the system's cursor after the frame; the new position arrives on the next frame,
        /// so <c>Pointer.position</c> does not change at once, as the package documents. On macOS
        /// 6000.0 (<c>Compat.MacWarpCursorMeasured</c>, <c>tests/projects/inputplatform</c>
        /// <c>macos_warp.py</c>), the host confirms the post-warp baseline on the next frame so
        /// both backends exclude the warp jump while preserving subsequent physical motion;
        /// elsewhere, the move carries a delta like any other (unmeasured).</summary>
        static long MouseCommand(int code, byte* data, int sizeInBytes)
        {
            if (code != WarpMousePositionCommand || sizeInBytes < 8) return GenericFailure;
            var position = new Vector2(((float*)data)[0], ((float*)data)[1]);
            // No screen position is NaN or infinite (Unbound's choice: refused, unmeasured).
            if (!float.IsFinite(position.x) || !float.IsFinite(position.y)) return GenericFailure;
            return RequestWarp(position) ? GenericSuccess : GenericFailure;
        }

        /// <summary>The macOS Pen answers only <c>RequestResetCommand</c> (<c>'RSET'</c>),
        /// clearing its state and eraser flag and queuing a zeroed <c>'PEN '</c> state event
        /// (matches the Unity 6000.0.71f1 macOS Editor, <c>tests/projects/gamepad</c>
        /// <c>macos_pen.py</c>).</summary>
        static long PenCommand(int code)
        {
            if (code != RequestResetCommand) return GenericFailure;
            ResetPenState();
            QueuePenState(Vector2.zero, CurrentTime);
            return GenericSuccess;
        }

        /// <summary>Hands a warp to the window; tests replace it.</summary>
        internal static Func<Vector2, bool> RequestWarp = SendWarp;

        internal static string WarpPayload(Vector2 position)
        {
            position = Screen.RenderingToWindow(position);
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var macFlag = Compat.MacWarpCursorMeasured ? ",\"mac_measured\":true" : "";
            var linuxFlag = Compat.LinuxWarpCursorMeasured ? ",\"linux_measured\":true" : "";
            return "{\"warp\":[" + position.x.ToString("R", culture) + "," + position.y.ToString("R", culture) + "]" + macFlag + linuxFlag + "}";
        }

        /// <summary>The warp through the window's cursor control call (one-shot: the window
        /// applies it once, keeping the cursor's lock, visibility and image).</summary>
        static bool SendWarp(Vector2 position)
        {
            var json = WarpPayload(position);
            try
            {
                Native.Call("cursor", json);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError($"Unbound: Mouse.WarpCursorPosition({position.x}, {position.y}) was not applied: {e.Message}");
                return false;
            }
        }

        /// <summary>A string as the package reads it from a command: its length (16 bits), then
        /// UTF-16 characters.</summary>
        static bool WriteString(byte* buffer, int size, string text)
        {
            int length = text?.Length ?? 0;
            if (2 * length + 4 > size) return false;
            *(ushort*)buffer = (ushort)length;
            var chars = (char*)(buffer + 2);
            for (int i = 0; i < length; i++) chars[i] = text[i];
            return true;
        }

        // ------------------------------------------------------------------ the window's input

        /// <summary>Queues the events the native layer would have queued for the frame's window
        /// input: a mouse state event for a move, then per key change a keyboard state event (and
        /// a text event per character the press types; repeats type without changing the state)
        /// and per mouse button change a mouse state event, in the order they happened (measured,
        /// tests/projects/inputframes: a click within a frame is two events, a key typed between
        /// a press and a release lies between them), then the wheel.</summary>
        internal static void BeginFrame(FrameInput* input)
        {
            if (!Enabled) return;
            // The window's input arrived before the frame began.
            double time = CurrentTime;
            MouseMove(input, time);
            KeyAndButtonEvents(input, time);
            ImeEvents(input, time);
            MouseButtonsAndWheel(input, time);
            PenEvents(input, time);
            GamepadEvents(time);
        }

        /// <summary>Queues the host keyboard changes received during a paused Play mode frame
        /// (tests/projects/inputframes ConfigurationControl).</summary>
        internal static void QueuePausedKeyboardConfiguration(FrameInput* input)
        {
            if (!Enabled || !Compat.KeyboardConfigurationMeasured) return;
            double time = CurrentTime;
            bool keyboardRefreshed = false;
            for (int i = 0; i < input->KeyEventCount; i++)
                if (input->KeyEvents[i].IsKeyboardConfiguration)
                    QueueHostKeyboardConfiguration(time, ref keyboardRefreshed);
        }

        // ------------------------------------------------------------------ gamepads

        /// <summary>The pads SDL maps, as the Editor reports them: the "SDL" interface, the
        /// mapping's name as the product, udev's vendor name, the USB version in decimal, no
        /// serial nor capabilities.</summary>
        static string PadDescription(Gamepads.Device d) =>
            "{\"interface\":\"SDL\",\"type\":\"Gamepad\",\"product\":" + Json(d.Name) + ",\"manufacturer\":" + Json(d.Manufacturer) +
            ",\"serial\":\"\",\"version\":\"" + d.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"}";

        /// <summary>Unmapped SDL joysticks on Linux 6000.0, as the Editor reports them: the "Linux"
        /// interface, Joystick device class, and capabilities JSON listing buttons, axes, and hats
        /// for the package's SDL layout builder (LJOY state format).</summary>
        internal static string JoystickDescription(Gamepads.Device d)
        {
            var caps = new StringBuilder();
            caps.Append("{\"controls\":[");
            bool first = true;
            void Sep() { if (!first) caps.Append(','); first = false; }
            int numButtons = d.Buttons?.Length ?? 0;
            int numAxes = d.Axes?.Length ?? 0;
            int numHats = d.Hats?.Length ?? 0;
            for (int i = 0; i < numButtons; i++)
            {
                Sep();
                int hint = d.ButtonUsages != null && i < d.ButtonUsages.Length ? d.ButtonUsages[i] : 0;
                caps.Append("{\"offset\":").Append(i >> 3)
                    .Append(",\"featureSize\":1,\"featureType\":3,\"usageHint\":").Append(hint)
                    .Append(",\"bit\":").Append(i & 7).Append('}');
            }
            int offset = (((numButtons + 7) / 8) + 3) & ~3;
            for (int i = 0; i < numAxes; i++)
            {
                Sep();
                int hint = d.AxisUsages != null && i < d.AxisUsages.Length ? d.AxisUsages[i] : 0;
                caps.Append("{\"offset\":").Append(offset)
                    .Append(",\"featureSize\":4,\"featureType\":1,\"usageHint\":").Append(hint)
                    .Append(",\"min\":-32768,\"max\":32767}");
                offset += 4;
            }
            for (int h = 0; h < numHats; h++)
            {
                int xHint = h < 4 ? 12 + h : 0;
                int yHint = h < 4 ? 13 + h : 0;
                Sep();
                caps.Append("{\"offset\":").Append(offset)
                    .Append(",\"featureSize\":4,\"featureType\":4,\"usageHint\":").Append(xHint)
                    .Append(",\"min\":-1,\"max\":1}");
                offset += 4;
                Sep();
                caps.Append("{\"offset\":").Append(offset)
                    .Append(",\"featureSize\":4,\"featureType\":4,\"usageHint\":").Append(yHint)
                    .Append(",\"min\":-1,\"max\":1}");
                offset += 4;
            }
            caps.Append("]}");
            return "{\"interface\":\"Linux\",\"type\":\"Joystick\",\"product\":" + Json(d.Name) +
                ",\"manufacturer\":" + Json(d.Manufacturer) +
                ",\"serial\":\"\"" +
                ",\"version\":\"" + d.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                "\",\"capabilities\":" + Json(caps.ToString()) + "}";
        }

        internal static int LinuxJoystickStateSize(Gamepads.Device d)
        {
            int numButtons = d.Buttons?.Length ?? 0;
            int numAxes = d.Axes?.Length ?? 0;
            int numHats = d.Hats?.Length ?? 0;
            int buttonBytes = (((numButtons + 7) / 8) + 3) & ~3;
            return buttonBytes + numAxes * 4 + numHats * 8;
        }

        internal static void WriteLinuxJoystickState(Gamepads.Device d, Span<byte> state)
        {
            state.Clear();
            int numButtons = d.Buttons?.Length ?? 0;
            for (int i = 0; i < numButtons; i++)
                if (d.Buttons[i]) state[i >> 3] |= (byte)(1 << (i & 7));
            int offset = (((numButtons + 7) / 8) + 3) & ~3;
            int numAxes = d.Axes?.Length ?? 0;
            for (int i = 0; i < numAxes; i++)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(state.Slice(offset, 4), d.Axes[i]);
                offset += 4;
            }
            int numHats = d.Hats?.Length ?? 0;
            for (int h = 0; h < numHats; h++)
            {
                byte hat = d.Hats[h];
                // SDL_HAT_* flags: UP=1, RIGHT=2, DOWN=4, LEFT=8.
                int hx = ((hat & 2) != 0 ? 1 : 0) - ((hat & 8) != 0 ? 1 : 0);
                int hy = ((hat & 4) != 0 ? 1 : 0) - ((hat & 1) != 0 ? 1 : 0);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(state.Slice(offset, 4), hx);
                offset += 4;
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(state.Slice(offset, 4), hy);
                offset += 4;
            }
        }

        static string Json(string s) => System.Text.Json.JsonSerializer.Serialize(s ?? "");

        /// <summary>Pads found since the last update, reported to the package.</summary>
        static void ReportPads()
        {
            if (!Enabled || !HasDiscoveryCallback) return;
            foreach (var d in Gamepads.Attached)
            {
                if (!s_Pads.TryGetValue(d.Id, out var pad) || pad.Reported) continue;
                pad.Reported = true;
                NativeInputSystem.NotifyDeviceDiscovered(pad.DeviceId, pad.IsGamepad ? PadDescription(d) : JoystickDescription(d));
            }
        }

        /// <summary>A pad's arrival, removal and each change of its state.</summary>
        internal static void GamepadEvents(double time)
        {
            foreach (int id in Gamepads.Removed)
            {
                if (!s_Pads.Remove(id, out var pad)) continue;
                if (!pad.Reported) continue;
                byte* e = stackalloc byte[EventHeaderSize];
                Header(e, DeviceRemoveEventType, EventHeaderSize, pad.DeviceId, time);
                QueueEvent((IntPtr)e);
            }
            foreach (var d in Gamepads.Added)
            {
                if (d.IsGamepad)
                {
                    s_Pads[d.Id] = new Pad { SdlId = d.Id, DeviceId = AllocateDeviceId(), IsGamepad = true };
                }
                else if (Compat.LinuxSdlJoystickMeasured)
                {
                    int stateSize = LinuxJoystickStateSize(d);
                    s_Pads[d.Id] = new Pad
                    {
                        SdlId = d.Id,
                        DeviceId = AllocateDeviceId(),
                        IsGamepad = false,
                        JoystickState = new byte[stateSize],
                        JoystickEventBuffer = new byte[EventHeaderSize + 4 + stateSize],
                    };
                }
                else if (!s_WarnedJoystick)
                {
                    s_WarnedJoystick = true;
                    Debug.LogWarning($"Unbound: the joystick \"{d.Name}\" has no gamepad mapping in Unity's controller database: it is not reported to the Input System (the legacy Input Manager reads it)");
                }
            }
            foreach (var d in Gamepads.Attached)
            {
                if (!s_Pads.TryGetValue(d.Id, out var pad)) continue;
                if (pad.IsGamepad)
                {
                    uint buttons = PadButtons(d.PadButtons);
                    // SDL's sticks point down for positive y, the Input System's up.
                    var a = d.PadAxes;
                    Span<float> values = stackalloc float[6];
                    values[0] = a[0] / 32768f;
                    values[1] = -(a[1] / 32768f);
                    values[2] = a[2] / 32768f;
                    values[3] = -(a[3] / 32768f);
                    values[4] = a[4] / 32768f;
                    values[5] = a[5] / 32768f;
                    bool changed = buttons != pad.Buttons;
                    for (int i = 0; i < 6; i++)
                    {
                        if (values[i] != pad.Values[i]) changed = true;
                        pad.Values[i] = values[i];
                    }
                    pad.Buttons = buttons;
                    if (changed) QueueGamepadState(pad, time);
                }
                else
                {
                    int stateSize = LinuxJoystickStateSize(d);
                    if (stateSize <= 0) continue;
                    if (pad.JoystickState.Length != stateSize) pad.JoystickState = new byte[stateSize];
                    int eventSize = EventHeaderSize + 4 + stateSize;
                    if (pad.JoystickEventBuffer.Length != eventSize) pad.JoystickEventBuffer = new byte[eventSize];
                    var nextState = pad.JoystickEventBuffer.AsSpan(EventHeaderSize + 4, stateSize);
                    WriteLinuxJoystickState(d, nextState);
                    if (!nextState.SequenceEqual(pad.JoystickState))
                    {
                        nextState.CopyTo(pad.JoystickState);
                        QueueJoystickState(pad, eventSize, time);
                    }
                }
            }
        }

        /// <summary>Clears tracked SDL devices (tests).</summary>
        internal static void ResetPads()
        {
            s_Pads.Clear();
            s_WarnedJoystick = false;
        }

        /// <summary>Resets per-domain delivery state after a game-domain reload so the fresh
        /// domain receives initial discovery for Mouse, Keyboard, and attached SDL devices.</summary>
        internal static void ResetForDomainReload()
        {
            HasDiscoveryCallback = NativeInputSystem.onDeviceDiscovered != null;
            s_DevicesReported = false;
            s_KeyboardConfigurationRead = false;
            s_KeyboardLayout = null;
            Array.Clear(s_HostKeyNames);
            Array.Clear(s_Keys);
            s_MouseButtons = 0;
            s_ImeVersionSeen = ulong.MaxValue;
            s_LastImeSelected = false;
            s_LastImeComposition = "";
            ResetPenState();
            ResetWindowPointer();
            lock (s_Lock)
            {
                s_PendingSize = s_PendingCount = 0;
                s_BufferSize = s_BufferCount = 0;
                if (s_Pads.Count == 0) s_NextDeviceId = 0;
            }
            foreach (var pad in s_Pads.Values)
            {
                pad.Reported = false;
                pad.Buttons = 0;
                Array.Clear(pad.Values);
                Array.Clear(pad.JoystickState);
            }
        }

        /// <summary>SDL's controller buttons as the Input System's gamepad bits.</summary>
        static uint PadButtons(uint sdl)
        {
            // SDL: A B X Y Back Guide Start LeftStick RightStick LeftShoulder RightShoulder Up Down Left Right.
            ReadOnlySpan<sbyte> bits = stackalloc sbyte[] { 6, 5, 7, 4, 13, -1, 12, 8, 9, 10, 11, 0, 1, 2, 3 };
            uint result = 0;
            for (int i = 0; i < bits.Length; i++)
                if ((sdl & (1u << i)) != 0 && bits[i] >= 0) result |= 1u << bits[i];
            return result;
        }

        static void QueueGamepadState(Pad pad, double time)
        {
            const int size = EventHeaderSize + 4 + GamepadStateSize;
            byte* e = stackalloc byte[size];
            Header(e, StateEventType, size, pad.DeviceId, time);
            *(int*)(e + EventHeaderSize) = GamepadFormat;
            *(uint*)(e + EventHeaderSize + 4) = pad.Buttons;
            var values = (float*)(e + EventHeaderSize + 8);
            for (int i = 0; i < 6; i++) values[i] = pad.Values[i];
            QueueEvent((IntPtr)e);
        }

        static void QueueJoystickState(Pad pad, int size, double time)
        {
            fixed (byte* e = pad.JoystickEventBuffer)
            {
                Header(e, StateEventType, size, pad.DeviceId, time);
                *(int*)(e + EventHeaderSize) = LinuxJoystickFormat;
                QueueEvent((IntPtr)e);
            }
        }

        static void KeyAndButtonEvents(FrameInput* input, double time)
        {
            Span<bool> pressedThisFrame = stackalloc bool[KeyboardStateSize * 8];
            bool keyboardRefreshed = false;
            for (int i = 0; i < input->KeyEventCount; i++)
            {
                var e = input->KeyEvents[i];
                if (e.IsLegacyInputOverride) continue;
                if (e.IsKeyboardConfiguration)
                {
                    if (Compat.KeyboardConfigurationMeasured)
                        QueueHostKeyboardConfiguration(time, ref keyboardRefreshed);
                    continue;
                }
                int button = e.Key - (int)KeyCode.Mouse0;
                if (button >= 0 && button < 5)
                {
                    ushort mask = MouseButtons(1u << button);
                    ushort buttons = e.Pressed != 0 ? (ushort)(s_MouseButtons | mask) : (ushort)(s_MouseButtons & ~mask);
                    if (buttons == s_MouseButtons) continue;
                    s_MouseButtons = buttons;
                    QueueMouseState(Vector2.zero, Vector2.zero, time);
                    continue;
                }
                int key = KeyMap.ToInputSystemKey(e.Key);
                bool down = key > 0 && (s_Keys[key >> 3] & (1 << (key & 7))) != 0;
                if (e.Pressed != 0)
                {
                    if (key > 0 && !down)
                    {
                        s_Keys[key >> 3] |= (byte)(1 << (key & 7));
                        pressedThisFrame[key] = true;
                        QueueKeyboardState(time);
                    }
                    if (e.TextLength > 0)
                    {
                        var text = Encoding.UTF8.GetString(input->Text + e.TextStart, e.TextLength);
                        for (int c = 0; c < text.Length; c++)
                        {
                            int character = text[c];
                            if (char.IsHighSurrogate(text[c]) && c + 1 < text.Length)
                                character = char.ConvertToUtf32(text[c], text[++c]);
                            QueueText(character, time);
                        }
                    }
                    else if (KeyMap.ControlCharacter(e.Key) is int control)
                    {
                        QueueText(control, time);
                    }
                }
                else if (down)
                {
                    s_Keys[key >> 3] &= (byte)~(1 << (key & 7));
                    QueueKeyboardState(time);
                }
            }
            // A key the window no longer holds whose release went unreported (the window lost
            // the focus) is released too.
            if (input->Keys == null) return;
            bool released = false;
            for (int code = 0; code < 512; code++)
            {
                if ((input->Keys[code >> 3] & (1 << (code & 7))) != 0) continue;
                int key = KeyMap.ToInputSystemKey(code);
                if (key <= 0 || pressedThisFrame[key] || (s_Keys[key >> 3] & (1 << (key & 7))) == 0) continue;
                s_Keys[key >> 3] &= (byte)~(1 << (key & 7));
                released = true;
            }
            if (released) QueueKeyboardState(time);
        }

        static void QueueKeyboardState(double time)
        {
            const int size = EventHeaderSize + 4 + KeyboardStateSize;
            byte* e = stackalloc byte[Align(size)];
            Header(e, StateEventType, size, KeyboardId, time);
            *(int*)(e + EventHeaderSize) = KeyboardFormat;
            for (int i = 0; i < KeyboardStateSize; i++) e[EventHeaderSize + 4 + i] = s_Keys[i];
            QueueEvent((IntPtr)e);
        }

        static void QueueHostKeyboardConfiguration(double time, ref bool keyboardRefreshed)
        {
            if (!keyboardRefreshed)
            {
                ReadKeyboardConfiguration();
                keyboardRefreshed = true;
            }
            byte* e = stackalloc byte[EventHeaderSize];
            Header(e, ConfigurationEventType, EventHeaderSize, KeyboardId, time);
            QueueEvent((IntPtr)e);
        }

        static void QueueText(int character, double time)
        {
            const int size = EventHeaderSize + 4;
            byte* e = stackalloc byte[size];
            Header(e, TextEventType, size, KeyboardId, time);
            *(int*)(e + EventHeaderSize) = character;
            QueueEvent((IntPtr)e);
        }

        // Key.IMESelected occupies bit 111 of KeyboardState (byte 13, bit 7); Input System 1.19
        // remaps bit 111 to its final synthetic button bit during event preprocessing.
        const int ImeSelectedBit = 111;

        static void ImeEvents(FrameInput* input, double time)
        {
            if (!Compat.MacImeMeasured) return;
            if (s_ImeVersionSeen == input->ImeVersion) return;
            s_ImeVersionSeen = input->ImeVersion;
            bool selected = Input.ImeSelectedInternal;
            if (selected != s_LastImeSelected)
            {
                if (selected) s_Keys[ImeSelectedBit >> 3] |= (byte)(1 << (ImeSelectedBit & 7));
                else s_Keys[ImeSelectedBit >> 3] &= unchecked((byte)~(1 << (ImeSelectedBit & 7)));
                s_LastImeSelected = selected;
                QueueKeyboardState(time);
            }
            string composition = Input.CompositionString;
            if (composition != s_LastImeComposition)
            {
                s_LastImeComposition = composition;
                QueueImeComposition(composition, time);
            }
        }

        static void QueueImeComposition(string composition, double time)
        {
            const int size = EventHeaderSize + 4 + (ImeCharBufferSize * sizeof(char));
            byte* e = stackalloc byte[size];
            new Span<byte>(e, size).Clear();
            Header(e, ImeCompositionEventType, size, KeyboardId, time);
            int count = Math.Min(composition.Length, ImeCharBufferSize);
            *(int*)(e + EventHeaderSize) = count;
            char* chars = (char*)(e + EventHeaderSize + 4);
            for (int i = 0; i < count; i++) chars[i] = composition[i];
            QueueEvent((IntPtr)e);
        }

        /// <summary>Whether the window system's pointer reaches the Input System at the second frame
        /// without having moved: the host OS decides (matches the Unity 6000.0.71f1 Editors,
        /// tests/projects/initialpointer: the macOS Editor reads an unmoved cursor from the second
        /// frame on, delta 0; the Linux Editor's mouse stays at (0, 0) until the pointer moves).</summary>
        internal static bool ReportsUnmovedPointer = Application.platform == RuntimePlatform.OSXEditor;

        /// <summary>Forgets the window's pointer, as at the start of a run (tests).</summary>
        internal static void ResetWindowPointer()
        {
            s_HaveWindowMouse = false;
            s_WindowMouse = Vector2.zero;
            s_MousePosition = Vector2.zero;
            s_MouseFrames = 0;
        }

        static void MouseMove(FrameInput* input, double time)
        {
            // The host reports the system pointer, also outside the window, when it knows it.
            var window = new Vector2(input->MouseX, input->MouseY);
            // The first frame tells where the pointer is, not that it moved. On macOS the second
            // frame's update brings the pointer where it is, moved or not, as one state event
            // without motion; on Linux a pointer that never moves sends nothing (see
            // ReportsUnmovedPointer). Without a current host position for the pointer nothing is sent.
            s_MouseFrames++;
            if (input->WarpApplied != 0)
            {
                s_HaveWindowMouse = true;
                s_WindowMouse = window;
                var position = new Vector2(window.x, input->ScreenHeight - window.y);
                var baseline = new Vector2(input->WarpX, input->ScreenHeight - input->WarpY);
                s_MousePosition = position;
                var delta = Cursor.lockState == CursorLockMode.Locked && input->RawMotion != 0
                    ? new Vector2(input->RawMotionX, -input->RawMotionY)
                    : position - baseline;
                QueueMouseState(delta, Vector2.zero, time);
                return;
            }
            if (!s_HaveWindowMouse)
            {
                s_HaveWindowMouse = true;
                s_WindowMouse = window;
            }
            else if (s_MouseFrames == 2 && ReportsUnmovedPointer && input->PointerKnown != 0 && Cursor.lockState != CursorLockMode.Locked)
            {
                s_WindowMouse = window;
                s_MousePosition = new Vector2(window.x, input->ScreenHeight - window.y);
                QueueMouseState(Vector2.zero, Vector2.zero, time);
                return;
            }
            if (Cursor.lockState == CursorLockMode.Locked && input->RawMotion != 0)
            {
                // A locked cursor stays put (or at the window's edge): the raw motion is the delta.
                var raw = new Vector2(input->RawMotionX, -input->RawMotionY);
                bool moved = window != s_WindowMouse;
                s_WindowMouse = window;
                s_MousePosition = new Vector2(window.x, input->ScreenHeight - window.y);
                if (moved || raw != Vector2.zero) QueueMouseState(raw, Vector2.zero, time);
            }
            else if (window != s_WindowMouse)
            {
                s_WindowMouse = window;
                // Unity's screen space: from the bottom left.
                var position = new Vector2(window.x, input->ScreenHeight - window.y);
                var delta = position - s_MousePosition;
                s_MousePosition = position;
                QueueMouseState(delta, Vector2.zero, time);
            }
        }

        /// <summary>Buttons that changed without an event (simulated or remote taps), then the
        /// wheel.</summary>
        static void MouseButtonsAndWheel(FrameInput* input, double time)
        {
            ushort buttons = MouseButtons(input->MouseButtons);
            for (int bit = 0; bit < 5; bit++)
            {
                ushort mask = (ushort)(1 << bit);
                if ((buttons & mask) == (s_MouseButtons & mask)) continue;
                s_MouseButtons = (ushort)((s_MouseButtons & ~mask) | (buttons & mask));
                QueueMouseState(Vector2.zero, Vector2.zero, time);
            }
            if (input->ScrollX != 0f || input->ScrollY != 0f)
                QueueMouseState(Vector2.zero, new Vector2(input->ScrollX, input->ScrollY) * ScrollWheelDeltaPerTick, time);
        }

        /// <summary>The window's button bits (left, right, middle, back, forward) as the Input
        /// System's (left, right, middle, forward, back).</summary>
        static ushort MouseButtons(uint window)
        {
            uint bits = window & 0x7u;
            if ((window & 0x8u) != 0) bits |= 1u << 4;
            if ((window & 0x10u) != 0) bits |= 1u << 3;
            return (ushort)bits;
        }

        static void QueueMouseState(Vector2 delta, Vector2 scroll, double time)
        {
            const int size = EventHeaderSize + 4 + MouseStateSize;
            byte* e = stackalloc byte[size];
            new Span<byte>(e, size).Clear();
            Header(e, StateEventType, size, MouseId, time);
            *(int*)(e + EventHeaderSize) = MouseFormat;
            var state = (float*)(e + EventHeaderSize + 4);
            state[0] = s_MousePosition.x;
            state[1] = s_MousePosition.y;
            state[2] = delta.x;
            state[3] = delta.y;
            state[4] = scroll.x;
            state[5] = scroll.y;
            *(ushort*)(e + EventHeaderSize + 4 + 24) = s_MouseButtons;
            QueueEvent((IntPtr)e);
        }

        /// <summary>Forwards touch-simulated pointer state (Unity bottom-left pixels) from standalone
        /// mobile hosts into the Input System's Mouse/Pointer device when Input System is enabled.</summary>
        internal static void PushMobilePointer(Vector2 bottomLeftPos, Vector2 delta, bool leftPressed)
        {
            if (!Enabled) return;
            double time = CurrentTime;
            bool posChanged = !s_HaveWindowMouse || bottomLeftPos != s_MousePosition || delta != Vector2.zero;
            ushort nextButtons = leftPressed ? (ushort)(s_MouseButtons | 1u) : (ushort)(s_MouseButtons & ~1u);
            bool btnChanged = nextButtons != s_MouseButtons;
            if (!posChanged && !btnChanged) return;
            s_HaveWindowMouse = true;
            s_MousePosition = bottomLeftPos;
            s_MouseButtons = nextButtons;
            QueueMouseState(delta, Vector2.zero, time);
        }

        /// <summary>Clears tracked macOS Pen state (domain reload, RSET, and tests).</summary>
        internal static void ResetPenState()
        {
            s_PenPosition = Vector2.zero;
            s_PenTilt = Vector2.zero;
            s_PenPressure = 0f;
            s_PenTwist = 0f;
            s_PenButtons = 0;
            s_PenDisplayIndex = 0;
            s_PenIsEraser = false;
        }

        // PenButton bit indices in PenState.buttons (Input System PenButton enum).
        const ushort PenTipBit = 1 << 0;
        const ushort PenEraserBit = 1 << 1;
        const ushort PenInRangeBit = 1 << 4;

        /// <summary>Turns macOS Cocoa tablet proximity and point events sampled since the last
        /// frame into <c>'PEN '</c> state events for the Input System <c>Pen</c> device (matches
        /// the Unity 6000.0.71f1 macOS Editor, <c>tests/projects/gamepad</c> <c>macos_pen.py</c>).
        /// </summary>
        static void PenEvents(FrameInput* input, double time)
        {
            if (!Compat.MacPenMeasured || input->PenEvents == null || input->PenEventCount <= 0) return;
            for (int i = 0; i < input->PenEventCount; i++)
            {
                var ev = input->PenEvents[i];
                if (ev.Kind == PenEvent.KindProximity)
                {
                    if (ev.Flags != 0) s_PenButtons |= PenInRangeBit;
                    else s_PenButtons &= unchecked((ushort)~PenInRangeBit);
                    s_PenIsEraser = ev.Extra != 0;
                    QueuePenState(Vector2.zero, time);
                }
                else if (ev.Kind == PenEvent.KindPoint)
                {
                    s_PenPosition = new Vector2(ev.PosX, input->ScreenHeight - ev.PosY);
                    s_PenTilt = new Vector2(ev.TiltX, ev.TiltY);
                    s_PenPressure = ev.Pressure;
                    s_PenTwist = ev.Twist;
                    s_PenDisplayIndex = (ushort)Math.Clamp(ev.Extra, 0, ushort.MaxValue);
                    ushort buttons = (ushort)(s_PenButtons & PenInRangeBit);
                    if ((ev.Flags & 1u) != 0)
                        buttons |= s_PenIsEraser ? PenEraserBit : PenTipBit;
                    buttons |= (ushort)(((ev.Flags >> 1) & 3u) << 2);
                    s_PenButtons = buttons;
                    QueuePenState(new Vector2(ev.DeltaX, ev.DeltaY), time);
                }
            }
        }

        static void QueuePenState(Vector2 delta, double time)
        {
            const int size = EventHeaderSize + 4 + PenStateSize;
            byte* e = stackalloc byte[size];
            new Span<byte>(e, size).Clear();
            Header(e, StateEventType, size, PenId, time);
            *(int*)(e + EventHeaderSize) = PenFormat;
            var state = (float*)(e + EventHeaderSize + 4);
            state[0] = s_PenPosition.x;
            state[1] = s_PenPosition.y;
            state[2] = delta.x;
            state[3] = delta.y;
            state[4] = s_PenTilt.x;
            state[5] = s_PenTilt.y;
            state[6] = s_PenPressure;
            state[7] = s_PenTwist;
            *(ushort*)(e + EventHeaderSize + 4 + 32) = s_PenButtons;
            *(ushort*)(e + EventHeaderSize + 4 + 34) = s_PenDisplayIndex;
            QueueEvent((IntPtr)e);
        }

        static void Header(byte* e, int type, int size, int deviceId, double time)
        {
            var header = (NativeInputEvent*)e;
            header->type = (NativeInputEventType)type;
            header->sizeInBytes = (ushort)size;
            header->deviceId = (ushort)deviceId;
            header->time = time;
            header->eventId = 0;
        }

        /// <summary>The package's <c>Key</c> values of Unity's <c>KeyCode</c>s, and the text the
        /// native layer sends for keys that type control characters.</summary>
        static class KeyMap
        {
            static readonly byte[] s_Keys = Build();

            static byte[] Build()
            {
                var map = new byte[512];
                void Set(KeyCode code, int key) => map[(int)code] = (byte)key;
                Set(KeyCode.Space, 1); Set(KeyCode.Return, 2); Set(KeyCode.Tab, 3); Set(KeyCode.BackQuote, 4);
                Set(KeyCode.Quote, 5); Set(KeyCode.Semicolon, 6); Set(KeyCode.Comma, 7); Set(KeyCode.Period, 8);
                Set(KeyCode.Slash, 9); Set(KeyCode.Backslash, 10); Set(KeyCode.LeftBracket, 11); Set(KeyCode.RightBracket, 12);
                Set(KeyCode.Minus, 13); Set(KeyCode.Equals, 14);
                for (int i = 0; i < 26; i++) Set(KeyCode.A + i, 15 + i);
                for (int i = 1; i <= 9; i++) Set(KeyCode.Alpha0 + i, 40 + i);
                Set(KeyCode.Alpha0, 50);
                Set(KeyCode.LeftShift, 51); Set(KeyCode.RightShift, 52); Set(KeyCode.LeftAlt, 53); Set(KeyCode.RightAlt, 54);
                Set(KeyCode.LeftControl, 55); Set(KeyCode.RightControl, 56); Set(KeyCode.LeftMeta, 57); Set(KeyCode.RightMeta, 58);
                Set(KeyCode.Menu, 59); Set(KeyCode.Escape, 60); Set(KeyCode.LeftArrow, 61); Set(KeyCode.RightArrow, 62);
                Set(KeyCode.UpArrow, 63); Set(KeyCode.DownArrow, 64); Set(KeyCode.Backspace, 65); Set(KeyCode.PageDown, 66);
                Set(KeyCode.PageUp, 67); Set(KeyCode.Home, 68); Set(KeyCode.End, 69); Set(KeyCode.Insert, 70);
                Set(KeyCode.Delete, 71); Set(KeyCode.CapsLock, 72); Set(KeyCode.Numlock, 73); Set(KeyCode.Print, 74);
                Set(KeyCode.ScrollLock, 75); Set(KeyCode.Pause, 76); Set(KeyCode.KeypadEnter, 77); Set(KeyCode.KeypadDivide, 78);
                Set(KeyCode.KeypadMultiply, 79); Set(KeyCode.KeypadPlus, 80); Set(KeyCode.KeypadMinus, 81); Set(KeyCode.KeypadPeriod, 82);
                Set(KeyCode.KeypadEquals, 83);
                for (int i = 0; i <= 9; i++) Set(KeyCode.Keypad0 + i, 84 + i);
                for (int i = 0; i < 12; i++) Set(KeyCode.F1 + i, 94 + i);
                for (int i = 0; i < 3; i++) Set(KeyCode.F13 + i, 112 + i);
                return map;
            }

            internal static int ToInputSystemKey(int keyCode) => keyCode > 0 && keyCode < 512 ? s_Keys[keyCode] : 0;

            internal static int? ControlCharacter(int keyCode) => (KeyCode)keyCode switch
            {
                KeyCode.Return or KeyCode.KeypadEnter => '\r',
                KeyCode.Escape => 0x1b,
                KeyCode.Backspace => 0x08,
                KeyCode.Tab => '\t',
                KeyCode.Delete => 0x7f,
                _ => null,
            };
        }

        /// <summary>What the Linux Editor answers to <c>QueryKeyNameCommand</c> on a US layout: per
        /// key its scan code and the name it types or is labelled with (measured).</summary>
        static class KeyNames
        {
            static readonly (int Scan, string Name)[] s_Names = Build();

            static (int, string)[] Build()
            {
                var names = new (int, string)[127];
                for (int i = 0; i < names.Length; i++) names[i] = (-1, null);
                void Set(int key, string name, int scan = -1) => names[key] = (scan < 0 ? key : scan, name);
                Set(1, " "); Set(2, "\r"); Set(3, "\t"); Set(4, "`"); Set(5, "'"); Set(6, ";"); Set(7, ","); Set(8, ".");
                Set(9, "/"); Set(10, "\\"); Set(11, "["); Set(12, "]"); Set(13, "-"); Set(14, "=");
                for (int i = 0; i < 26; i++) Set(15 + i, ((char)('A' + i)).ToString());
                for (int i = 1; i <= 9; i++) Set(40 + i, i.ToString());
                Set(50, "0");
                Set(51, "Left Shift"); Set(52, "Right Shift"); Set(53, "Left Alt"); Set(54, "Right Alt");
                Set(55, "Left Control"); Set(56, "Right Control"); Set(57, "Left System"); Set(58, "Right System");
                Set(59, "Context Menu"); Set(60, "\u001b"); Set(61, "Left Arrow"); Set(62, "Right Arrow");
                Set(63, "Up Arrow"); Set(64, "Down Arrow"); Set(65, "\b"); Set(66, "Page Down"); Set(67, "Page Up");
                Set(68, "Home"); Set(69, "End"); Set(70, "Insert"); Set(71, "\u007f"); Set(72, "Caps Lock");
                Set(73, "Num Lock"); Set(74, "Print Screen"); Set(75, "Scroll Lock"); Set(76, "Pause/Break");
                Set(77, "Numpad Enter"); Set(78, "/"); Set(79, "*"); Set(80, "+"); Set(81, "-"); Set(82, "Numpad .");
                Set(83, "=");
                for (int i = 0; i <= 9; i++) Set(84 + i, "Numpad " + i);
                for (int i = 1; i <= 12; i++) Set(93 + i, "F" + i);
                // The ISO key between left shift and Z; the next has a scan code but no name.
                Set(106, "<"); Set(107, "");
                for (int i = 13; i <= 24; i++) Set(99 + i, "F" + i);
                // F19 and F24 answer with their X keysyms.
                names[118] = (0xFFD0, "F19");
                names[123] = (0xFFD5, "F24");
                return names;
            }

            internal static bool TryGet(int key, out int scanCode, out string name)
            {
                scanCode = 0;
                name = null;
                if (key <= 0 || key >= s_Names.Length || s_Names[key].Name == null) return false;
                (scanCode, name) = s_Names[key];
                return true;
            }
        }
    }
}
