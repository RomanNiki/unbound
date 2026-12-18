using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Unbound.Runtime;
using UnityEngine.Experimental.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>Built-in pipeline forward/deferred light lookup textures: the 1024x1 16-bit
    /// attenuation LUT and the default spot-light cookie (tests/projects/lighting
    /// `textures_point`, `textures_spot`, `point_range`, `spot`, `shadow_spot`).</summary>
    public sealed class ForwardLightTexturesTests
    {
        sealed class CapturingLogHandler : ILogHandler
        {
            readonly ILogHandler m_Inner;
            public readonly List<(LogType Type, string Message)> Logs = new List<(LogType, string)>();

            public CapturingLogHandler(ILogHandler inner) => m_Inner = inner;

            public void LogFormat(LogType logType, Object context, string format, params object[] args)
            {
                Logs.Add((logType, args != null && args.Length > 0 ? string.Format(format, args) : format));
                m_Inner.LogFormat(logType, context, format, args);
            }

            public void LogException(Exception exception, Object context)
            {
                Logs.Add((LogType.Exception, exception.Message));
                m_Inner.LogException(exception, context);
            }
        }

        [Fact]
        public void AttenuationUsesSixteenBitPrecisionAndExactEndpoints()
        {
            var atten = ForwardLights.Attenuation;
            Assert.NotNull(atten);
            Assert.Equal("Attenuation", atten.name);
            Assert.Equal(1024, atten.width);
            Assert.Equal(1, atten.height);
            Assert.Equal(TextureWrapMode.Clamp, atten.wrapMode);
            Assert.Equal(FilterMode.Bilinear, atten.filterMode);
            Assert.Equal(HideFlags.HideAndDontSave, atten.hideFlags);
            Assert.False(atten.isDataSRGB);

            bool hasR16 = SystemInfo.IsFormatSupported(GraphicsFormat.R16_UNorm, GraphicsFormatUsage.Sample | GraphicsFormatUsage.Linear);
            if (hasR16) Assert.Equal(TextureFormat.R16, atten.format);

            var pixels = atten.GetPixels();
            Assert.Equal(1024, pixels.Length);

            // d2 = 0 -> 1.0 exactly.
            Assert.Equal(1f, pixels[0].r, 4);

            // d2 = 512 / 1024 = 0.5 -> 1 / (1 + 12.5) = 1 / 13.5.
            // 16-bit quantization error is <= 1 / 65535 (~1.5e-5), whereas old 8-bit RGBA32 + 0.5-texel
            // shift differed by > 1.5e-3 here.
            float expectedMid = 1f / (1f + 25f * 0.5f);
            Assert.InRange(Mathf.Abs(pixels[512].r - expectedMid), 0f, 1e-4f);

            // Fade zone (d2 >= 0.64): i = 819 -> d2 = 819 / 1024 = 0.7998047.
            float d2Fade = 819f / 1024f;
            float fadeStart = 0.8f * 0.8f;
            float expectedFade = (1f / (1f + 25f * d2Fade)) * (1f - (d2Fade - fadeStart) / (1f - fadeStart));
            Assert.InRange(Mathf.Abs(pixels[819].r - expectedFade), 0f, 1e-4f);

            // Near-zero tail at i = 1022: ~0.000209 (preserved in R16; old 8-bit truncated this to 0).
            if (hasR16) Assert.InRange(pixels[1022].r, 0.00018f, 0.00024f);

            // Final texel i = 1023 is strictly 0.
            Assert.Equal(0f, pixels[1023].r);
        }

        [Fact]
        public void SpotCookieUpgradesPreNativeFallbackAndDestroysOldFallback()
        {
            ForwardLights.ResetSpotCookieForTests();
            Texture2D builtin = null;
            try
            {
                int calls = 0;
                var fallback = ForwardLights.ResolveSpotCookie(false, (out bool registered) =>
                {
                    calls++;
                    registered = true;
                    return null;
                });
                Assert.NotNull(fallback);
                Assert.Equal(0, calls);
                Assert.Equal("Soft", fallback.name);
                Assert.Equal(TextureWrapMode.Clamp, fallback.wrapMode);
                Assert.Equal(FilterMode.Bilinear, fallback.filterMode);
                Assert.Equal(HideFlags.HideAndDontSave, fallback.hideFlags);
                Assert.True(fallback.GetPixel(fallback.width / 2, fallback.height / 2).a > 0.95f);
                Assert.Equal(0f, fallback.GetPixel(0, 0).a);

                // Subsequent headless reads hit the cached fallback without calling the loader.
                Assert.Same(fallback, ForwardLights.ResolveSpotCookie(false, (out bool registered) =>
                {
                    calls++;
                    registered = true;
                    return null;
                }));
                Assert.Equal(0, calls);

                // Once the native host is ready, live resolution replaces and destroys the procedural fallback.
                builtin = new Texture2D(128, 128, TextureFormat.Alpha8, true, true) { name = "Soft" };
                var resolved = ForwardLights.ResolveSpotCookie(true, (out bool registered) =>
                {
                    calls++;
                    registered = true;
                    return builtin;
                });
                Assert.Same(builtin, resolved);
                Assert.Equal(1, calls);
                Assert.True(fallback == null);

                // Subsequent live reads hit the cached built-in texture without re-invoking the loader.
                Assert.Same(builtin, ForwardLights.ResolveSpotCookie(true, (out bool registered) =>
                {
                    calls++;
                    registered = true;
                    return builtin;
                }));
                Assert.Equal(1, calls);
            }
            finally
            {
                ForwardLights.ResetSpotCookieForTests();
                if (builtin != null) Object.DestroyImmediate(builtin);
            }
        }

        [Fact]
        public void SpotCookieLogsOnceAndCachesFallbackWhenMissingFromProfile()
        {
            ForwardLights.ResetSpotCookieForTests();
            var prev = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler(prev);
            Debug.unityLogger.logHandler = capture;
            try
            {
                int calls = 0;
                Texture2D Loader(out bool registered)
                {
                    calls++;
                    registered = false;
                    return null;
                }

                var first = ForwardLights.ResolveSpotCookie(true, Loader);
                var second = ForwardLights.ResolveSpotCookie(true, Loader);
                var third = ForwardLights.ResolveSpotCookie(true, Loader);

                Assert.NotNull(first);
                Assert.Same(first, second);
                Assert.Same(first, third);
                Assert.Equal(1, calls);

                var warnings = capture.Logs.FindAll(l => l.Type == LogType.Warning && l.Message.Contains("Soft.psd", StringComparison.Ordinal));
                Assert.Single(warnings);
                Assert.Contains("not registered", warnings[0].Message, StringComparison.Ordinal);
            }
            finally
            {
                Debug.unityLogger.logHandler = prev;
                ForwardLights.ResetSpotCookieForTests();
            }
        }

        [Fact]
        public void SpotCookieLogsOnceAndCachesFallbackWhenResolveReturnsNull()
        {
            ForwardLights.ResetSpotCookieForTests();
            var prev = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler(prev);
            Debug.unityLogger.logHandler = capture;
            try
            {
                int calls = 0;
                Texture2D Loader(out bool registered)
                {
                    calls++;
                    registered = true;
                    return null;
                }

                var first = ForwardLights.ResolveSpotCookie(true, Loader);
                var second = ForwardLights.ResolveSpotCookie(true, Loader);
                var third = ForwardLights.ResolveSpotCookie(true, Loader);

                Assert.NotNull(first);
                Assert.Same(first, second);
                Assert.Same(first, third);
                Assert.Equal(1, calls);

                var warnings = capture.Logs.FindAll(l => l.Type == LogType.Warning && l.Message.Contains("Soft.psd", StringComparison.Ordinal));
                Assert.Single(warnings);
                Assert.Contains("could not be loaded", warnings[0].Message, StringComparison.Ordinal);
            }
            finally
            {
                Debug.unityLogger.logHandler = prev;
                ForwardLights.ResetSpotCookieForTests();
            }
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public void StandalonePlayerLoadsRadialSoftSpotCookieNotOpaqueWhite(bool isAndroid, bool isIos)
        {
            const long softFileId = 10001;
            var builtinObjects = (IDictionary)typeof(BuiltinObjects)
                .GetField("s_Objects", BindingFlags.NonPublic | BindingFlags.Static)
                .GetValue(null);
            object softCacheKey = (BuiltinShaders.DefaultGuid, softFileId);
            bool hadCachedObj = builtinObjects.Contains(softCacheKey);
            object prevCachedObj = hadCachedObj ? builtinObjects[softCacheKey] : null;

            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            bool prevIos = ProjectInfo.IsIosPlayer;
            bool hadPath = BuiltinResources.DefaultPaths.TryGetValue(("Soft.psd", 28), out long prevPathId);
            bool hadName = BuiltinShaders.DefaultNames.TryGetValue(softFileId, out string prevName);
            bool hadClass = BuiltinObjects.DefaultClasses.TryGetValue(softFileId, out int prevClass);
            ForwardLights.ResetSpotCookieForTests();
            var prevLog = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler(prevLog);
            Debug.unityLogger.logHandler = capture;
            try
            {
                builtinObjects.Remove(softCacheKey);
                ProjectInfo.IsAndroidPlayer = isAndroid;
                ProjectInfo.IsIosPlayer = isIos;
                Assert.True(ProjectInfo.IsStandalonePlayer);

                BuiltinResources.DefaultPaths[("Soft.psd", 28)] = softFileId;
                BuiltinShaders.DefaultNames[softFileId] = "Soft";
                BuiltinObjects.DefaultClasses[softFileId] = 28;

                // Direct built-in texture resolution on standalone players (by name, path, or default fileID,
                // including uppercase GUID and null name).
                var byName = BuiltinSpriteData.LoadTexture(BuiltinShaders.DefaultGuid, softFileId, "Soft");
                var byPath = BuiltinSpriteData.LoadTexture(BuiltinShaders.DefaultGuid, 0, "Soft.psd");
                var byFileId = BuiltinSpriteData.LoadTexture(BuiltinShaders.DefaultGuid, softFileId, "");
                var byUpperGuidNullName = BuiltinSpriteData.LoadTexture(BuiltinShaders.DefaultGuid.ToUpperInvariant(), softFileId, null);
                Assert.NotNull(byName);
                Assert.Same(byName, byPath);
                Assert.Same(byName, byFileId);
                Assert.Same(byName, byUpperGuidNullName);
                Assert.Equal("Soft", byName.name);
                Assert.Equal(TextureWrapMode.Clamp, byName.wrapMode);
                Assert.Equal(FilterMode.Bilinear, byName.filterMode);
                Assert.Equal(HideFlags.None, byName.hideFlags);
                Assert.True(byName.IsPersistentAsset);
                Assert.False(byName.isDataSRGB);
                Assert.True(byName.GetPixel(byName.width / 2, byName.height / 2).a > 0.95f);

                // Every border texel must be strictly transparent so clamped UVs outside the cone stay 0.
                for (int i = 0; i < byName.width; i++)
                {
                    Assert.Equal(0f, byName.GetPixel(i, 0).a);
                    Assert.Equal(0f, byName.GetPixel(i, byName.height - 1).a);
                }
                for (int j = 0; j < byName.height; j++)
                {
                    Assert.Equal(0f, byName.GetPixel(0, j).a);
                    Assert.Equal(0f, byName.GetPixel(byName.width - 1, j).a);
                }

                // End-to-end ForwardLights resolution under nativeReady=true via the real production loader
                // resolves the radial Soft cookie (never the 4x4 opaque white fallback) without fallback warnings.
                var spot = ForwardLights.ResolveSpotCookie(true, ForwardLights.LoadDefaultSpotCookie);
                Assert.Same(byName, spot);
                Assert.Empty(capture.Logs.FindAll(l => l.Type == LogType.Warning && l.Message.Contains("Soft.psd", StringComparison.Ordinal)));

                // Controls: matching fileID under a non-default GUID or null GUID/name must NOT match Soft.psd;
                // ordinary standalone built-in textures still resolve to opaque white, and Default-Particle
                // still resolves to the soft particle disk.
                var wrongGuid = BuiltinSpriteData.LoadTexture(BuiltinShaders.ExtraGuid, softFileId, "Other");
                Assert.NotNull(wrongGuid);
                Assert.NotSame(byName, wrongGuid);
                Assert.Equal(1f, wrongGuid.GetPixel(0, 0).a);

                var nullInputs = BuiltinSpriteData.LoadTexture(null, softFileId, null);
                Assert.NotNull(nullInputs);
                Assert.NotSame(byName, nullInputs);
                Assert.Equal(1f, nullInputs.GetPixel(0, 0).a);

                var uiWhite = BuiltinSpriteData.LoadTexture(BuiltinShaders.ExtraGuid, 10904, "UISprite");
                Assert.NotNull(uiWhite);
                Assert.NotSame(byName, uiWhite);
                Assert.Equal(1f, uiWhite.GetPixel(0, 0).a);

                var particle = BuiltinSpriteData.LoadTexture(BuiltinShaders.ExtraGuid, 10300, "Default-Particle");
                Assert.NotNull(particle);
                Assert.Equal("Default-Particle", particle.name);
                Assert.Equal(0f, particle.GetPixel(0, 0).a);
            }
            finally
            {
                Debug.unityLogger.logHandler = prevLog;
                ForwardLights.ResetSpotCookieForTests();
                if (hadCachedObj) builtinObjects[softCacheKey] = prevCachedObj;
                else builtinObjects.Remove(softCacheKey);
                if (hadPath) BuiltinResources.DefaultPaths[("Soft.psd", 28)] = prevPathId;
                else BuiltinResources.DefaultPaths.Remove(("Soft.psd", 28));
                if (hadName) BuiltinShaders.DefaultNames[softFileId] = prevName;
                else BuiltinShaders.DefaultNames.Remove(softFileId);
                if (hadClass) BuiltinObjects.DefaultClasses[softFileId] = prevClass;
                else BuiltinObjects.DefaultClasses.Remove(softFileId);
                ProjectInfo.IsAndroidPlayer = prevAndroid;
                ProjectInfo.IsIosPlayer = prevIos;
            }
        }
    }
}
