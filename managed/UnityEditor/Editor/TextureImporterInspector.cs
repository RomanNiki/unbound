using System;

namespace UnityEditor
{
    internal partial class TextureImporterInspector : AssetImporters.AssetImporterEditor
    {
        public static string s_DefaultPlatformName = TextureImporterPlatformSettings.DefaultPlatformName;

        [Unbound.Stub]
        public TextureImporterInspector() =>
            Unbound.Runtime.Stubs.NotImplemented("UnityEditor.TextureImporterInspector.ctor");

        internal override void PostSerializedObjectCreation()
        {
            base.PostSerializedObjectCreation();
            // Unity 6000.0 TextureImporterInspector.PostSerializedObjectCreation -> Initialize -> BuildTargetList /
            // CacheSerializedProperties throws NullReferenceException when targets is null/empty or has no
            // valid TextureImporter SerializedObject (measured: defaultstate).
            if (targets == null || targets.Length == 0 || !serializedObject.isValid)
                throw new NullReferenceException("Object reference not set to an instance of an object");
            Unbound.Runtime.Stubs.NotImplemented("UnityEditor.TextureImporterInspector.PostSerializedObjectCreation");
        }
    }
}
