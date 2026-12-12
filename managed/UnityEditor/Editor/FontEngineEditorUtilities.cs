using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor.TextCore.LowLevel
{
    /// <summary>
    /// Internal Editor utility toggling CPU readability of a TextCore font atlas texture
    /// (measured on Unity 6000.0.71f1 in <c>tests/projects/textcoreevents</c> <c>fontatlas.*</c>).
    /// Passing a null texture crashes the Unity Editor natively; Unbound safely ignores null.
    /// </summary>
    internal sealed partial class FontEngineEditorUtilities
    {
        public FontEngineEditorUtilities() { }

        internal static void SetAtlasTextureIsReadable(Texture2D texture, bool isReadable)
        {
            if (!Compat.TextCoreAndAnimationEventsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TextCore.LowLevel.FontEngineEditorUtilities.SetAtlasTextureIsReadable");
                return;
            }
            if (texture == null) return;
            texture.SetAtlasReadableInternal(isReadable);
        }
    }
}
