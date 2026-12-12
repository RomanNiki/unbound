using System;
using UnityEngine;
using UnityEngine.Events;
using Object = UnityEngine.Object;

namespace UnityEditor.Events
{
    /// <summary>
    /// Editor-time edits of an event's persistent listeners. An Add method appends an empty call
    /// and registers it; a Register method points an existing call at a delegate's method in a
    /// mode (the event's own arguments, none, or one stored argument); a call whose method has no
    /// UnityEngine.Object to run on throws, a null delegate is a warning, and the call stays
    /// empty. Unregister forgets a call's target and method; Remove takes the call out. Matches
    /// the Unity 6000.0.71f1 Editor, tests/projects/unityeventtools.
    /// </summary>
    public static partial class UnityEventTools
    {
        public static void AddPersistentListener(UnityEventBase unityEvent) => unityEvent.AddPersistentListener();

        public static void RemovePersistentListener(UnityEventBase unityEvent, int index) => unityEvent.RemovePersistentListener(index);

        public static void AddPersistentListener(UnityEvent unityEvent, UnityAction call) =>
            RegisterPersistentListener(unityEvent, Append(unityEvent), call);

        public static void AddPersistentListener<T0>(UnityEvent<T0> unityEvent, UnityAction<T0> call) =>
            RegisterPersistentListener(unityEvent, Append(unityEvent), call);

        public static void AddPersistentListener<T0, T1>(UnityEvent<T0, T1> unityEvent, UnityAction<T0, T1> call) =>
            RegisterPersistentListener(unityEvent, Append(unityEvent), call);

        public static void AddPersistentListener<T0, T1, T2>(UnityEvent<T0, T1, T2> unityEvent, UnityAction<T0, T1, T2> call) =>
            RegisterPersistentListener(unityEvent, Append(unityEvent), call);

        public static void AddPersistentListener<T0, T1, T2, T3>(UnityEvent<T0, T1, T2, T3> unityEvent, UnityAction<T0, T1, T2, T3> call) =>
            RegisterPersistentListener(unityEvent, Append(unityEvent), call);

        public static void RegisterPersistentListener(UnityEvent unityEvent, int index, UnityAction call) =>
            unityEvent.RegisterPersistentListener(index, call);

        public static void RegisterPersistentListener<T0>(UnityEvent<T0> unityEvent, int index, UnityAction<T0> call) =>
            unityEvent.RegisterPersistentListener(index, call);

        public static void RegisterPersistentListener<T0, T1>(UnityEvent<T0, T1> unityEvent, int index, UnityAction<T0, T1> call) =>
            unityEvent.RegisterPersistentListener(index, call);

        public static void RegisterPersistentListener<T0, T1, T2>(UnityEvent<T0, T1, T2> unityEvent, int index, UnityAction<T0, T1, T2> call) =>
            unityEvent.RegisterPersistentListener(index, call);

        public static void RegisterPersistentListener<T0, T1, T2, T3>(UnityEvent<T0, T1, T2, T3> unityEvent, int index, UnityAction<T0, T1, T2, T3> call) =>
            unityEvent.RegisterPersistentListener(index, call);

        /// <summary>Takes out every persistent call of the delegate's target and method, whatever its mode.</summary>
        public static void RemovePersistentListener(UnityEventBase unityEvent, UnityAction call) =>
            unityEvent.RemovePersistentListener(call.Target as Object, call.Method);

        public static void RemovePersistentListener<T0>(UnityEventBase unityEvent, UnityAction<T0> call) =>
            unityEvent.RemovePersistentListener(call.Target as Object, call.Method);

        public static void RemovePersistentListener<T0, T1>(UnityEventBase unityEvent, UnityAction<T0, T1> call) =>
            unityEvent.RemovePersistentListener(call.Target as Object, call.Method);

        public static void RemovePersistentListener<T0, T1, T2>(UnityEventBase unityEvent, UnityAction<T0, T1, T2> call) =>
            unityEvent.RemovePersistentListener(call.Target as Object, call.Method);

        public static void RemovePersistentListener<T0, T1, T2, T3>(UnityEventBase unityEvent, UnityAction<T0, T1, T2, T3> call) =>
            unityEvent.RemovePersistentListener(call.Target as Object, call.Method);

        public static void UnregisterPersistentListener(UnityEventBase unityEvent, int index) => unityEvent.UnregisterPersistentListener(index);

        public static void AddVoidPersistentListener(UnityEventBase unityEvent, UnityAction call) =>
            unityEvent.AddVoidPersistentListener(call);

        public static void RegisterVoidPersistentListener(UnityEventBase unityEvent, int index, UnityAction call) =>
            unityEvent.RegisterVoidPersistentListener(index, call);

        public static void AddIntPersistentListener(UnityEventBase unityEvent, UnityAction<int> call, int argument) =>
            unityEvent.AddIntPersistentListener(call, argument);

        public static void RegisterIntPersistentListener(UnityEventBase unityEvent, int index, UnityAction<int> call, int argument) =>
            unityEvent.RegisterIntPersistentListener(index, call, argument);

        public static void AddFloatPersistentListener(UnityEventBase unityEvent, UnityAction<float> call, float argument) =>
            unityEvent.AddFloatPersistentListener(call, argument);

        public static void RegisterFloatPersistentListener(UnityEventBase unityEvent, int index, UnityAction<float> call, float argument) =>
            unityEvent.RegisterFloatPersistentListener(index, call, argument);

        public static void AddBoolPersistentListener(UnityEventBase unityEvent, UnityAction<bool> call, bool argument) =>
            unityEvent.AddBoolPersistentListener(call, argument);

        public static void RegisterBoolPersistentListener(UnityEventBase unityEvent, int index, UnityAction<bool> call, bool argument) =>
            unityEvent.RegisterBoolPersistentListener(index, call, argument);

        public static void AddStringPersistentListener(UnityEventBase unityEvent, UnityAction<string> call, string argument) =>
            unityEvent.AddStringPersistentListener(call, argument);

        public static void RegisterStringPersistentListener(UnityEventBase unityEvent, int index, UnityAction<string> call, string argument) =>
            unityEvent.RegisterStringPersistentListener(index, call, argument);

        public static void AddObjectPersistentListener<T>(UnityEventBase unityEvent, UnityAction<T> call, T argument) where T : Object =>
            unityEvent.AddObjectPersistentListener(call, argument);

        /// <summary>The method must take the argument's own type, UnityEngine.Object for a null
        /// argument; a null delegate throws (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/unityeventtools add.objectTypedNull and add.objectNullCall).</summary>
        public static void RegisterObjectPersistentListener<T>(UnityEventBase unityEvent, int index, UnityAction<T> call, T argument) where T : Object =>
            unityEvent.RegisterObjectPersistentListener(index, call, argument);

        /// <summary>Appends an empty persistent call; its index.</summary>
        static int Append(UnityEventBase unityEvent)
        {
            unityEvent.AddPersistentListener();
            return unityEvent.GetPersistentEventCount() - 1;
        }
    }
}
