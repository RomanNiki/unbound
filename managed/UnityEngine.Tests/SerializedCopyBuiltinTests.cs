using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    public class BuiltinFields : MonoBehaviour
    {
        public AnimationCurve curve;
        public Gradient gradient;
        public RectOffset offset;
    }

    public class SerializedCopyBuiltinTests
    {
        sealed class AotSampleAsset : ScriptableObject
        {
            public int count = 7;
            public string label = "default";
        }

        sealed class AotNoDefaultCtorScript : ScriptableObject
        {
            public int value = 99;
            public AotNoDefaultCtorScript(int x) { value = x; }
        }

        [Serializable]
        struct AotMixedStruct
        {
            public int serialized;
            [NonSerialized] public int transient;
            public string text;
        }

        [Serializable]
        sealed class AotNestedPayload
        {
            public int number = 11;
            public string name;
            public List<int> items;
            public AotMixedStruct mixed;
            public Object targetRef;
        }

        /// <summary>A new component's null curve stays null; its Instantiate copy has an empty one
        /// (6000.0.71f1, tests/projects/particlecurves fields/fresh and fields/freshclone), as after
        /// loading. Gradient and RectOffset are not measured here; they follow the same rule as
        /// when they are loaded.</summary>
        [Fact]
        public void InstantiateGivesNullBuiltinFieldsEmptyValues()
        {
            var go = new GameObject("builtins");
            GameObject copy = null;
            try
            {
                var fields = go.AddComponent<BuiltinFields>();
                Assert.Null(fields.curve);
                copy = Object.Instantiate(go);
                var cloned = copy.GetComponent<BuiltinFields>();
                Assert.NotNull(cloned.curve);
                Assert.Equal(0, cloned.curve.length);
                Assert.NotNull(cloned.gradient);
                Assert.NotNull(cloned.offset);
                Assert.Null(fields.curve);
            }
            finally
            {
                Object.DestroyImmediate(go);
                if (copy != null) Object.DestroyImmediate(copy);
            }
        }

        [Fact]
        public void ReflectionFallbacksWorkWithoutDynamicCode()
        {
            // ObjectConstruction reflection fallback invokes own parameterless ctor and base ctor cleanly.
            var ownCtor = typeof(AotSampleAsset).GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            Assert.NotNull(ownCtor);
            var invokeOwn = ObjectConstruction.BuildConstructorInvoker(typeof(AotSampleAsset), ownCtor, useDynamicCode: false);
            var asset = (AotSampleAsset)RuntimeHelpers.GetUninitializedObject(typeof(AotSampleAsset));
            invokeOwn(asset);
            Assert.Equal(7, asset.count);
            Assert.Equal("default", asset.label);

            var baseCtor = typeof(ScriptableObject).GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            Assert.NotNull(baseCtor);
            var invokeBase = ObjectConstruction.BuildConstructorInvoker(typeof(AotNoDefaultCtorScript), baseCtor, useDynamicCode: false);
            var noDefault = (AotNoDefaultCtorScript)RuntimeHelpers.GetUninitializedObject(typeof(AotNoDefaultCtorScript));
            invokeBase(noDefault);
            Assert.Equal(0, noDefault.value);

            // SerializationRules.BuildFactory reflection fallback constructs classes and value types.
            var classFactory = SerializationRules.BuildFactory(typeof(AotNestedPayload), useDynamicCode: false);
            var createdClass = Assert.IsType<AotNestedPayload>(classFactory());
            Assert.Equal(11, createdClass.number);

            var structFactory = SerializationRules.BuildFactory(typeof(AotMixedStruct), useDynamicCode: false);
            var createdStruct = Assert.IsType<AotMixedStruct>(structFactory());
            Assert.Equal(0, createdStruct.serialized);

            // SerializedCopier reflection plan deep-copies fields, remaps Unity objects, and preserves non-serialized struct fields.
            var goA = new GameObject("A");
            var goB = new GameObject("B");
            try
            {
                var src = new AotNestedPayload
                {
                    number = 42,
                    name = null,
                    items = new List<int> { 1, 2, 3 },
                    mixed = new AotMixedStruct { serialized = 5, transient = 100, text = "hi" },
                    targetRef = goA,
                };
                var dst = new AotNestedPayload
                {
                    mixed = new AotMixedStruct { serialized = 0, transient = 777, text = "old" },
                };
                var plan = SerializedCopier.BuildPlan(typeof(AotNestedPayload), guiStatePayload: false, useDynamicCode: false);
                var copier = new SerializedCopier(goA, goB);
                plan(src, dst, copier);

                Assert.Equal(42, dst.number);
                Assert.Equal("", dst.name);
                Assert.Equal(new[] { 1, 2, 3 }, dst.items);
                Assert.NotSame(src.items, dst.items);
                Assert.Equal(5, dst.mixed.serialized);
                Assert.Equal(777, dst.mixed.transient);
                Assert.Equal("hi", dst.mixed.text);
                Assert.Same(goB, dst.targetRef);
            }
            finally
            {
                Object.DestroyImmediate(goA);
                Object.DestroyImmediate(goB);
            }
        }
    }
}
