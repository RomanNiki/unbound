using Unbound.Runtime;

namespace UnityEngine.Rendering
{
    [global::UnityEngine.Rendering.@RayTracingShaderHelpURLAttribute]
    public sealed partial class RayTracingShader : Object
    {
        RayTracingShader() { }

        internal static RayTracingShader Create(string name)
        {
            using (ObjectRegistry.AsAssets())
                return new RayTracingShader { m_Name = name, IsPersistentAsset = true };
        }
    }
}
