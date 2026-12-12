using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.TextCore.LowLevel;
using UnityEngine;
using UnityEngine.TextCore;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.TextCore.Text;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection(CollectibleContexts.Name)]
    public class TextCoreAndAnimationEventsTests
    {
        [Fact]
        public void FastAction_OrderDedupNullsAndSelfRemovalMatchUnity6000_0()
        {
            using var _rel = TestRelease.Pin(TestRelease.Measured);
            var fa = new FastAction();
            var log = new List<string>();
            Action a = () => log.Add("a");
            Action b = () => log.Add("b");
            fa.Add(a);
            fa.Add(b);
            fa.Add(a);
            fa.Call();
            Assert.Equal(new[] { "a", "b" }, log);

            log.Clear();
            fa.Remove(a);
            fa.Remove(a);
            fa.Call();
            Assert.Equal(new[] { "b" }, log);

            log.Clear();
            fa.Add(a);
            fa.Call();
            Assert.Equal(new[] { "b", "a" }, log);

            Assert.Throws<ArgumentNullException>(() => fa.Add(null));
            Assert.Throws<ArgumentNullException>(() => fa.Remove(null));

            // Self-removal during Call detaches the active LinkedListNode so node.Next is null.
            var fa2 = new FastAction();
            var log2 = new List<string>();
            Action self = null;
            self = () => { log2.Add("self"); fa2.Remove(self); };
            Action next = () => log2.Add("next");
            fa2.Add(self);
            fa2.Add(next);
            fa2.Call();
            Assert.Equal(new[] { "self" }, log2);
            log2.Clear();
            fa2.Call();
            Assert.Equal(new[] { "next" }, log2);
        }

        [Fact]
        public void FastActionGenerics_DispatchDedupAndNulls()
        {
            using var _rel = TestRelease.Pin(TestRelease.Measured);
            var fa1 = new FastAction<int>();
            int sum = 0;
            Action<int> h1 = x => sum += x;
            fa1.Add(h1);
            fa1.Add(h1);
            fa1.Call(5);
            fa1.Remove(h1);
            fa1.Call(10);
            Assert.Equal(5, sum);
            Assert.Throws<ArgumentNullException>(() => fa1.Add(null));
            Assert.Throws<ArgumentNullException>(() => fa1.Remove(null));

            var fa2 = new FastAction<bool, string>();
            var pairs = new List<string>();
            Action<bool, string> h2 = (flag, s) => pairs.Add($"{flag}:{s}");
            fa2.Add(h2);
            fa2.Add(h2);
            fa2.Call(true, "x");
            fa2.Remove(h2);
            fa2.Call(false, "y");
            Assert.Equal(new[] { "True:x" }, pairs);
            Assert.Throws<ArgumentNullException>(() => fa2.Add(null));
            Assert.Throws<ArgumentNullException>(() => fa2.Remove(null));

            var fa3 = new FastAction<int, string, bool>();
            var triples = new List<string>();
            Action<int, string, bool> h3 = (n, s, flag) => triples.Add($"{n}:{s}:{flag}");
            fa3.Add(h3);
            fa3.Add(h3);
            fa3.Call(3, "z", true);
            fa3.Remove(h3);
            fa3.Call(4, "w", false);
            Assert.Equal(new[] { "3:z:True" }, triples);
            Assert.Throws<ArgumentNullException>(() => fa3.Add(null));
            Assert.Throws<ArgumentNullException>(() => fa3.Remove(null));
        }

        [Fact]
        public void TextEventManager_DispatchesAllTwelveEvents()
        {
            using var _rel = TestRelease.Pin(TestRelease.Measured);
            Assert.NotNull(TextEventManager.MATERIAL_PROPERTY_EVENT);
            Assert.NotNull(TextEventManager.FONT_PROPERTY_EVENT);
            Assert.NotNull(TextEventManager.SPRITE_ASSET_PROPERTY_EVENT);
            Assert.NotNull(TextEventManager.TEXTMESHPRO_PROPERTY_EVENT);
            Assert.NotNull(TextEventManager.DRAG_AND_DROP_MATERIAL_EVENT);
            Assert.NotNull(TextEventManager.TEXT_STYLE_PROPERTY_EVENT);
            Assert.NotNull(TextEventManager.COLOR_GRADIENT_PROPERTY_EVENT);
            Assert.NotNull(TextEventManager.TMP_SETTINGS_PROPERTY_EVENT);
            Assert.NotNull(TextEventManager.RESOURCE_LOAD_EVENT);
            Assert.NotNull(TextEventManager.TEXTMESHPRO_UGUI_PROPERTY_EVENT);
            Assert.NotNull(TextEventManager.OnPreRenderObject_Event);
            Assert.NotNull(TextEventManager.TEXT_CHANGED_EVENT);

            var log = new List<string>();
            var go = new GameObject("EvtGo");
            var font = ScriptableObject.CreateInstance<FontAsset>();
            font.name = "EvtFont";
            Action onPre = () => log.Add("pre");
            Action<bool, Material> onMat = (b, m) => log.Add($"mat:{b}:{m == null}");
            Action<bool, Object> onFont = (b, o) => log.Add($"font:{b}:{(o == null ? "null" : o.name)}");
            Action<bool, Object> onSprite = (b, o) => log.Add($"sprite:{b}");
            Action<bool, Object> onTmp = (b, o) => log.Add($"tmp:{b}");
            Action<GameObject, Material, Material> onDnd = (g, c, n) => log.Add($"dnd:{g.name}");
            Action<bool> onStyle = b => log.Add($"style:{b}");
            Action<Object> onGrad = o => log.Add($"grad:{o.name}");
            Action<Object> onText = o => log.Add($"text:{o.name}");
            Action onSettings = () => log.Add("settings");
            Action onRes = () => log.Add("res");
            Action<bool, Object> onUgui = (b, o) => log.Add($"ugui:{b}");

            TextEventManager.OnPreRenderObject_Event.Add(onPre);
            TextEventManager.MATERIAL_PROPERTY_EVENT.Add(onMat);
            TextEventManager.FONT_PROPERTY_EVENT.Add(onFont);
            TextEventManager.SPRITE_ASSET_PROPERTY_EVENT.Add(onSprite);
            TextEventManager.TEXTMESHPRO_PROPERTY_EVENT.Add(onTmp);
            TextEventManager.DRAG_AND_DROP_MATERIAL_EVENT.Add(onDnd);
            TextEventManager.TEXT_STYLE_PROPERTY_EVENT.Add(onStyle);
            TextEventManager.COLOR_GRADIENT_PROPERTY_EVENT.Add(onGrad);
            TextEventManager.TEXT_CHANGED_EVENT.Add(onText);
            TextEventManager.TMP_SETTINGS_PROPERTY_EVENT.Add(onSettings);
            TextEventManager.RESOURCE_LOAD_EVENT.Add(onRes);
            TextEventManager.TEXTMESHPRO_UGUI_PROPERTY_EVENT.Add(onUgui);
            try
            {
                TextEventManager.ON_PRE_RENDER_OBJECT_CHANGED();
                TextEventManager.ON_MATERIAL_PROPERTY_CHANGED(true, null);
                TextEventManager.ON_FONT_PROPERTY_CHANGED(true, font);
                TextEventManager.ON_FONT_PROPERTY_CHANGED(false, null);
                TextEventManager.ON_SPRITE_ASSET_PROPERTY_CHANGED(true, font);
                TextEventManager.ON_TEXTMESHPRO_PROPERTY_CHANGED(false, go);
                TextEventManager.ON_DRAG_AND_DROP_MATERIAL_CHANGED(go, null, null);
                TextEventManager.ON_TEXT_STYLE_PROPERTY_CHANGED(true);
                TextEventManager.ON_COLOR_GRADIENT_PROPERTY_CHANGED(font);
                TextEventManager.ON_TEXT_CHANGED(go);
                TextEventManager.ON_TMP_SETTINGS_CHANGED();
                TextEventManager.ON_RESOURCES_LOADED();
                TextEventManager.ON_TEXTMESHPRO_UGUI_PROPERTY_CHANGED(true, go);
            }
            finally
            {
                TextEventManager.OnPreRenderObject_Event.Remove(onPre);
                TextEventManager.MATERIAL_PROPERTY_EVENT.Remove(onMat);
                TextEventManager.FONT_PROPERTY_EVENT.Remove(onFont);
                TextEventManager.SPRITE_ASSET_PROPERTY_EVENT.Remove(onSprite);
                TextEventManager.TEXTMESHPRO_PROPERTY_EVENT.Remove(onTmp);
                TextEventManager.DRAG_AND_DROP_MATERIAL_EVENT.Remove(onDnd);
                TextEventManager.TEXT_STYLE_PROPERTY_EVENT.Remove(onStyle);
                TextEventManager.COLOR_GRADIENT_PROPERTY_EVENT.Remove(onGrad);
                TextEventManager.TEXT_CHANGED_EVENT.Remove(onText);
                TextEventManager.TMP_SETTINGS_PROPERTY_EVENT.Remove(onSettings);
                TextEventManager.RESOURCE_LOAD_EVENT.Remove(onRes);
                TextEventManager.TEXTMESHPRO_UGUI_PROPERTY_EVENT.Remove(onUgui);
                Object.DestroyImmediate(font);
                Object.DestroyImmediate(go);
            }

            Assert.Equal(
                new[] { "pre", "mat:True:True", "font:True:EvtFont", "font:False:null", "sprite:True", "tmp:False", "dnd:EvtGo", "style:True", "grad:EvtFont", "text:EvtGo", "settings", "res", "ugui:True" },
                log);
        }

        [Fact]
        public void TextResourceManager_RebuildPrunesDeadRebuildsLiveRekeysAndNotifies()
        {
            using var _rel = TestRelease.Pin(TestRelease.Measured);
            var live = ScriptableObject.CreateInstance<FontAsset>();
            live.name = "UnitLiveFont";
            live.atlasPopulationMode = AtlasPopulationMode.Static;
            live.m_AtlasPadding = 4;
            live.faceInfo = new FaceInfo { familyName = "UnitFamilyLive", styleName = "Regular", pointSize = 16, lineHeight = 20 };
            live.ReadFontAssetDefinition();

            var dead = ScriptableObject.CreateInstance<FontAsset>();
            dead.name = "UnitDeadFont";
            dead.atlasPopulationMode = AtlasPopulationMode.Static;
            dead.m_AtlasPadding = 4;
            dead.faceInfo = new FaceInfo { familyName = "UnitFamilyDead", styleName = "Bold", pointSize = 16, lineHeight = 20 };
            dead.ReadFontAssetDefinition();

            int notifications = 0;
            bool lastFlag = false;
            Object lastObj = live;
            Action<bool, Object> onFont = (b, o) => { notifications++; lastFlag = b; lastObj = o; };
            TextEventManager.FONT_PROPERTY_EVENT.Add(onFont);

            try
            {
                TextResourceManager.AddFontAsset(live);
                TextResourceManager.AddFontAsset(dead);

                Assert.True(TextResourceManager.TryGetFontAssetByFamilyName(
                    TextUtilities.GetHashCodeCaseInSensitive("UnitFamilyLive"), 0, out var foundByZero));
                Assert.Same(live, foundByZero);

                live.characterLookupTable.Clear();
                Object.DestroyImmediate(dead);

                // Matching Unity 6000.0: OnDestroy does not eagerly remove from TextResourceManager;
                // the destroyed entry stays until RebuildFontAssetCache prunes it.
                Assert.True(TextResourceManager.TryGetFontAssetByName(TextUtilities.GetHashCodeCaseInSensitive("UnitDeadFont"), out var deadBefore));
                Assert.True(deadBefore == null);
                Assert.True(TextResourceManager.TryGetFontAssetByFamilyName(
                    TextUtilities.GetHashCodeCaseInSensitive("UnitFamilyDead"),
                    TextUtilities.GetHashCodeCaseInSensitive("Bold"), out _));

                TextResourceManager.RebuildFontAssetCache();
                Assert.True(live.characterLookupTable.ContainsKey(9));
                Assert.False(TextResourceManager.TryGetFontAssetByName(TextUtilities.GetHashCodeCaseInSensitive("UnitDeadFont"), out _));
                Assert.False(TextResourceManager.TryGetFontAssetByFamilyName(
                    TextUtilities.GetHashCodeCaseInSensitive("UnitFamilyDead"),
                    TextUtilities.GetHashCodeCaseInSensitive("Bold"), out _));
                Assert.Equal(1, notifications);
                Assert.True(lastFlag);
                Assert.Null(lastObj);

                live.characterLookupTable.Clear();
                TextResourceManager.ClearFontAssetGlyphCache();
                Assert.True(live.characterLookupTable.ContainsKey(9));
                Assert.Equal(2, notifications);

                live.name = "UnitLiveFontRenamed";
                live.faceInfo = new FaceInfo { familyName = "UnitFamilyRenamed", styleName = "Italic", pointSize = 16, lineHeight = 20 };
                live.ReadFontAssetDefinition();
                TextResourceManager.AddFontAsset(live);

                Assert.False(TextResourceManager.TryGetFontAssetByName(TextUtilities.GetHashCodeCaseInSensitive("UnitLiveFont"), out _));
                Assert.True(TextResourceManager.TryGetFontAssetByName(TextUtilities.GetHashCodeCaseInSensitive("UnitLiveFontRenamed"), out var renamed));
                Assert.Same(live, renamed);
                Assert.False(TextResourceManager.TryGetFontAssetByFamilyName(
                    TextUtilities.GetHashCodeCaseInSensitive("UnitFamilyLive"),
                    TextUtilities.GetHashCodeCaseInSensitive("Regular"), out _));
                Assert.True(TextResourceManager.TryGetFontAssetByFamilyName(
                    TextUtilities.GetHashCodeCaseInSensitive("UnitFamilyRenamed"),
                    TextUtilities.GetHashCodeCaseInSensitive("Italic"), out var renamedFam));
                Assert.Same(live, renamedFam);

                // Unnamed FontAsset (hashCode == 0): initial registration keys by familyNameHashCode; re-add re-keys to 0.
                var unnamed = ScriptableObject.CreateInstance<FontAsset>();
                unnamed.name = "";
                unnamed.atlasPopulationMode = AtlasPopulationMode.Static;
                unnamed.m_AtlasPadding = 4;
                unnamed.faceInfo = new FaceInfo { familyName = "UnitUnnamedFam", styleName = "Regular", pointSize = 16, lineHeight = 20 };
                try
                {
                    unnamed.ReadFontAssetDefinition();
                    Assert.True(TextResourceManager.TryGetFontAssetByName(TextUtilities.GetHashCodeCaseInSensitive("UnitUnnamedFam"), out var u1));
                    Assert.Same(unnamed, u1);
                    Assert.False(TextResourceManager.TryGetFontAssetByName(0, out var u0) && ReferenceEquals(u0, unnamed));

                    TextResourceManager.AddFontAsset(unnamed);
                    Assert.False(TextResourceManager.TryGetFontAssetByName(TextUtilities.GetHashCodeCaseInSensitive("UnitUnnamedFam"), out _));
                    Assert.True(TextResourceManager.TryGetFontAssetByName(0, out var u2));
                    Assert.Same(unnamed, u2);
                }
                finally
                {
                    TextResourceManager.RemoveFontAsset(unnamed);
                    Object.DestroyImmediate(unnamed);
                }
            }
            finally
            {
                TextEventManager.FONT_PROPERTY_EVENT.Remove(onFont);
                TextResourceManager.RemoveFontAsset(live);
                Object.DestroyImmediate(live);
            }
        }

        [Fact]
        public void FontEngineEditorUtilities_SetAtlasTextureIsReadableTogglesAndPreservesPixels()
        {
            using var _rel = TestRelease.Pin(TestRelease.Measured);
            FontEngineEditorUtilities.SetAtlasTextureIsReadable(null, true);
            FontEngineEditorUtilities.SetAtlasTextureIsReadable(null, false);

            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false) { name = "UnitAtlasRGBA32" };
            var px = new Color32[16];
            for (int i = 0; i < px.Length; i++) px[i] = new Color32(10, 20, 30, 200);
            tex.SetPixels32(px);
            tex.Apply(false, true);
            try
            {
                Assert.False(tex.isReadable);
                Assert.Throws<ArgumentException>(() => tex.GetPixels32());

                FontEngineEditorUtilities.SetAtlasTextureIsReadable(tex, true);
                Assert.True(tex.isReadable);
                var read1 = tex.GetPixels32()[0];
                Assert.Equal(new Color32(10, 20, 30, 200), read1);

                FontEngineEditorUtilities.SetAtlasTextureIsReadable(tex, false);
                Assert.False(tex.isReadable);
                Assert.Throws<ArgumentException>(() => tex.GetPixels32());

                FontEngineEditorUtilities.SetAtlasTextureIsReadable(tex, true);
                Assert.True(tex.isReadable);
                Assert.Equal(new Color32(10, 20, 30, 200), tex.GetPixels32()[0]);
                Assert.True(tex.Reinitialize(8, 8));
            }
            finally
            {
                Object.DestroyImmediate(tex);
            }

            var alpha = new Texture2D(4, 4, TextureFormat.Alpha8, false) { name = "UnitAtlasAlpha8" };
            var raw = alpha.GetRawTextureData<byte>();
            for (int i = 0; i < raw.Length; i++) raw[i] = 177;
            alpha.Apply(false, true);
            try
            {
                Assert.False(alpha.isReadable);
                FontEngineEditorUtilities.SetAtlasTextureIsReadable(alpha, true);
                Assert.True(alpha.isReadable);
                Assert.Equal(177, alpha.GetRawTextureData<byte>()[0]);
                FontEngineEditorUtilities.SetAtlasTextureIsReadable(alpha, false);
                Assert.False(alpha.isReadable);
            }
            finally
            {
                Object.DestroyImmediate(alpha);
            }

            // Never-applied texture control: SetAtlasTextureIsReadable(false) uploads pending CPU
            // data before dropping CPU arrays so the texture stays valid and preserves pixels.
            var fresh = new Texture2D(4, 4, TextureFormat.RGBA32, false) { name = "NeverAppliedAtlas" };
            try
            {
                fresh.SetPixel(0, 0, new Color32(44, 55, 66, 255));
                Assert.Equal(0u, fresh.updateCount);
                FontEngineEditorUtilities.SetAtlasTextureIsReadable(fresh, false);
                Assert.False(fresh.isReadable);
                Assert.True(fresh.updateCount > 0u);
                FontEngineEditorUtilities.SetAtlasTextureIsReadable(fresh, true);
                Assert.True(fresh.isReadable);
                Assert.Equal(new Color32(44, 55, 66, 255), fresh.GetPixels32()[0]);
            }
            finally
            {
                Object.DestroyImmediate(fresh);
            }

            // Same-size unreadable atlas control: ClearAtlasTextures(false) skips ReplaceImage and
            // requires FontAsset.SetAtlasTextureIsReadable wiring before ApplyQuietly().
            var atlas = new Texture2D(16, 16, TextureFormat.Alpha8, false) { name = "SameSizeAtlas" };
            var fa = ScriptableObject.CreateInstance<FontAsset>();
            fa.atlasPopulationMode = AtlasPopulationMode.Static;
            fa.m_AtlasWidth = 16;
            fa.m_AtlasHeight = 16;
            fa.m_AtlasRenderMode = GlyphRenderMode.SDFAA;
            fa.m_AtlasPadding = 4;
            fa.m_AtlasTextures = new[] { atlas };
            fa.m_AtlasTexture = atlas;
            try
            {
                atlas.Apply(false, true);
                Assert.False(atlas.isReadable);

                var savedHook = FontAsset.SetAtlasTextureIsReadable;
                try
                {
                    FontAsset.SetAtlasTextureIsReadable = null;
                    Assert.Throws<UnityException>(() => fa.ClearAtlasTextures(false));
                }
                finally
                {
                    FontAsset.SetAtlasTextureIsReadable = savedHook;
                }

                Assert.False(atlas.isReadable);
                fa.ClearAtlasTextures(false);
                Assert.True(atlas.isReadable);
            }
            finally
            {
                Object.DestroyImmediate(fa);
                Object.DestroyImmediate(atlas);
            }
        }

        [Fact]
        public void AnimationMode_PlaybackModeAndEventsMatchUnity6000_0()
        {
            using var _rel = TestRelease.Pin(TestRelease.Measured);
            int playStart = 0, playStop = 0, modeStop = 0, sampleEnd = 0;
            Action onPS = () => playStart++;
            Action onPE = () => playStop++;
            Action onMS = () => modeStop++;
            Action onSE = () => sampleEnd++;

            AnimationMode.onAnimationPlaybackStart += onPS;
            AnimationMode.onAnimationPlaybackStop += onPE;
            AnimationMode.onAnimationModeStop += onMS;
            AnimationMode.onAnimationSampleEnd += onSE;
            var unstarted = ScriptableObject.CreateInstance<AnimationModeDriver>();
            try
            {
                Assert.False(AnimationMode.InAnimationPlaybackMode());
                AnimationMode.StartAnimationPlaybackMode();
                Assert.True(AnimationMode.InAnimationPlaybackMode());
                Assert.False(AnimationMode.InAnimationMode());
                AnimationMode.StartAnimationPlaybackMode();
                Assert.Equal(2, playStart);

                AnimationMode.StopAnimationPlaybackMode();
                Assert.False(AnimationMode.InAnimationPlaybackMode());
                AnimationMode.StopAnimationPlaybackMode();
                Assert.Equal(2, playStop);

                AnimationMode.StartAnimationMode();
                AnimationMode.StartAnimationPlaybackMode();
                AnimationMode.BeginSampling();
                AnimationMode.EndSampling();
                Assert.Equal(1, sampleEnd);

                AnimationMode.StopAnimationMode(unstarted);
                Assert.Equal(1, modeStop);
                Assert.True(AnimationMode.InAnimationMode());

                AnimationMode.StopAnimationMode();
                Assert.Equal(2, modeStop);
                Assert.False(AnimationMode.InAnimationMode());
                Assert.True(AnimationMode.InAnimationPlaybackMode());
            }
            finally
            {
                AnimationMode.onAnimationPlaybackStart -= onPS;
                AnimationMode.onAnimationPlaybackStop -= onPE;
                AnimationMode.onAnimationModeStop -= onMS;
                AnimationMode.onAnimationSampleEnd -= onSE;
                if (AnimationMode.InAnimationPlaybackMode()) AnimationMode.StopAnimationPlaybackMode();
                if (AnimationMode.InAnimationMode()) AnimationMode.StopAnimationMode();
                Object.DestroyImmediate(unstarted);
            }
        }

        [Fact]
        public void DomainReload_StripsTextEventManagerAndAnimationModeSubscribersByContext()
        {
            using var _rel = TestRelease.Pin(TestRelease.Measured);
            const string src = @"
using UnityEngine;
public static class TextCoreDomainSub
{
    public static int FontCalls;
    public static int PlayStartCalls;
    public static void OnFont(bool b, Object o) => FontCalls++;
    public static void OnPlayStart() => PlayStartCalls++;
}
";
            var refs = new List<MetadataReference>
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(UnityEditor.Editor).Assembly.Location),
            };
            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
            foreach (var name in new[] { "System.Runtime.dll", "netstandard.dll" })
            {
                var p = Path.Combine(runtimeDir, name);
                if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
            }
            using var pe = new MemoryStream();
            var emit = CSharpCompilation.Create("TextCoreDomainSubAsm",
                new[] { CSharpSyntaxTree.ParseText(src) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(pe);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
            pe.Position = 0;

            int hostFontCalls = 0, hostPlayStartCalls = 0;
            Action<bool, Object> hostFont = (_, _) => hostFontCalls++;
            Action hostPlayStart = () => hostPlayStartCalls++;
            CollectibleContexts.Use("textcore-domain-test", domainAlc =>
                CollectibleContexts.Use("other-textcore-test", otherAlc =>
                {
                    Action<bool, Object> domainFont = null;
                    Action domainPlayStart = null;
                    try
                    {
                        var asm = domainAlc.LoadFromStream(pe);
                var sub = asm.GetType("TextCoreDomainSub");
                var fontField = sub.GetField("FontCalls");
                var playField = sub.GetField("PlayStartCalls");
                domainFont = (Action<bool, Object>)Delegate.CreateDelegate(typeof(Action<bool, Object>), sub.GetMethod("OnFont"));
                domainPlayStart = (Action)Delegate.CreateDelegate(typeof(Action), sub.GetMethod("OnPlayStart"));

                TextEventManager.FONT_PROPERTY_EVENT.Add(hostFont);
                TextEventManager.FONT_PROPERTY_EVENT.Add(domainFont);
                AnimationMode.onAnimationPlaybackStart += hostPlayStart;
                AnimationMode.onAnimationPlaybackStart += domainPlayStart;

                // Stripping an unrelated ALC keeps both host and domain subscribers.
                EditStartupDomainReload.StripAllDomainDelegates(otherAlc);
                TextEventManager.ON_FONT_PROPERTY_CHANGED(true, null);
                AnimationMode.StartAnimationPlaybackMode();
                Assert.Equal(1, hostFontCalls);
                Assert.Equal(1, hostPlayStartCalls);
                Assert.Equal(1, (int)fontField.GetValue(null));
                Assert.Equal(1, (int)playField.GetValue(null));

                // Stripping domainAlc removes only domain delegates and preserves host & engine delegates.
                EditStartupDomainReload.StripAllDomainDelegates(domainAlc);
                TextEventManager.ON_FONT_PROPERTY_CHANGED(true, null);
                AnimationMode.StartAnimationPlaybackMode();
                Assert.Equal(2, hostFontCalls);
                Assert.Equal(2, hostPlayStartCalls);
                Assert.Equal(1, (int)fontField.GetValue(null));
                Assert.Equal(1, (int)playField.GetValue(null));
                Assert.NotNull(EditorApplication.s_DeferredReload);
            }
                    finally
                    {
                        TextEventManager.FONT_PROPERTY_EVENT.Remove(hostFont);
                        if (domainFont != null) TextEventManager.FONT_PROPERTY_EVENT.Remove(domainFont);
                        AnimationMode.onAnimationPlaybackStart -= hostPlayStart;
                        if (domainPlayStart != null) AnimationMode.onAnimationPlaybackStart -= domainPlayStart;
                        if (AnimationMode.InAnimationPlaybackMode()) AnimationMode.StopAnimationPlaybackMode();
                    }
                }));
        }

        [Fact]
        public void UnmeasuredRelease_ReportsNotImplementedAndPreservesPriorBehavior()
        {
            var expectedKeys = new[]
            {
                "UnityEngine.TextCore.Text.FastAction.Add",
                "UnityEngine.TextCore.Text.FastAction.Call",
                "UnityEngine.TextCore.Text.FastAction.Remove",
                "UnityEngine.TextCore.Text.TextEventManager.ON_FONT_PROPERTY_CHANGED",
                "UnityEngine.TextCore.Text.TextResourceManager.ClearFontAssetGlyphCache",
                "UnityEngine.TextCore.Text.TextResourceManager.RebuildFontAssetCache",
                "UnityEditor.TextCore.LowLevel.FontEngineEditorUtilities.SetAtlasTextureIsReadable",
                "UnityEditor.AnimationMode.StartAnimationPlaybackMode",
                "UnityEditor.AnimationMode.InAnimationPlaybackMode",
                "UnityEditor.AnimationMode.StopAnimationPlaybackMode",
                "UnityEditor.AnimationMode.onAnimationPlaybackStart",
                "UnityEditor.AnimationMode.onAnimationPlaybackStop",
                "UnityEditor.AnimationMode.onAnimationSampleEnd",
                "UnityEditor.AnimationMode.onAnimationModeStop",
            };
            foreach (var k in expectedKeys) Stubs.Forget(k);

            var messages = new List<string>();
            var prevHandler = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = new CollectingLogHandler(messages);
            try
            {
                using (TestRelease.Pin(TestRelease.Unmeasured))
                {
                    var fa = new FastAction();
                    int called = 0;
                    Action h = () => called++;
                    fa.Add(h);
                    fa.Call();
                    fa.Remove(h);
                    Assert.Equal(0, called);

                    TextEventManager.ON_FONT_PROPERTY_CHANGED(true, null);
                    TextResourceManager.ClearFontAssetGlyphCache();
                    TextResourceManager.RebuildFontAssetCache();

                    // Unmeasured release keeps hashCode == 0 directly (no familyNameHashCode fallback).
                    var unnamed = ScriptableObject.CreateInstance<FontAsset>();
                    unnamed.name = "";
                    unnamed.atlasPopulationMode = AtlasPopulationMode.Static;
                    unnamed.m_AtlasPadding = 4;
                    unnamed.faceInfo = new FaceInfo { familyName = "UnmeasuredUnnamedFam", styleName = "Regular", pointSize = 16, lineHeight = 20 };
                    try
                    {
                        unnamed.ReadFontAssetDefinition();
                        Assert.False(TextResourceManager.TryGetFontAssetByName(
                            TextUtilities.GetHashCodeCaseInSensitive("UnmeasuredUnnamedFam"), out _));
                        Assert.True(TextResourceManager.TryGetFontAssetByName(0, out var gotZero) && ReferenceEquals(gotZero, unnamed));
                    }
                    finally
                    {
                        Object.DestroyImmediate(unnamed);
                        Assert.False(TextResourceManager.TryGetFontAssetByName(0, out var afterDestroy) && ReferenceEquals(afterDestroy, unnamed));
                    }

                    var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
                    tex.Apply(false, true);
                    try
                    {
                        FontEngineEditorUtilities.SetAtlasTextureIsReadable(tex, true);
                        Assert.False(tex.isReadable);
                    }
                    finally
                    {
                        Object.DestroyImmediate(tex);
                    }

                    AnimationMode.StartAnimationPlaybackMode();
                    Assert.False(AnimationMode.InAnimationPlaybackMode());
                    AnimationMode.StopAnimationPlaybackMode();

                    Action noop = () => { };
                    AnimationMode.onAnimationPlaybackStart += noop;
                    AnimationMode.onAnimationPlaybackStop += noop;
                    AnimationMode.onAnimationSampleEnd += noop;
                    AnimationMode.onAnimationModeStop += noop;
                }
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                foreach (var k in expectedKeys) Stubs.Forget(k);
            }

            foreach (var k in expectedKeys)
                Assert.Contains(messages, m => m.Contains(k, StringComparison.Ordinal));
        }

        sealed class CollectingLogHandler : ILogHandler
        {
            readonly List<string> m_Messages;
            public CollectingLogHandler(List<string> messages) => m_Messages = messages;
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                m_Messages.Add(args == null || args.Length == 0 ? format : string.Format(format, args));
            public void LogException(Exception exception, Object context) =>
                m_Messages.Add(exception?.ToString() ?? "");
        }
    }
}
