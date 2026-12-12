using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// Shared runtime storage for PlayerSettings preloaded assets so mobile/standalone hosts,
    /// <see cref="PlayerLoopDriver"/>, and <c>UnityEditor.PlayerSettings</c> share the exact same
    /// backing list and cache without coupling <c>UnityEngine.CoreModule</c> to <c>UnityEditor</c>.
    /// </summary>
    internal static class PreloadedAssets
    {
        internal static readonly List<(string Guid, long FileId)> Refs = new List<(string, long)>();
        internal static Object[] Loaded;

        internal static void ClearCache() => Loaded = null;
    }
}
