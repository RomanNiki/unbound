using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>
    /// The Unity messages a script class implements, found as Unity finds them: by name, on the class
    /// or any base class below MonoBehaviour, whatever their visibility. The compiled delegate tail-calls the script when
    /// possible to preserve its entry frame in stack traces.
    /// </summary>
    internal sealed class ScriptMessages
    {
        internal Action<MonoBehaviour> Awake, OnEnable, Update, LateUpdate, FixedUpdate, OnDisable, OnDestroy;
        internal Action<MonoBehaviour> OnApplicationQuit, OnGUI, OnValidate, Reset, OnPreCull, OnPreRender, OnPostRender, OnRenderObject;
        internal Action<MonoBehaviour, RenderTexture, RenderTexture> OnRenderImage;
        /// <summary>OnRenderImage carries [ImageEffectOpaque]: it runs before transparent objects.</summary>
        internal bool OpaqueImageEffect;
        internal Action<MonoBehaviour> OnBecameVisible, OnBecameInvisible, OnWillRenderObject;
        internal Action<MonoBehaviour> OnDrawGizmos, OnDrawGizmosSelected;
        internal Action<MonoBehaviour> Start;
        internal Func<MonoBehaviour, IEnumerator> StartCoroutine;
        internal Action<MonoBehaviour, bool> OnApplicationPause, OnApplicationFocus;
        internal int ExecutionOrder;
        internal bool RunsInEditMode;

        static readonly ConcurrentDictionary<Type, ScriptMessages> s_Cache = new ConcurrentDictionary<Type, ScriptMessages>();

        /// <summary>Execution orders from the project's script .meta files (MonoImporter executionOrder).</summary>
        internal static readonly ConcurrentDictionary<Type, int> ExecutionOrders = new ConcurrentDictionary<Type, int>();

        internal static ScriptMessages For(Type type) => s_Cache.GetOrAdd(type, Build);

        internal static void ClearCache()
        {
            s_Cache.Clear();
            s_OnValidate.Clear();
        }

        static readonly ConcurrentDictionary<Type, System.Reflection.MethodInfo> s_OnValidate = new ConcurrentDictionary<Type, System.Reflection.MethodInfo>();

        /// <summary>Calls OnValidate, as the Editor does on a loaded asset's behaviours and scriptable
        /// objects and on an added component (after its OnEnable): measured in
        /// tests/projects/lifecycle. Unity documents OnValidate as Editor-only
        /// (https://docs.unity3d.com/6000.0/Documentation/ScriptReference/MonoBehaviour.OnValidate.html),
        /// so standalone/mobile player builds never invoke it. An exception is logged, as Unity logs it.</summary>
        internal static void Validate(UnityEngine.Object target)
        {
            if (!Application.isEditor) return;
            if (!(target is MonoBehaviour) && !(target is ScriptableObject)) return;
            var method = s_OnValidate.GetOrAdd(target.GetType(), t => Find(t, "OnValidate", Type.EmptyTypes));
            if (method == null) return;
            Destruction.ImmediateForbiddenDepth++;
            t_Validating++;
            try
            {
                method.Invoke(target, null);
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                Debug.LogException(e.InnerException ?? e, target);
            }
            finally
            {
                t_Validating--;
                Destruction.ImmediateForbiddenDepth--;
            }
        }

        [ThreadStatic] static int t_Validating;

        /// <summary>True while an OnValidate runs.</summary>
        internal static bool Validating => t_Validating > 0;

        static ScriptMessages Build(Type type)
        {
            var m = new ScriptMessages();
            m.RunsInEditMode = type.IsDefined(typeof(ExecuteAlways), inherit: true)
                || type.IsDefined(typeof(ExecuteInEditMode), inherit: true);

            // Walk the script hierarchy once instead of calling GetMethod ~25 times per type.
            MethodInfo awake = null, onEnable = null, update = null, lateUpdate = null, fixedUpdate = null;
            MethodInfo onDisable = null, onDestroy = null, onApplicationQuit = null, onGui = null;
            MethodInfo onValidate = null, reset = null, onPreCull = null, onPreRender = null;
            MethodInfo onPostRender = null, onRenderObject = null, onDrawGizmos = null;
            MethodInfo onDrawGizmosSelected = null, onBecameVisible = null, onBecameInvisible = null;
            MethodInfo onWillRenderObject = null, onApplicationPause = null, onApplicationFocus = null;
            MethodInfo image = null, start = null;
            bool hasParticleUpdateNoParams = false;
            bool hasParticleUpdateWithParams = false;

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (var t = type; t != null && t != typeof(MonoBehaviour) && t != typeof(Behaviour); t = t.BaseType)
            {
                var methods = t.GetMethods(flags);
                for (int i = 0; i < methods.Length; i++)
                {
                    var method = methods[i];
                    if (method.IsGenericMethodDefinition) continue;
                    string name = method.Name;
                    switch (name)
                    {
                        case "Awake":
                            if (awake == null && method.GetParameters().Length == 0) awake = method;
                            break;
                        case "OnEnable":
                            if (onEnable == null && method.GetParameters().Length == 0) onEnable = method;
                            break;
                        case "Update":
                            if (update == null && method.GetParameters().Length == 0) update = method;
                            break;
                        case "LateUpdate":
                            if (lateUpdate == null && method.GetParameters().Length == 0) lateUpdate = method;
                            break;
                        case "FixedUpdate":
                            if (fixedUpdate == null && method.GetParameters().Length == 0) fixedUpdate = method;
                            break;
                        case "OnDisable":
                            if (onDisable == null && method.GetParameters().Length == 0) onDisable = method;
                            break;
                        case "OnDestroy":
                            if (onDestroy == null && method.GetParameters().Length == 0) onDestroy = method;
                            break;
                        case "OnApplicationQuit":
                            if (onApplicationQuit == null && method.GetParameters().Length == 0) onApplicationQuit = method;
                            break;
                        case "OnGUI":
                            if (onGui == null && method.GetParameters().Length == 0) onGui = method;
                            break;
                        case "OnValidate":
                            if (onValidate == null && method.GetParameters().Length == 0) onValidate = method;
                            break;
                        case "Reset":
                            if (reset == null && method.GetParameters().Length == 0) reset = method;
                            break;
                        case "OnPreCull":
                            if (onPreCull == null && method.GetParameters().Length == 0) onPreCull = method;
                            break;
                        case "OnPreRender":
                            if (onPreRender == null && method.GetParameters().Length == 0) onPreRender = method;
                            break;
                        case "OnPostRender":
                            if (onPostRender == null && method.GetParameters().Length == 0) onPostRender = method;
                            break;
                        case "OnRenderObject":
                            if (onRenderObject == null && method.GetParameters().Length == 0) onRenderObject = method;
                            break;
                        case "OnDrawGizmos":
                            if (onDrawGizmos == null && method.GetParameters().Length == 0) onDrawGizmos = method;
                            break;
                        case "OnDrawGizmosSelected":
                            if (onDrawGizmosSelected == null && method.GetParameters().Length == 0) onDrawGizmosSelected = method;
                            break;
                        case "OnBecameVisible":
                            if (onBecameVisible == null && method.GetParameters().Length == 0) onBecameVisible = method;
                            break;
                        case "OnBecameInvisible":
                            if (onBecameInvisible == null && method.GetParameters().Length == 0) onBecameInvisible = method;
                            break;
                        case "OnWillRenderObject":
                            if (onWillRenderObject == null && method.GetParameters().Length == 0) onWillRenderObject = method;
                            break;
                        case "Start":
                            if (start == null && method.GetParameters().Length == 0) start = method;
                            break;
                        case "OnApplicationPause":
                            if (onApplicationPause == null)
                            {
                                var p = method.GetParameters();
                                if (p.Length == 1 && p[0].ParameterType == typeof(bool)) onApplicationPause = method;
                            }
                            break;
                        case "OnApplicationFocus":
                            if (onApplicationFocus == null)
                            {
                                var p = method.GetParameters();
                                if (p.Length == 1 && p[0].ParameterType == typeof(bool)) onApplicationFocus = method;
                            }
                            break;
                        case "OnRenderImage":
                            if (image == null)
                            {
                                var p = method.GetParameters();
                                if (p.Length == 2 && p[0].ParameterType == typeof(RenderTexture) && p[1].ParameterType == typeof(RenderTexture))
                                    image = method;
                            }
                            break;
                        case "OnParticleUpdateJobScheduled":
                            if (method.GetParameters().Length == 0) hasParticleUpdateNoParams = true;
                            else hasParticleUpdateWithParams = true;
                            break;
                    }
                }
            }

            if (awake != null) m.Awake = Compile<Action<MonoBehaviour>>(awake, typeof(void));
            if (onEnable != null) m.OnEnable = Compile<Action<MonoBehaviour>>(onEnable, typeof(void));
            if (update != null) m.Update = Compile<Action<MonoBehaviour>>(update, typeof(void));
            if (lateUpdate != null) m.LateUpdate = Compile<Action<MonoBehaviour>>(lateUpdate, typeof(void));
            if (fixedUpdate != null) m.FixedUpdate = Compile<Action<MonoBehaviour>>(fixedUpdate, typeof(void));
            if (onDisable != null) m.OnDisable = Compile<Action<MonoBehaviour>>(onDisable, typeof(void));
            if (onDestroy != null) m.OnDestroy = Compile<Action<MonoBehaviour>>(onDestroy, typeof(void));
            if (onApplicationQuit != null) m.OnApplicationQuit = Compile<Action<MonoBehaviour>>(onApplicationQuit, typeof(void));
            if (onGui != null) m.OnGUI = Compile<Action<MonoBehaviour>>(onGui, typeof(void));
            if (onValidate != null) m.OnValidate = Compile<Action<MonoBehaviour>>(onValidate, typeof(void));
            if (reset != null) m.Reset = Compile<Action<MonoBehaviour>>(reset, typeof(void));
            if (onPreCull != null) m.OnPreCull = Compile<Action<MonoBehaviour>>(onPreCull, typeof(void));
            if (onPreRender != null) m.OnPreRender = Compile<Action<MonoBehaviour>>(onPreRender, typeof(void));
            if (onPostRender != null) m.OnPostRender = Compile<Action<MonoBehaviour>>(onPostRender, typeof(void));
            if (onRenderObject != null) m.OnRenderObject = Compile<Action<MonoBehaviour>>(onRenderObject, typeof(void));
            if (onDrawGizmos != null) m.OnDrawGizmos = Compile<Action<MonoBehaviour>>(onDrawGizmos, typeof(void));
            if (onDrawGizmosSelected != null) m.OnDrawGizmosSelected = Compile<Action<MonoBehaviour>>(onDrawGizmosSelected, typeof(void));
            if (onBecameVisible != null) m.OnBecameVisible = Compile<Action<MonoBehaviour>>(onBecameVisible, typeof(void));
            if (onBecameInvisible != null) m.OnBecameInvisible = Compile<Action<MonoBehaviour>>(onBecameInvisible, typeof(void));
            if (onWillRenderObject != null) m.OnWillRenderObject = Compile<Action<MonoBehaviour>>(onWillRenderObject, typeof(void));
            if (onApplicationPause != null) m.OnApplicationPause = Compile<Action<MonoBehaviour, bool>>(onApplicationPause, typeof(void), typeof(bool));
            if (image != null)
            {
                m.OnRenderImage = Compile<Action<MonoBehaviour, RenderTexture, RenderTexture>>(
                    image, typeof(void), typeof(RenderTexture), typeof(RenderTexture));
                m.OpaqueImageEffect = image.IsDefined(typeof(ImageEffectOpaque), false);
            }
            if (onApplicationFocus != null) m.OnApplicationFocus = Compile<Action<MonoBehaviour, bool>>(onApplicationFocus, typeof(void), typeof(bool));
            if (start != null)
            {
                if (typeof(IEnumerator).IsAssignableFrom(start.ReturnType))
                    m.StartCoroutine = Compile<Func<MonoBehaviour, IEnumerator>>(start, typeof(IEnumerator));
                else
                    m.Start = Compile<Action<MonoBehaviour>>(start, typeof(void));
            }
            m.ExecutionOrder = OrderOf(type);
            WarnNotSent(type);
            // A message Unity sends without arguments, declared by the script only with
            // parameters, is ignored with a script error once per script class
            // (6000.0.71f1, tests/projects/particlejobs messages.parameter, logs).
            if (!hasParticleUpdateNoParams && hasParticleUpdateWithParams)
                Debug.LogError("Script error: OnParticleUpdateJobScheduled\nThe message may not have any parameters.\nThe message will be ignored.");
            return m;
        }

        /// <summary>Unity 6000.0 script messages Unbound does not send yet, each with the engine
        /// class that documents it: a script that implements one would silently never get it, so
        /// the script class declaring it says so once. Remove an entry once it is sent.
        /// Reset is not listed because it is only called in Edit mode. Gizmo callbacks require
        /// a Scene or Game view repaint with gizmos enabled (renderapi). Game-view callbacks run
        /// only when that view enables gizmos. Interface callbacks
        /// (ISerializationCallbackReceiver, ...) are not messages and are never listed. The listed
        /// ones are the AssetPostprocessor callbacks <see cref="UnityEditor.AssetPostprocessing.Unsupported"/>
        /// names.</summary>
        static (Type Host, string Name)[] s_NotSent;
        static IEditorHooks s_NotSentHooks;

        static (Type Host, string Name)[] ResolveNotSent()
        {
            var hooks = EditorHooks.Current;
            if (s_NotSent != null && ReferenceEquals(s_NotSentHooks, hooks)) return s_NotSent;
            var host = hooks.AssetPostprocessorType;
            var names = hooks.UnsupportedAssetPostprocessorMessages;
            var result = host == null || names == null || names.Length == 0
                ? Array.Empty<(Type, string)>()
                : Array.ConvertAll(names, name => (host, name));
            s_NotSentHooks = hooks;
            s_NotSent = result;
            return result;
        }

        internal static System.Collections.Generic.IReadOnlyList<(Type Host, string Name)> NotSent => ResolveNotSent();

        /// <summary>Warns once per declaring script class and message (Stubs semantics) for each
        /// not-sent message <paramref name="type"/> declares or inherits from a script base class.
        /// Called once per type when its messages are first looked up, never per frame.</summary>
        internal static void WarnNotSent(Type type) => WarnNotSent(type, null);

        /// <summary><see cref="WarnNotSent(Type)"/> but for <paramref name="skipped"/>, messages the
        /// caller knows nothing would get.</summary>
        internal static void WarnNotSent(Type type, string[] skipped)
        {
            foreach (var (host, name) in ResolveNotSent())
            {
                if (type == null || !host.IsAssignableFrom(type)) continue;
                if (skipped != null && Array.IndexOf(skipped, name) >= 0) continue;
                // Script classes only: the walk stops at the engine class that documents the
                // message (whose own virtual, as StateMachineBehaviour.OnStateIK, is no script's).
                for (var t = type; t != null && t != host && t != typeof(Behaviour); t = t.BaseType)
                {
                    bool declared;
                    try
                    {
                        declared = t.GetMember(name, MemberTypes.Method,
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Length > 0;
                    }
                    catch (Exception)
                    {
                        declared = false;
                    }
                    if (!declared) continue;
                    // A generic script base is named once, not once per closed type.
                    var owner = t.IsGenericType ? t.GetGenericTypeDefinition() : t;
                    Stubs.Ignored((owner.FullName ?? owner.Name) + "." + name, "is a Unity message Unbound does not send yet");
                    break;
                }
            }
        }

        internal static int OrderOf(Type type)
        {
            if (ExecutionOrders.TryGetValue(type, out var order)) return order;
            var attribute = type.GetCustomAttribute<DefaultExecutionOrder>(inherit: true);
            return attribute?.order ?? 0;
        }

        internal static void SetExecutionOrder(Type type, int order)
        {
            if (type == null) return;
            if (order == 0) ExecutionOrders.TryRemove(type, out _);
            else ExecutionOrders[type] = order;
            if (s_Cache.TryGetValue(type, out var cached))
                cached.ExecutionOrder = OrderOf(type);
        }

        /// <summary>The method Unity would call: declared on the type or a script base class.</summary>
        internal static MethodInfo Find(Type type, string name, Type[] parameters)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (var t = type; t != null && t != typeof(MonoBehaviour) && t != typeof(Behaviour); t = t.BaseType)
            {
                MethodInfo found = null;
                try
                {
                    found = t.GetMethod(name, flags, null, parameters, null);
                }
                catch (AmbiguousMatchException)
                {
                }
                if (found != null && !found.IsGenericMethodDefinition) return found;
            }
            return null;
        }

        static T Compile<T>(MethodInfo method, Type returnType, params Type[] argumentTypes) where T : Delegate
        {
            if (!RuntimeFeature.IsDynamicCodeSupported)
                return CompileAot<T>(method, argumentTypes);

            var parameters = new ParameterExpression[argumentTypes.Length + 1];
            parameters[0] = Expression.Parameter(typeof(MonoBehaviour));
            for (int i = 0; i < argumentTypes.Length; i++)
                parameters[i + 1] = Expression.Parameter(argumentTypes[i]);
            var receiver = Expression.Convert(parameters[0], method.DeclaringType);
            IEnumerable<Expression> arguments = parameters.Skip(1);

            Type scriptReturnType = method.ReturnType;
            Expression call;
            // These return types need special delegate signatures. Keep the direct call
            // so a discarded result cannot make the script's message registration fail.
            if (scriptReturnType == returnType || scriptReturnType.IsByRef || scriptReturnType.IsPointer
                || scriptReturnType.IsFunctionPointer || scriptReturnType.IsByRefLike)
            {
                call = Expression.Call(receiver, method, arguments);
            }
            else
            {
                // Adapting the result needs the wrapper's frame after the call. Invoke a cached
                // open delegate here so the JIT cannot inline the script into the wrapper.
                var signature = new Type[parameters.Length + 1];
                signature[0] = method.DeclaringType;
                argumentTypes.CopyTo(signature, 1);
                signature[^1] = scriptReturnType;
                var callback = method.CreateDelegate(Expression.GetDelegateType(signature));
                call = Expression.Invoke(Expression.Constant(callback), arguments.Prepend(receiver));
            }

            if (returnType != typeof(void) && scriptReturnType != returnType)
                call = Expression.Convert(call, returnType);
            return Expression.Lambda<T>(call, tailCall: true, parameters: parameters).Compile();
        }

        static object InvokeUnwrapping(MethodInfo method, object target, object[] args)
        {
            try
            {
                return method.Invoke(target, args);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }

        static T CompileAot<T>(MethodInfo method, Type[] argumentTypes) where T : Delegate
        {
            if (typeof(T) == typeof(Action<MonoBehaviour>))
            {
                Action<MonoBehaviour> del = b => InvokeUnwrapping(method, b, null);
                return (T)(Delegate)del;
            }
            if (typeof(T) == typeof(Func<MonoBehaviour, IEnumerator>))
            {
                Func<MonoBehaviour, IEnumerator> del = b => (IEnumerator)InvokeUnwrapping(method, b, null);
                return (T)(Delegate)del;
            }
            if (typeof(T) == typeof(Action<MonoBehaviour, bool>))
            {
                Action<MonoBehaviour, bool> del = (b, v) => InvokeUnwrapping(method, b, new object[] { v });
                return (T)(Delegate)del;
            }
            if (typeof(T) == typeof(Action<MonoBehaviour, RenderTexture, RenderTexture>))
            {
                Action<MonoBehaviour, RenderTexture, RenderTexture> del =
                    (b, src, dst) => InvokeUnwrapping(method, b, new object[] { src, dst });
                return (T)(Delegate)del;
            }
            throw new NotSupportedException($"Unsupported AOT script message delegate {typeof(T)} ({argumentTypes.Length} args)");
        }
    }

    /// <summary>SendMessage, BroadcastMessage and string-named calls (Invoke, StartCoroutine(string)).</summary>
    internal static class Messaging
    {
        readonly struct CachedMethod
        {
            internal readonly MethodInfo Method;
            internal readonly Type ParamType;
            internal readonly bool HasParam;
            internal readonly bool ReturnsEnumerator;

            internal CachedMethod(MethodInfo method, Type paramType, bool hasParam)
            {
                Method = method;
                ParamType = paramType;
                HasParam = hasParam;
                ReturnsEnumerator = typeof(IEnumerator).IsAssignableFrom(method.ReturnType);
            }
        }

        static readonly ConcurrentDictionary<(Type, string), CachedMethod[]> s_Methods = new ConcurrentDictionary<(Type, string), CachedMethod[]>();

        static CachedMethod[] Methods(Type type, string name) =>
            s_Methods.GetOrAdd((type, name), key =>
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                List<CachedMethod> list = null;
                for (var t = key.Item1; t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                {
                    var methods = t.GetMethods(flags);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        var m = methods[i];
                        if (m.Name != key.Item2 || m.IsGenericMethodDefinition) continue;
                        var p = m.GetParameters();
                        if (p.Length <= 1)
                            (list ??= new List<CachedMethod>(2)).Add(new CachedMethod(m, p.Length == 1 ? p[0].ParameterType : null, p.Length == 1));
                    }
                }
                return list == null ? Array.Empty<CachedMethod>() : list.ToArray();
            });

        /// <summary>Calls the method on every enabled-or-not MonoBehaviour of the GameObject; an
        /// inactive object gets nothing unless <paramref name="includeInactive"/> is set
        /// (measured: tests/projects/messages, tests/projects/particlecollisioncache).</summary>
        internal static void Send(GameObject go, string methodName, object value, SendMessageOptions options, out bool received, bool includeInactive = false)
        {
            received = false;
            if (go == null || go.m_Destroyed) return;
            if (includeInactive || go.activeInHierarchy)
            {
                var comps = go.m_Components;
                bool hasMb = false;
                for (int i = 0; i < comps.Count; i++)
                {
                    if (!comps[i].m_Destroyed && comps[i] is MonoBehaviour)
                    {
                        hasMb = true;
                        break;
                    }
                }
                if (hasMb)
                {
                    using var lease = UnityEngine.Pool.ListPool<MonoBehaviour>.Get(out var snapshot);
                    for (int i = 0; i < comps.Count; i++)
                        if (!comps[i].m_Destroyed && comps[i] is MonoBehaviour mb) snapshot.Add(mb);
                    for (int i = 0; i < snapshot.Count; i++)
                    {
                        var mb = snapshot[i];
                        if (mb.m_Destroyed) continue;
                        if (TryCall(mb, methodName, value, out _)) received = true;
                    }
                }
            }
            if (!received && options == SendMessageOptions.RequireReceiver)
                Debug.LogError($"SendMessage {methodName} has no receiver!", go);
        }

        internal static void Broadcast(GameObject go, string methodName, object value, SendMessageOptions options)
        {
            bool any = false;
            using var lease = UnityEngine.Pool.ListPool<GameObject>.Get(out var targets);
            CollectDescendants(go.m_Transform, targets);
            for (int i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                if (!target.ActiveInHierarchyNoThrow) continue;
                Send(target, methodName, value, SendMessageOptions.DontRequireReceiver, out var received);
                any |= received;
            }
            if (!any && options == SendMessageOptions.RequireReceiver)
                Debug.LogError($"BroadcastMessage {methodName} has no receiver!", go);
        }

        static void CollectDescendants(Transform root, List<GameObject> into)
        {
            into.Add(root.m_GameObject);
            var children = root.m_Children;
            for (int i = 0; i < children.Count; i++)
                CollectDescendants(children[i], into);
        }

        static readonly ConcurrentDictionary<(Type, string), Action<MonoBehaviour>> s_Fast = new ConcurrentDictionary<(Type, string), Action<MonoBehaviour>>();

        internal static void ClearCaches()
        {
            s_Fast.Clear();
            s_Methods.Clear();
        }

        /// <summary>A parameterless engine message (OnRectTransformDimensionsChange, ...) to the
        /// scripts of one GameObject, through cached compiled calls.</summary>
        internal static void SendFast(GameObject go, string methodName)
        {
            var components = go.m_Components;
            for (int i = 0; i < components.Count; i++)
            {
                if (!(components[i] is MonoBehaviour mb) || mb.m_Destroyed) continue;
                var call = s_Fast.GetOrAdd((mb.GetType(), methodName), key =>
                {
                    var method = ScriptMessages.Find(key.Item1, key.Item2, Type.EmptyTypes);
                    if (method == null) return null;
                    if (!RuntimeFeature.IsDynamicCodeSupported)
                    {
                        return b =>
                        {
                            try { method.Invoke(b, null); }
                            catch (TargetInvocationException e) when (e.InnerException != null)
                            {
                                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                            }
                        };
                    }
                    var target = System.Linq.Expressions.Expression.Parameter(typeof(MonoBehaviour));
                    var body = System.Linq.Expressions.Expression.Call(System.Linq.Expressions.Expression.Convert(target, method.DeclaringType), method);
                    return System.Linq.Expressions.Expression.Lambda<Action<MonoBehaviour>>(body, target).Compile();
                });
                if (call == null) continue;
                try { call(mb); }
                catch (Exception e) { Debug.LogException(e, mb); }
            }
        }

        /// <summary>Sends a parameterless message to every component of a hierarchy.</summary>
        /// <summary>OnCanvasHierarchyChanged to a canvas's object and everything below it, as the
        /// Editor sends it when a canvas is added, enabled, disabled or destroyed or its
        /// overrideSorting changes (measured, 6000.0); only behaviours already awake get it.</summary>
        internal static void SendCanvasHierarchyChanged(Transform root)
        {
            if (root == null || !root.m_GameObject.activeInHierarchy) return;
            using var lease = UnityEngine.Pool.ListPool<GameObject>.Get(out var targets);
            CollectDescendants(root, targets);
            for (int i = 0; i < targets.Count; i++)
            {
                var go = targets[i];
                if (!go.ActiveInHierarchyNoThrow) continue;
                var comps = go.m_Components;
                bool unawake = false;
                for (int j = 0; j < comps.Count; j++)
                {
                    if (comps[j] is MonoBehaviour mb && !mb.m_DidAwake)
                    {
                        unawake = true;
                        break;
                    }
                }
                if (!unawake) SendFast(go, "OnCanvasHierarchyChanged");
            }
        }

        internal static void SendToHierarchy(Transform root, string methodName)
        {
            using var lease = UnityEngine.Pool.ListPool<GameObject>.Get(out var targets);
            CollectDescendants(root, targets);
            for (int i = 0; i < targets.Count; i++)
                SendFast(targets[i], methodName);
        }

        internal static bool TryCall(MonoBehaviour target, string methodName, object value, out object result)
        {
            result = null;
            var methods = Methods(target.GetType(), methodName);
            if (methods.Length == 0) return false;
            int chosenIndex = -1;
            for (int i = 0; i < methods.Length; i++)
            {
                ref readonly var m = ref methods[i];
                if (value == null && !m.HasParam) { chosenIndex = i; break; }
                if (m.HasParam && (value == null ? !m.ParamType.IsValueType : m.ParamType.IsInstanceOfType(value)))
                {
                    chosenIndex = i;
                    if (value != null) break;
                }
            }
            if (chosenIndex < 0)
            {
                // Unity calls a parameterless overload even when a value was sent.
                for (int i = 0; i < methods.Length; i++)
                    if (!methods[i].HasParam) { chosenIndex = i; break; }
            }
            if (chosenIndex < 0) return false;
            ref readonly var chosen = ref methods[chosenIndex];
            try
            {
                result = chosen.Method.Invoke(target, chosen.HasParam ? new[] { value } : null);
            }
            catch (TargetInvocationException e)
            {
                Debug.LogException(e.InnerException ?? e, target);
            }
            if (result is IEnumerator routine && target.IsActiveAndEnabledNoThrow)
                Coroutines.Start(target, routine, methodName);
            return true;
        }

        internal static IEnumerator InvokeForEnumerator(MonoBehaviour target, string methodName, object value)
        {
            var methods = Methods(target.GetType(), methodName);
            for (int i = 0; i < methods.Length; i++)
            {
                ref readonly var m = ref methods[i];
                if (!m.ReturnsEnumerator) continue;
                try
                {
                    if (!m.HasParam) return (IEnumerator)m.Method.Invoke(target, null);
                    return (IEnumerator)m.Method.Invoke(target, new[] { value });
                }
                catch (TargetInvocationException e)
                {
                    Debug.LogException(e.InnerException ?? e, target);
                    return null;
                }
            }
            return null;
        }
    }
}
