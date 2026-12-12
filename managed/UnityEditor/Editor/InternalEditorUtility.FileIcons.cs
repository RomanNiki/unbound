using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.Video;

namespace UnityEditorInternal
{
    public partial class InternalEditorUtility
    {
        [Unbound.ImplementedIn(Compat.FileIconFamily)]
        public static Texture2D FindIconForFile(string fileName) => FileIcon(fileName, useDefault: false);

        [Unbound.ImplementedIn(Compat.FileIconFamily)]
        public static Texture2D GetIconForFile(string fileName) => FileIcon(fileName, useDefault: true);

        static Texture2D FileIcon(string fileName, bool useDefault)
        {
            const string apiPrefix = "UnityEditorInternal.InternalEditorUtility.";
            string method = useDefault ? nameof(GetIconForFile) : nameof(FindIconForFile);
            if (!Compat.FileIconMeasured)
            {
                Stubs.NotImplemented(apiPrefix + method + ": unmeasured Unity release family");
                return null;
            }

            int dot = fileName.LastIndexOf('.');
            // The suffix starts at the last dot in the supplied string. Its casing follows the current culture.
            string extension = dot < 0 ? "" : fileName[(dot + 1)..].ToLower();
            var type = FileIconType(extension);
            if (extension == "asset" || type == typeof(VideoClip))
            {
                MainThreadCheck.Check("GetCachedIcon");
                if (AssetDatabase.HasIndexedIconPath(fileName))
                {
                    Stubs.NotImplemented(apiPrefix + method + ": per-asset cached icons");
                    return null;
                }
            }

            var (name, classResource) = FileIconName(extension);
            if (type != null || classResource) MainThreadCheck.Check("FindTextureByType");
            else if (name != null) MainThreadCheck.Check("FindTextureByName");
            var icon = type != null ? EditorIcons.OwnClassIcon(type) : EditorGUIUtility.FindTexture(name);
            if (icon != null || !useDefault) return icon;

            MainThreadCheck.Check("FindTextureByType");
            return EditorIcons.OwnClassIcon(typeof(DefaultAsset));
        }

        static (string Name, bool ClassResource) FileIconName(string extension) => extension switch
        {
            "asset" => ("GameManager Icon", false),
            "asmdef" or "asmref" => ("unityeditorinternal/AssemblyDefinitionAsset Icon", true),
            "cginc" => ("CGProgram Icon", false),
            "cs" => ("cs Script Icon", false),
            "dll" => ("Assembly Icon", false),
            "meta" => ("MetaFile Icon", false),
            "mixer" => ("unityeditor/audio/AudioMixerController Icon", true),
            "prefab" => ("Prefab Icon", false),
            "scenetemplate" => ("UnityEditor/SceneTemplate/SceneTemplateAsset Icon", false),
            _ => default,
        };

        static System.Type FileIconType(string extension) => extension switch
        {
            "anim" => typeof(Animation),
            "controller" => typeof(UnityEditor.Animations.AnimatorController),
            "guiskin" => typeof(GUISkin),
            "lighting" => typeof(LightingSettings),
            "mask" => typeof(AvatarMask),
            "mat" => typeof(Material),
            "overridecontroller" => typeof(AnimatorOverrideController),
            "physicmaterial" => typeof(PhysicsMaterial),
            "prefs" => typeof(EditorSettings),
            "shader" => typeof(Shader),
            "txt" => typeof(TextAsset),
            "unity" => typeof(SceneAsset),
            "uss" => typeof(StyleSheet),
            "uxml" => typeof(VisualTreeAsset),
            "fnt" or "fon" or "otf" or "ttf" => typeof(Font),
            "aac" or "aif" or "aiff" or "au" or "flac" or "mid" or "midi" or "mp3"
                or "mpa" or "ogg" or "ra" or "ram" or "wav" or "wave" or "wma" => typeof(AudioClip),
            "ai" or "apng" or "bmp" or "cdr" or "dib" or "eps" or "exif" or "exr"
                or "gif" or "hdr" or "ico" or "icon" or "j" or "j2c" or "j2k" or "jas"
                or "jiff" or "jng" or "jp2" or "jpc" or "jpe" or "jpeg" or "jpf" or "jpg"
                or "jpw" or "jpx" or "jtf" or "mac" or "omf" or "png" or "psd" or "qif"
                or "qti" or "qtif" or "tex" or "tfw" or "tga" or "tif" or "tiff" or "wmf" => typeof(Texture),
            "3df" or "3dm" or "3dmf" or "3ds" or "3dv" or "3dx" or "blend" or "c4d" or "fbx"
                or "lwo" or "lws" or "ma" or "max" or "mb" or "mesh" or "obj" or "vrl" or "wrl" or "wrz" => typeof(Mesh),
            "asf" or "asx" or "avi" or "dat" or "divx" or "dv" or "dvx" or "m2l" or "m2t"
                or "m2ts" or "m2v" or "m4e" or "m4v" or "mjp" or "mlv" or "mov" or "movie"
                or "mp21" or "mp4" or "mpe" or "mpeg" or "mpg" or "mpv2" or "ogm" or "ogv"
                or "qt" or "rm" or "rmvb" or "vp8" or "webm" or "wmw" or "xvid" => typeof(VideoClip),
            "colors" or "curves" or "curvesnormalized" or "gradients" or "particlecurves"
                or "particlecurvessigned" or "particledoublecurves" or "particledoublecurvessigned" => typeof(ScriptableObject),
            _ => null,
        };
    }
}
