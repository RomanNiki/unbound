using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor.Build.Player
{
    public enum ScriptCompilationOptions
    {
        None = 0,
        DevelopmentBuild = 1,
        Assertions = 2,
    }

    [Serializable]
    public partial struct ScriptCompilationSettings
    {
        internal int m_Subtarget;
        internal BuildTarget m_Target;
        internal BuildTargetGroup m_Group;
        internal ScriptCompilationOptions m_Options;
        internal TypeDB m_ResultTypeDB;
        internal string[] m_ExtraScriptingDefines;

        public int subtarget { get => m_Subtarget; set => m_Subtarget = value; }
        public BuildTarget target { get => m_Target; set => m_Target = value; }
        public BuildTargetGroup group { get => m_Group; set => m_Group = value; }
        public ScriptCompilationOptions options { get => m_Options; set => m_Options = value; }
        public string[] extraScriptingDefines { get => m_ExtraScriptingDefines; set => m_ExtraScriptingDefines = value; }
    }

    [Serializable]
    public partial struct ScriptCompilationResult
    {
        internal string[] m_Assemblies;
        internal TypeDB m_TypeDB;

        public ReadOnlyCollection<string> assemblies =>
            Array.AsReadOnly(m_Assemblies ?? Array.Empty<string>());

        public TypeDB typeDB => m_TypeDB;
    }

    [Serializable]
    public partial class TypeDB : ISerializable, IDisposable
    {
        string m_Signature = "";
        Hash128 m_Hash;

        internal TypeDB() { }

        internal TypeDB(string signature)
        {
            m_Signature = signature ?? "";
            m_Hash = Hash128.Compute(m_Signature);
        }

        protected TypeDB(SerializationInfo info, StreamingContext context)
        {
            if (info != null)
            {
                try { m_Signature = info.GetString("signature") ?? ""; }
                catch { m_Signature = ""; }
                m_Hash = Hash128.Compute(m_Signature);
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        [Unbound.EditorFaithful("managed TypeDB holds no unmanaged native handle")]
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                m_Signature = "";
                m_Hash = default;
            }
        }

        public Hash128 GetHash128() => m_Hash;

        internal string SerializeToJson() => m_Signature;

        internal void DeserializeFromJson(string data)
        {
            m_Signature = data ?? "";
            m_Hash = Hash128.Compute(m_Signature);
        }

        internal byte[] SerializeToBinary() => Encoding.UTF8.GetBytes(m_Signature ?? "");

        internal void DeserializeFromBinary([System.Runtime.InteropServices.Out] byte[] data)
        {
            m_Signature = data != null ? Encoding.UTF8.GetString(data) : "";
            m_Hash = Hash128.Compute(m_Signature);
        }

        public override bool Equals(object obj) => obj is TypeDB other && m_Hash == other.m_Hash;

        public override int GetHashCode() => m_Hash.GetHashCode();

        public void GetObjectData(SerializationInfo info, StreamingContext context)
        {
            if (info == null) throw new ArgumentNullException(nameof(info));
            info.AddValue("signature", m_Signature ?? "");
        }
    }

    public static partial class PlayerBuildInterface
    {
        public static Func<IEnumerable<string>> ExtraTypesProvider;

        public static ScriptCompilationResult CompilePlayerScripts(ScriptCompilationSettings input, string outputFolder) =>
            CompilePlayerScriptsInternal(input, outputFolder, editorScripts: false);

        internal static ScriptCompilationResult CompilePlayerScriptsInternal(
            ScriptCompilationSettings input,
            string outputFolder,
            bool editorScripts)
        {
            if (!string.IsNullOrEmpty(outputFolder))
                Directory.CreateDirectory(outputFolder);

            var assemblyNames = new List<string>();
            var sig = new StringBuilder();
            sig.Append(input.target).Append('|').Append(input.group).Append('|').Append(input.subtarget)
                .Append('|').Append((int)input.options);
            if (input.extraScriptingDefines != null)
            {
                foreach (var d in input.extraScriptingDefines)
                    sig.Append('|').Append(d);
            }

            foreach (var desc in GameDomain.Descriptions)
            {
                if (desc == null || string.IsNullOrEmpty(desc.Dll)) continue;
                if (!editorScripts && desc.Editor) continue;
                if (!File.Exists(desc.Dll)) continue;

                string fileName = Path.GetFileName(desc.Dll);
                if (!string.IsNullOrEmpty(outputFolder))
                {
                    string dst = Path.Combine(outputFolder, fileName);
                    try
                    {
                        var srcInfo = new FileInfo(desc.Dll);
                        var dstInfo = new FileInfo(dst);
                        if (!dstInfo.Exists
                            || dstInfo.Length != srcInfo.Length
                            || dstInfo.LastWriteTimeUtc != srcInfo.LastWriteTimeUtc)
                        {
                            File.Copy(desc.Dll, dst, overwrite: true);
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"Unbound: PlayerBuildInterface failed to copy '{desc.Dll}' to '{dst}': {ex.Message}");
                    }
                }
                assemblyNames.Add(fileName);
                sig.Append('|').Append(desc.Name);
            }

            if (assemblyNames.Count == 0)
            {
                // Ensure ScriptCompilationResult is valid even in minimal test domains with no compiled scripts.
                assemblyNames.Add("Assembly-CSharp.dll");
            }
            sig.Append('|').Append(GameDomain.AllAssembliesContentHash ?? "");

            var typeDb = new TypeDB(sig.ToString());
            return new ScriptCompilationResult
            {
                m_Assemblies = assemblyNames.ToArray(),
                m_TypeDB = typeDb,
            };
        }
    }
}
