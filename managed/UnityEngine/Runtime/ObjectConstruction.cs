using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    internal static class ObjectConstruction
    {
        [ThreadStatic] static Object t_RequestInstance;
        [ThreadStatic] static bool t_RequestConsumed;

        /// <summary>The loader is constructing an engine object it will read into: the object
        /// wakes once read, not in its constructor.</summary>
        [ThreadStatic] internal static bool Loading;

        sealed class ConstructorPlan
        {
            internal readonly Action<object> RunCtor;
            internal readonly bool IsEngineComponentNonMono;

            internal ConstructorPlan(Action<object> runCtor, bool isEngineComponentNonMono)
            {
                RunCtor = runCtor;
                IsEngineComponentNonMono = isEngineComponentNonMono;
            }
        }

        // Ephemeron table so collectible game AssemblyLoadContexts unload without strong static roots.
        static readonly ConditionalWeakTable<Type, ConstructorPlan> s_Plans = new ConditionalWeakTable<Type, ConstructorPlan>();

        internal static void ClearCache() => s_Plans.Clear();

        internal static bool TakeBacking(Object instance)
        {
            if (t_RequestConsumed || !ReferenceEquals(t_RequestInstance, instance)) return false;
            t_RequestConsumed = true;
            return true;
        }

        const BindingFlags InstanceMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        /// <summary>The constructor the engine runs when it creates an object of a class: the class's
        /// own parameterless one (with its field initializers), else, for a script class whose
        /// constructors all take arguments, the one of the engine class it derives from. Such a
        /// script is created anyway: none of its own constructors or those of script base classes
        /// run, their fields stay at their defaults until deserialization, and nothing is logged
        /// (Unity 6000.0.71f1, tests/projects/gameinterop).</summary>
        static ConstructorInfo EngineConstructor(Type type)
        {
            var own = type.GetConstructor(InstanceMembers, binder: null, Type.EmptyTypes, modifiers: null);
            if (own != null || !typeof(Object).IsAssignableFrom(type)) return own;
            for (var t = type.BaseType; t != null; t = t.BaseType)
                if (EditorHooks.IsEngineOrEditorAssembly(t.Assembly))
                    return t.GetConstructor(InstanceMembers, binder: null, Type.EmptyTypes, modifiers: null);
            return null;
        }

        static ConstructorPlan PlanFor(Type type)
        {
            if (s_Plans.TryGetValue(type, out var plan)) return plan;
            var ctor = EngineConstructor(type)
                ?? throw new MissingMethodException(type.FullName, ".ctor");
            var runCtor = BuildConstructorInvoker(type, ctor, RuntimeFeature.IsDynamicCodeSupported);
            bool isEngineNonMono = typeof(UnityEngine.Component).IsAssignableFrom(type)
                && !typeof(UnityEngine.MonoBehaviour).IsAssignableFrom(type);
            plan = new ConstructorPlan(runCtor, isEngineNonMono);
            s_Plans.AddOrUpdate(type, plan);
            return plan;
        }

        internal static Action<object> BuildConstructorInvoker(Type type, ConstructorInfo ctor, bool useDynamicCode)
        {
            if (useDynamicCode)
            {
                try
                {
                    // Anonymous hosted DynamicMethod (no non-collectible owner Module) stays collectible.
                    var dm = new DynamicMethod(
                        "UnboundCtor_" + type.Name,
                        typeof(void),
                        new[] { typeof(object) },
                        restrictedSkipVisibility: true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, ctor.DeclaringType);
                    il.Emit(OpCodes.Call, ctor);
                    il.Emit(OpCodes.Ret);
                    return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
                }
                catch (PlatformNotSupportedException)
                {
                    // Fall back to reflection on runtimes without Reflection.Emit (e.g., NativeAOT).
                }
            }
            return instance => ctor.Invoke(instance, BindingFlags.DoNotWrapExceptions, binder: null, parameters: null, culture: null);
        }

        /// <summary>An object of a class as the engine creates it (see <see cref="EngineConstructor"/>),
        /// without the uncreated-wrapper association of <see cref="CreateWithBacking"/>.</summary>
        internal static Object Create(Type type)
        {
            var plan = PlanFor(type);
            var instance = (Object)RuntimeHelpers.GetUninitializedObject(type);
            plan.RunCtor(instance);
            return instance;
        }

        /// <summary>Constructs a <see cref="UnityEngine.ScriptableObject"/> on behalf of the
        /// engine (CreateInstance, deserialization, cloning) with backing already associated so the
        /// base constructor does not log the direct-<c>new</c> warning or run callbacks before the
        /// derived constructor body finishes (tests/projects/objectnew). Constructor exceptions
        /// propagate to the caller as in <see cref="Create"/>.</summary>
        internal static Object CreateScriptable(Type type) =>
            CreateBacked(type, catchConstructorException: false, gameObjectName: null);

        internal static Object CreateWithBacking(Type type, string gameObjectName = null) =>
            CreateBacked(type, catchConstructorException: true, gameObjectName);

        static Object CreateBacked(Type type, bool catchConstructorException, string gameObjectName)
        {
            if (!Compat.UncreatedObjectWrappersMeasured)
                return Create(type);
            var plan = PlanFor(type);
            // Associate this exact instance before its field initializers can construct
            // another wrapper, including one of the same type.
            var instance = (Object)RuntimeHelpers.GetUninitializedObject(type);
            var prevInstance = t_RequestInstance;
            var prevConsumed = t_RequestConsumed;
            t_RequestInstance = instance;
            t_RequestConsumed = false;
            try
            {
                if (catchConstructorException)
                {
                    var context = plan.IsEngineComponentNonMono ? null : type;
                    using var construction = MainThreadCheck.Construct(context, gameObjectName);
                    plan.RunCtor(instance);
                }
                else
                {
                    plan.RunCtor(instance);
                }
                return instance;
            }
            catch (Exception error)
            {
                if (!catchConstructorException)
                    throw;
                // A constructor error is reported while the factory retains its object
                // (defaultstate, 6000.0.71f1).
                instance.PreserveCreationIdentity();
                UnityEngine.Debug.LogException(error);
                return instance;
            }
            finally
            {
                t_RequestInstance = prevInstance;
                t_RequestConsumed = prevConsumed;
            }
        }
    }
}
