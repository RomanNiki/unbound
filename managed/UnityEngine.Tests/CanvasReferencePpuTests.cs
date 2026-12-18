using Xunit;

namespace UnityEngine.Tests
{
    public class CanvasReferencePpuTests
    {
        [Fact]
        public void NestedCanvasDelegatesReferencePixelsPerUnitToRootCanvas()
        {
            var rootGo = new GameObject("RootCanvas");
            var childGo = new GameObject("NestedCanvas");
            try
            {
                var root = rootGo.AddComponent<Canvas>();
                childGo.transform.SetParent(rootGo.transform, false);
                var nested = childGo.AddComponent<Canvas>();

                Assert.True(root.isRootCanvas);
                Assert.False(nested.isRootCanvas);
                Assert.Equal(100f, root.referencePixelsPerUnit);
                Assert.Equal(100f, nested.referencePixelsPerUnit);

                root.referencePixelsPerUnit = 200f;
                Assert.Equal(200f, nested.referencePixelsPerUnit);

                nested.referencePixelsPerUnit = 150f;
                Assert.Equal(150f, root.referencePixelsPerUnit);
                Assert.Equal(150f, nested.referencePixelsPerUnit);

                // Values below 1e-4 clamp to 1e-4 on the root canvas.
                nested.referencePixelsPerUnit = 0f;
                Assert.Equal(1e-4f, root.referencePixelsPerUnit);
                Assert.Equal(1e-4f, nested.referencePixelsPerUnit);

                nested.referencePixelsPerUnit = -10f;
                Assert.Equal(1e-4f, root.referencePixelsPerUnit);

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
