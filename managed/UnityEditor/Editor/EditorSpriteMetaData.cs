using UnityEngine;

namespace UnityEditor
{
    /// <summary>Editor's metadata for a single sprite slice in a sprite sheet
    /// (matches Unity 6000.0.71f1, <c>tests/projects/terrainpaintcontext</c>).</summary>
    public partial struct SpriteMetaData
    {
        public string name;
        public Rect rect;
        public int alignment;
        public Vector2 pivot;
        public Vector4 border;
        internal string customData;
    }
}
