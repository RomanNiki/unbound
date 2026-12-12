using UnityEngine.Rendering;
using UnityEngine.VFX;

namespace UnityEditor.VFX
{
    /// <summary>Editor VFX expression helper delegating to pure runtime <see cref="Unbound.Runtime.Vfx.VFXExpressionHelper"/>.</summary>
    internal static partial class VFXExpressionHelper
    {
        public static VFXValueType GetTypeOfOperation(VFXExpressionOperation op, int data0, int data1, int data2, int data3) =>
            Unbound.Runtime.Vfx.VFXExpressionHelper.GetTypeOfOperation(op, data0, data1, data2, data3);

        internal static VFXValueType TypeOf(VFXExpressionOperation op, int[] data) =>
            Unbound.Runtime.Vfx.VFXExpressionHelper.TypeOf(op, data);

        internal static int ParentCount(VFXExpressionOperation op) =>
            Unbound.Runtime.Vfx.VFXExpressionHelper.ParentCount(op);

        public static int GetSizeOfType(VFXValueType type) =>
            Unbound.Runtime.Vfx.VFXExpressionHelper.GetSizeOfType(type);

        public static TextureDimension GetTextureDimension(VFXValueType type) =>
            Unbound.Runtime.Vfx.VFXExpressionHelper.GetTextureDimension(type);
    }
}
