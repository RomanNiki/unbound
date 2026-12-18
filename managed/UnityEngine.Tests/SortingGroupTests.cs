using System.Collections.Generic;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    public class SortingGroupTests
    {
        static FrameBuilder.DrawItem Draw(string name, int order, float distance, params FrameBuilder.SortLevel[] groups) => new FrameBuilder.DrawItem
        {
            Queue = 3000,
            SortingOrder = order,
            Distance = distance,
            Sequence = name[0],
            Groups = groups.Length == 0 ? null : groups,
            Color = new Color(name[0], 0, 0, 0),
        };

        static FrameBuilder.SortLevel Group(int id, int order, float distance) =>
            new FrameBuilder.SortLevel { Id = id, SortingOrder = order, Distance = distance };

        static string Order(List<FrameBuilder.DrawItem> items)
        {
            FrameBuilder.SortForCamera(items);
            var s = "";
            foreach (var item in items) s += (char)item.Color.r;
            return s;
        }

        /// <summary>A renderer's groups, outermost first: a group at the root, one between it and
        /// the renderer, a disabled one skipped; the renderer's enclosing group is the nearest.</summary>
        [Fact]
        public void TheGroupsAboveARendererEndAtTheRoot()
        {
            var root = new GameObject("root");
            var middle = new GameObject("middle");
            var disabled = new GameObject("disabled");
            var leaf = new GameObject("leaf");
            middle.transform.SetParent(root.transform);
            disabled.transform.SetParent(middle.transform);
            leaf.transform.SetParent(disabled.transform);
            var outer = root.AddComponent<UnityEngine.Rendering.SortingGroup>();
            var inner = middle.AddComponent<UnityEngine.Rendering.SortingGroup>();
            disabled.AddComponent<UnityEngine.Rendering.SortingGroup>().enabled = false;
            var renderer = leaf.AddComponent<MeshRenderer>();
            try
            {
                var groups = FrameBuilder.GroupsOf(renderer, new FrameBuilder.CameraContext());
                Assert.Equal(new[] { outer.GetInstanceID(), inner.GetInstanceID() }, System.Array.ConvertAll(groups, g => g.Id));
                Assert.Same(inner, UnityEngine.Rendering.SortingGroup.Enclosing(renderer));
                inner.enabled = false;
                Assert.Same(outer, UnityEngine.Rendering.SortingGroup.Enclosing(renderer));
                outer.enabled = false;
                Assert.Null(UnityEngine.Rendering.SortingGroup.Enclosing(renderer));
                Assert.Null(FrameBuilder.GroupsOf(renderer, new FrameBuilder.CameraContext()));
            }
            finally
            {
                Object.DestroyImmediate(root);
            }
        }

        /// <summary>A layer range takes a renderer by its outermost sorting group's layer (up to
        /// one sorting at the root), else its own (tests/projects/sortinggroup2d).</summary>
        [Fact]
        public void ALayerRangeTakesARendererByItsOutermostGroupsLayer()
        {
            var root = new GameObject("root");
            var middle = new GameObject("middle");
            var leaf = new GameObject("leaf");
            middle.transform.SetParent(root.transform);
            leaf.transform.SetParent(middle.transform);
            var renderer = leaf.AddComponent<SpriteRenderer>();
            try
            {
                Assert.Equal(renderer.sortingLayerID, FrameBuilder.FilteredLayerId(renderer));
                var inner = middle.AddComponent<UnityEngine.Rendering.SortingGroup>();
                inner.m_SortingLayerID = 101;
                Assert.Equal(101, FrameBuilder.FilteredLayerId(renderer));
                var outer = root.AddComponent<UnityEngine.Rendering.SortingGroup>();
                outer.m_SortingLayerID = 202;
                Assert.Equal(202, FrameBuilder.FilteredLayerId(renderer));
                inner.m_SortAtRoot = true;
                Assert.Equal(101, FrameBuilder.FilteredLayerId(renderer));
                inner.m_SortAtRoot = false;
                outer.enabled = false;
                Assert.Equal(101, FrameBuilder.FilteredLayerId(renderer));
            }
            finally
            {
                Object.DestroyImmediate(root);
            }
        }

        [Fact]
        public void AGroupSortsAsOneUnitByItsOwnOrder()
        {
            // Group 1 (order 5) holds a renderer with order -100: it still draws after the free
            // renderer with order 0, because the group's order is what counts outside it.
            var items = new List<FrameBuilder.DrawItem>
            {
                Draw("g", -100, 1f, Group(1, 5, 1f)),
                Draw("f", 0, 1f),
            };
            Assert.Equal("fg", Order(items));
        }

        [Fact]
        public void InsideAGroupRenderersSortAmongThemselves()
        {
            var items = new List<FrameBuilder.DrawItem>
            {
                Draw("b", 2, 1f, Group(1, 0, 5f)),
                Draw("a", 1, 1f, Group(1, 0, 5f)),
                Draw("x", 1, 1f, Group(2, 0, 9f)),
            };
            // Group 2 is farther: drawn first. Inside group 1, order 1 before order 2.
            Assert.Equal("xab", Order(items));
        }

        [Fact]
        public void BuiltinOpaqueSortHonorsQuantizedDistanceAndNoDistanceSort()
        {
            Shader earlyShader, lateShader;
            using (ObjectRegistry.AsAssets())
            {
                earlyShader = Shader.Create("Test/EarlyOpaque", 2000);
                lateShader = Shader.Create("Test/LateOpaque", 2000);
            }
            Assert.True(earlyShader.GetInstanceID() < lateShader.GetInstanceID());
            var earlyMat = new Material(earlyShader) { renderQueue = 2000 };
            var lateMat = new Material(lateShader) { renderQueue = 2000 };
            try
            {
                // Same quantized distance bucket (12.66^2 vs 12.96^2): FrontToBack breaks ties by
                // shader/state, so earlyShader draws before lateShader even though lateShader is closer.
                var sameBucket = new List<FrameBuilder.DrawItem>
                {
                    new FrameBuilder.DrawItem { Queue = 2000, Distance = 160.27f, Material = lateMat, Sequence = 1, Color = new Color('L', 0, 0, 0) },
                    new FrameBuilder.DrawItem { Queue = 2000, Distance = 167.96f, Material = earlyMat, Sequence = 2, Color = new Color('E', 0, 0, 0) },
                };
                FrameBuilder.SortForCamera(sameBucket, UnityEngine.Rendering.OpaqueSortMode.FrontToBack);
                Assert.Equal('E', (char)sameBucket[0].Color.r);
                Assert.Equal('L', (char)sameBucket[1].Color.r);

                // Control: different quantized distance buckets (5^2 vs 500^2): FrontToBack draws
                // closer bucket first, whereas NoDistanceSort ignores distance and draws earlyShader first.
                var diffBucketFtb = new List<FrameBuilder.DrawItem>
                {
                    new FrameBuilder.DrawItem { Queue = 2000, Distance = 25f, Material = lateMat, Sequence = 1, Color = new Color('L', 0, 0, 0) },
                    new FrameBuilder.DrawItem { Queue = 2000, Distance = 250000f, Material = earlyMat, Sequence = 2, Color = new Color('E', 0, 0, 0) },
                };
                FrameBuilder.SortForCamera(diffBucketFtb, UnityEngine.Rendering.OpaqueSortMode.FrontToBack);
                Assert.Equal('L', (char)diffBucketFtb[0].Color.r);
                Assert.Equal('E', (char)diffBucketFtb[1].Color.r);

                var diffBucketNoDist = new List<FrameBuilder.DrawItem>
                {
                    new FrameBuilder.DrawItem { Queue = 2000, Distance = 25f, Material = lateMat, Sequence = 1, Color = new Color('L', 0, 0, 0) },
                    new FrameBuilder.DrawItem { Queue = 2000, Distance = 250000f, Material = earlyMat, Sequence = 2, Color = new Color('E', 0, 0, 0) },
                };
                FrameBuilder.SortForCamera(diffBucketNoDist, UnityEngine.Rendering.OpaqueSortMode.NoDistanceSort);
                Assert.Equal('E', (char)diffBucketNoDist[0].Color.r);
                Assert.Equal('L', (char)diffBucketNoDist[1].Color.r);

                Assert.Equal(RenderWorldNative.SortModeBuiltinCamera, FrameBuilder.BuiltinCameraSortCriteria(UnityEngine.Rendering.OpaqueSortMode.Default));
                Assert.Equal(RenderWorldNative.SortModeBuiltinCamera, FrameBuilder.BuiltinCameraSortCriteria(UnityEngine.Rendering.OpaqueSortMode.FrontToBack));
                Assert.Equal(
                    RenderWorldNative.SortModeBuiltinCamera | RenderWorldNative.SortModeBuiltinNoDistanceSort,
                    FrameBuilder.BuiltinCameraSortCriteria(UnityEngine.Rendering.OpaqueSortMode.NoDistanceSort));
            }
            finally
            {
                Object.DestroyImmediate(earlyMat);
                Object.DestroyImmediate(lateMat);
                Object.DestroyImmediate(earlyShader);
                Object.DestroyImmediate(lateShader);
            }
        }

        [Fact]
        public void BuiltinOpaqueGrabPassSortsAfterNonGrabInSameQueue()
        {
            Shader grabShader, plainShader;
            using (ObjectRegistry.AsAssets())
            {
                grabShader = Shader.Create("Test/GrabOpaque", 2000);
                plainShader = Shader.Create("Test/PlainOpaque", 2000);
            }
            var grabMat = new Material(grabShader) { renderQueue = 2000 };
            var plainMatQ2000 = new Material(plainShader) { renderQueue = 2000 };
            var plainMatQ2001 = new Material(plainShader) { renderQueue = 2001 };
            try
            {
                ShaderPassInfo.ResetForTests();
                ShaderPassInfo.s_CallForTests = req =>
                {
                    bool isGrab = req.Contains("Test/GrabOpaque", System.StringComparison.Ordinal);
                    return isGrab
                        ? "{\"shader\":\"Test/GrabOpaque\",\"found\":true,\"known\":true,\"has_grab_pass\":true,\"tags\":{},\"passes\":[]}"
                        : "{\"shader\":\"Test/PlainOpaque\",\"found\":true,\"known\":true,\"has_grab_pass\":false,\"tags\":{},\"passes\":[]}";
                };

                foreach (var mode in new[]
                {
                    UnityEngine.Rendering.OpaqueSortMode.FrontToBack,
                    UnityEngine.Rendering.OpaqueSortMode.NoDistanceSort,
                })
                {
                    // GrabPass draw is closer, lower shader ID, and earlier sequence than plain
                    // queue-2000 draw; it must still sort after plain q=2000 and before plain q=2001.
                    var items = new List<FrameBuilder.DrawItem>
                    {
                        new FrameBuilder.DrawItem { Queue = 2000, Distance = 3f, Material = grabMat, Sequence = 1, Color = new Color('G', 0, 0, 0) },
                        new FrameBuilder.DrawItem { Queue = 2001, Distance = 4f, Material = plainMatQ2001, Sequence = 2, Color = new Color('N', 0, 0, 0) },
                        new FrameBuilder.DrawItem { Queue = 2000, Distance = 5f, Material = plainMatQ2000, Sequence = 3, Color = new Color('P', 0, 0, 0) },
                    };
                    FrameBuilder.SortForCamera(items, mode);
                    Assert.Equal('P', (char)items[0].Color.r);
                    Assert.Equal('G', (char)items[1].Color.r);
                    Assert.Equal('N', (char)items[2].Color.r);
                }
            }
            finally
            {
                ShaderPassInfo.ResetForTests();
                Object.DestroyImmediate(grabMat);
                Object.DestroyImmediate(plainMatQ2000);
                Object.DestroyImmediate(plainMatQ2001);
                Object.DestroyImmediate(grabShader);
                Object.DestroyImmediate(plainShader);
            }
        }
    }
}
