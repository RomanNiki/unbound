using System;

namespace UnityEditor
{
    internal static partial class EnumDataUtility
    {
        internal static UnityEngine.EnumData GetCachedEnumData(Type enumType, bool excludeObsolete = true) =>
            UnityEngine.EnumDataUtility.GetCachedEnumData(
                enumType,
                excludeObsolete ? UnityEngine.EnumDataUtility.CachedType.ExcludeObsolete : UnityEngine.EnumDataUtility.CachedType.IncludeObsoleteExceptErrors,
                ObjectNames.NicifyVariableName);

        internal static UnityEngine.EnumData GetCachedEnumData(Type enumType, UnityEngine.EnumDataUtility.CachedType cachedType) =>
            UnityEngine.EnumDataUtility.GetCachedEnumData(enumType, cachedType, ObjectNames.NicifyVariableName);

        internal static int EnumFlagsToInt(UnityEngine.EnumData enumData, Enum enumValue) =>
            UnityEngine.EnumDataUtility.EnumFlagsToInt(enumData, enumValue);

        internal static Enum IntToEnumFlags(Type enumType, int value) =>
            UnityEngine.EnumDataUtility.IntToEnumFlags(enumType, value);
    }
}
