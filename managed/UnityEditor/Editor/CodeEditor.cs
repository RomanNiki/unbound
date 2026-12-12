using System;
using System.Collections.Generic;
using Unbound.Runtime;

namespace Unity.CodeEditor
{
    public partial interface IExternalCodeEditor
    {
        bool TryGetInstallationForPath(string editorPath, out CodeEditor.Installation installation);
        void OnGUI();
        void SyncIfNeeded(string[] addedFiles, string[] deletedFiles, string[] movedFiles, string[] movedFromFiles, string[] importedFiles);
        void SyncAll();
        void Initialize(string editorInstallationPath);
        bool OpenProject(string filePath = "", int line = -1, int column = -1);
        CodeEditor.Installation[] Installations { get; }
    }

    /// <summary>
    /// The external script editor: IDE packages (Rider, Visual Studio) register theirs. When no
    /// registered external editor matches the chosen path, Unity 6000.0 uses its built-in
    /// <see cref="UnityEditor.DefaultExternalCodeEditor"/> fallback (with null Installations).
    /// </summary>
    public partial class CodeEditor
    {
        internal const string SystemDefaultPath = "";

        static readonly CodeEditor s_Editor = new CodeEditor();
        static readonly List<IExternalCodeEditor> s_Registered = new List<IExternalCodeEditor>();
        IExternalCodeEditor m_DefaultEditor;
        string m_Path = SystemDefaultPath;

        public CodeEditor()
        {
            if (Compat.DefaultConstructorStateMeasured)
                m_DefaultEditor = new UnityEditor.DefaultExternalCodeEditor();
        }

        IExternalCodeEditor DefaultEditor => m_DefaultEditor ??= new UnityEditor.DefaultExternalCodeEditor();

        public partial struct Installation
        {
            public string Name;
            public string Path;
        }

        public static CodeEditor Editor => s_Editor;

        public static IExternalCodeEditor CurrentEditor => s_Editor.CurrentCodeEditor;

        public static string CurrentEditorInstallation => s_Editor.m_Path;

        public static string CurrentEditorPath => s_Editor.m_Path;

        public IExternalCodeEditor CurrentCodeEditor => GetCodeEditorForPath(m_Path);

        public Installation CurrentInstallation => GetInstallationForPath(m_Path);

        public Installation GetInstallationForPath(string editorPath)
        {
            if (Compat.DefaultConstructorStateMeasured)
            {
                if (editorPath == null)
                    throw new ArgumentException("GetInstallationForPath: Does not allow null editorPath");
                if (editorPath == SystemDefaultPath)
                {
                    DefaultEditor.TryGetInstallationForPath(editorPath, out var defaultInstallation);
                    return defaultInstallation;
                }
                foreach (var e in s_Registered)
                    if (e.TryGetInstallationForPath(editorPath, out var installation)) return installation;
                DefaultEditor.TryGetInstallationForPath(editorPath, out var fallback);
                return fallback;
            }
            foreach (var e in s_Registered)
                if (e.TryGetInstallationForPath(editorPath, out var installation)) return installation;
            return new Installation { Name = editorPath, Path = editorPath };
        }

        public IExternalCodeEditor GetCodeEditorForPath(string editorPath)
        {
            if (Compat.DefaultConstructorStateMeasured)
            {
                if (editorPath == null)
                    throw new ArgumentException("GetCodeEditorForPath: Does not allow null editorPath");
                if (editorPath == SystemDefaultPath)
                    return DefaultEditor;
                foreach (var e in s_Registered)
                    if (e.TryGetInstallationForPath(editorPath, out _)) return e;
                return DefaultEditor;
            }
            if (string.IsNullOrEmpty(editorPath)) return null;
            foreach (var e in s_Registered)
                if (e.TryGetInstallationForPath(editorPath, out _)) return e;
            return null;
        }

        public Dictionary<string, string> GetFoundScriptEditorPaths()
        {
            var paths = new Dictionary<string, string>();
            foreach (var e in s_Registered)
                foreach (var i in e.Installations ?? new Installation[0])
                    if (i.Path != null) paths[i.Path] = i.Name;
            return paths;
        }

        public static void SetExternalScriptEditor(string path) => s_Editor.SetCodeEditor(path);

        public void SetCodeEditor(string editorPath)
        {
            if (Compat.DefaultConstructorStateMeasured && editorPath == null)
                throw new ArgumentException("SetCodeEditor: Does not allow null editorPath");
            m_Path = editorPath ?? SystemDefaultPath;
        }

        public static void Register(IExternalCodeEditor externalCodeEditor)
        {
            if (externalCodeEditor != null && !s_Registered.Contains(externalCodeEditor)) s_Registered.Add(externalCodeEditor);
        }

        public static void Unregister(IExternalCodeEditor externalCodeEditor) => s_Registered.Remove(externalCodeEditor);

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            s_Registered.RemoveAll(e => e is not null && Unbound.Runtime.GameDomain.BelongsTo(e.GetType(), oldContext));
        }

        // Opening files is the Editor's business, not the game's.
        public static bool OSOpenFile(string appPath, string arguments)
        {
            Unbound.Runtime.Stubs.Ignored("CodeEditor.OSOpenFile", "starts no external application");
            return false;
        }

        public static string ParseArgument(string arguments, string path, int line, int column) =>
            (arguments ?? "").Replace("$(File)", path).Replace("$(Line)", line.ToString()).Replace("$(Column)", column.ToString());

        public static string QuoteForProcessStart(string argument) =>
            string.IsNullOrEmpty(argument) ? argument : "\"" + argument.Replace("\"", "\\\"") + "\"";
    }
}

namespace UnityEditor
{
    internal partial class DefaultExternalCodeEditor : Unity.CodeEditor.IExternalCodeEditor
    {
        public DefaultExternalCodeEditor()
        {
            if (!Compat.DefaultConstructorStateMeasured)
                Stubs.NotImplemented("UnityEditor.DefaultExternalCodeEditor.ctor");
        }

        public Unity.CodeEditor.CodeEditor.Installation[] Installations
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.DefaultExternalCodeEditor.Installations");
                    return Array.Empty<Unity.CodeEditor.CodeEditor.Installation>();
                }
                return null;
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        public bool TryGetInstallationForPath(string editorPath, out Unity.CodeEditor.CodeEditor.Installation installation)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.DefaultExternalCodeEditor.TryGetInstallationForPath");
                installation = default;
                return false;
            }
            if (string.IsNullOrEmpty(editorPath))
            {
                installation = new Unity.CodeEditor.CodeEditor.Installation { Name = "", Path = "" };
                return false;
            }
            Stubs.Ignored("UnityEditor.OSUtil.GetAppFriendlyName", "OSUtil.GetAppFriendlyName is unmeasured; returning raw editorPath as Installation.Name");
            installation = new Unity.CodeEditor.CodeEditor.Installation
            {
                Name = editorPath,
                Path = editorPath,
            };
            return true;
        }

        [Unbound.ImplementedIn("6000.0")]
        public void OnGUI()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.DefaultExternalCodeEditor.OnGUI");
                return;
            }
            Stubs.Ignored("UnityEditor.DefaultExternalCodeEditor.OnGUI", "Unbound draws no External Script Editor preferences UI");
        }

        [Unbound.ImplementedIn("6000.0")]
        [Unbound.EditorFaithful("Unity 6000.0 DefaultExternalCodeEditor.SyncIfNeeded is a no-op")]
        public void SyncIfNeeded(string[] addedFiles, string[] deletedFiles, string[] movedFiles, string[] movedFromFiles, string[] importedFiles)
        {
            if (!Compat.DefaultConstructorStateMeasured)
                Stubs.NotImplemented("UnityEditor.DefaultExternalCodeEditor.SyncIfNeeded");
        }

        [Unbound.ImplementedIn("6000.0")]
        [Unbound.EditorFaithful("Unity 6000.0 DefaultExternalCodeEditor.SyncAll is a no-op")]
        public void SyncAll()
        {
            if (!Compat.DefaultConstructorStateMeasured)
                Stubs.NotImplemented("UnityEditor.DefaultExternalCodeEditor.SyncAll");
        }

        [Unbound.ImplementedIn("6000.0")]
        [Unbound.EditorFaithful("Unity 6000.0 DefaultExternalCodeEditor.Initialize is a no-op")]
        public void Initialize(string editorInstallationPath)
        {
            if (!Compat.DefaultConstructorStateMeasured)
                Stubs.NotImplemented("UnityEditor.DefaultExternalCodeEditor.Initialize");
        }

        [Unbound.ImplementedIn("6000.0")]
        public bool OpenProject(string path, int line, int column)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.DefaultExternalCodeEditor.OpenProject");
                return false;
            }
            Stubs.Ignored("UnityEditor.DefaultExternalCodeEditor.OpenProject", "starts no external code editor process");
            return false;
        }
    }
}
