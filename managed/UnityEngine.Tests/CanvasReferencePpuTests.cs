using Xunit;

namespace UnityEngine.Tests
{
    public class CanvasReferencePpuTests
    {
        sealed class DimensionsChangeListener : MonoBehaviour
        {
            public int Count;
            void OnRectTransformDimensionsChange() => Count++;
        }

        [Fact]
        public void NestedCanvasDelegatesReferencePixelsPerUnitToRootCanvas()
        {
            var rootGo = new GameObject("RootCanvas");
            var childGo = new GameObject("NestedCanvas");
            try
            {
                var rootListener = rootGo.AddComponent<DimensionsChangeListener>();
                var root = rootGo.AddComponent<Canvas>();
                childGo.transform.SetParent(rootGo.transform, false);
                var childListener = childGo.AddComponent<DimensionsChangeListener>();
                var nested = childGo.AddComponent<Canvas>();

                Assert.True(root.isRootCanvas);
                Assert.False(nested.isRootCanvas);
                Assert.Equal(100f, root.referencePixelsPerUnit);
                Assert.Equal(100f, nested.referencePixelsPerUnit);

                rootListener.Count = 0;
                childListener.Count = 0;
                root.referencePixelsPerUnit = 200f;
                Assert.Equal(200f, nested.referencePixelsPerUnit);
                Assert.Equal(1, rootListener.Count);
                Assert.Equal(0, childListener.Count);

                rootListener.Count = 0;
                childListener.Count = 0;
                nested.referencePixelsPerUnit = 150f;
                Assert.Equal(150f, root.referencePixelsPerUnit);
                Assert.Equal(150f, nested.referencePixelsPerUnit);
                Assert.Equal(1, rootListener.Count);
                Assert.Equal(0, childListener.Count);

                // Setting the same value does not re-fire OnRectTransformDimensionsChange.
                rootListener.Count = 0;
                nested.referencePixelsPerUnit = 150f;
                Assert.Equal(0, rootListener.Count);

                // Values below 1e-4 clamp to 1e-4 on the root canvas; re-clamping to the same value is a no-op.
                rootListener.Count = 0;
                nested.referencePixelsPerUnit = 0f;
                Assert.Equal(1e-4f, root.referencePixelsPerUnit);
                Assert.Equal(1e-4f, nested.referencePixelsPerUnit);
                Assert.Equal(1, rootListener.Count);

                rootListener.Count = 0;
                nested.referencePixelsPerUnit = -10f;
                Assert.Equal(1e-4f, root.referencePixelsPerUnit);
                Assert.Equal(0, rootListener.Count);

                // NaN is preserved and notifies root dimensions changed (matches Unity 6000.0.71f1).
                rootListener.Count = 0;
                nested.referencePixelsPerUnit = float.NaN;
                Assert.True(float.IsNaN(root.referencePixelsPerUnit));
                Assert.True(float.IsNaN(nested.referencePixelsPerUnit));
                Assert.Equal(1, rootListener.Count);

                // Detaching promotes the nested canvas to its own root with its own field.
                childGo.transform.SetParent(null, false);
                Assert.True(nested.isRootCanvas);
                Assert.Equal(100f, nested.referencePixelsPerUnit);
            }
            finally
            {
                Object.DestroyImmediate(childGo);
                Object.DestroyImmediate(rootGo);
            }
        }
    }
}
