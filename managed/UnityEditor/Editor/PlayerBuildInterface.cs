using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using UnityEditor.Compilation;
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
            Array.AsReadOnly(m_Assemblies);

        public TypeDB typeDB => m_TypeDB;
    }

    [Serializable]
    public partial class TypeDB : ISerializable, IDisposable
    {
        string m_Signature = "";
        Hash128 m_Hash;
        Dictionary<string, string> m_TypeSignatures = new Dictionary<string, string>(StringComparer.Ordinal);

        internal TypeDB() { }

        internal TypeDB(string signature, Dictionary<string, string> typeSignatures = null)
        {
            m_TypeSignatures = typeSignatures != null
                ? new Dictionary<string, string>(typeSignatures, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            m_Signature = BuildCanonicalPayload(signature ?? "", m_TypeSignatures);
            m_Hash = Hash128.Compute(m_Signature);
        }

        protected TypeDB(SerializationInfo info, StreamingContext context)
        {
            if (info != null)
            {
                try { DeserializeFromJson(info.GetString("signature") ?? ""); }
                catch
                {
                    m_Signature = "";
                    m_TypeSignatures.Clear();
                    m_Hash = default;
                }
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
                m_TypeSignatures.Clear();
            }
        }

        public Hash128 GetHash128() => m_Hash;

        internal int TypeCount => m_TypeSignatures.Count;

        internal bool TryGetTypeSignature(Type type, out string signature)
        {
            signature = null;
            if (type == null || m_TypeSignatures.Count == 0) return false;
            string asmName = type.Assembly?.GetName().Name ?? "";
            string fullName = type.FullName ?? type.Name;
            if (!string.IsNullOrEmpty(asmName) && m_TypeSignatures.TryGetValue(asmName + "::" + fullName, out signature))
                return true;
            return m_TypeSignatures.TryGetValue(fullName, out signature);
        }

        internal string SerializeToJson() => m_Signature;

        internal void DeserializeFromJson(string data)
        {
            m_TypeSignatures.Clear();
            m_Signature = data ?? "";
            if (!string.IsNullOrEmpty(data) && data.Length > 0 && data[0] == '{')
            {
                try
                {
                    using var doc = JsonDocument.Parse(data);
                    if (doc.RootElement.TryGetProperty("types", out var typesEl) && typesEl.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in typesEl.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String)
                                m_TypeSignatures[prop.Name] = prop.Value.GetString() ?? "";
                        }
                    }
                }
                catch { }
            }
            m_Hash = Hash128.Compute(m_Signature);
        }

        internal byte[] SerializeToBinary() => Encoding.UTF8.GetBytes(m_Signature ?? "");

        internal void DeserializeFromBinary([System.Runtime.InteropServices.Out] byte[] data)
        {
            DeserializeFromJson(data != null ? Encoding.UTF8.GetString(data) : "");
        }

        static string BuildCanonicalPayload(string header, Dictionary<string, string> typeSignatures)
        {
            if (typeSignatures == null || typeSignatures.Count == 0)
                return header;
            var sorted = new SortedDictionary<string, string>(typeSignatures, StringComparer.Ordinal);
            return JsonSerializer.Serialize(new
            {
                header,
                types = sorted,
            });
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

        /// <summary>Host/test hook compiling player script assemblies for the requested
        /// <see cref="ScriptCompilationSettings"/> without <c>UNITY_EDITOR</c> (unless
        /// <paramref name="editorScripts"/> is true), returning full paths to the compiled DLLs
        /// or null when no host compiler is attached.</summary>
        internal static Func<ScriptCompilationSettings, bool, IReadOnlyList<string>> s_CompilePlayerScripts;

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
            var outputDllPaths = new List<string>();
            var sig = new StringBuilder();
            sig.Append(input.target).Append('|').Append(input.group).Append('|').Append(input.subtarget)
                .Append('|').Append((int)input.options).Append('|').Append(editorScripts ? "editor" : "player");
            if (input.extraScriptingDefines != null)
            {
                var sortedDefines = input.extraScriptingDefines
                    .Where(d => !string.IsNullOrWhiteSpace(d))
                    .Select(d => d.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(d => d, StringComparer.Ordinal);
                foreach (var d in sortedDefines)
                    sig.Append('|').Append(d);
            }

            bool ranHostCompiler = false;
            bool prevCompiling = CompilationPipeline.s_IsCompiling;
            CompilationPipeline.s_IsCompiling = true;
            try
            {
                IReadOnlyList<string> compiledDlls = null;
                if (s_CompilePlayerScripts != null)
                {
                    compiledDlls = s_CompilePlayerScripts(input, editorScripts);
                    ranHostCompiler = compiledDlls != null;
                }

                if (compiledDlls != null)
                {
                    foreach (var dllPath in compiledDlls)
                    {
                        if (string.IsNullOrEmpty(dllPath) || !File.Exists(dllPath)) continue;
                        string fileName = Path.GetFileName(dllPath);
                        string effectivePath = CopyAssemblyToOutput(dllPath, outputFolder, fileName);
                        assemblyNames.Add(fileName);
                        outputDllPaths.Add(effectivePath);
                        sig.Append('|').Append(Path.GetFileNameWithoutExtension(fileName));
                    }
                }
                else
                {
                    foreach (var desc in GameDomain.Descriptions)
                    {
                        if (desc == null || string.IsNullOrEmpty(desc.Dll)) continue;
                        if (!editorScripts && desc.Editor) continue;
                        if (!File.Exists(desc.Dll)) continue;

                        string fileName = Path.GetFileName(desc.Dll);
                        string effectivePath = CopyAssemblyToOutput(desc.Dll, outputFolder, fileName);
                        assemblyNames.Add(fileName);
                        outputDllPaths.Add(effectivePath);
                        sig.Append('|').Append(desc.Name);
                    }
                }
            }
            finally
            {
                CompilationPipeline.s_IsCompiling = prevCompiling;
            }

            if (ExtraTypesProvider != null)
            {
                try
                {
                    var extras = ExtraTypesProvider();
                    if (extras != null)
                    {
                        foreach (var extra in extras.Where(e => !string.IsNullOrEmpty(e)).OrderBy(e => e, StringComparer.Ordinal))
                            sig.Append("|extra:").Append(extra);
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"Unbound: PlayerBuildInterface ExtraTypesProvider failed: {ex.Message}");
                }
            }

            var typeSignatures = ExtractSerializedTypeSignatures(outputDllPaths);

            if (assemblyNames.Count == 0 && !ranHostCompiler)
                assemblyNames.Add("Assembly-CSharp.dll");
            if (outputDllPaths.Count == 0 && !ranHostCompiler)
                sig.Append('|').Append(GameDomain.AllAssembliesContentHash ?? "");

            var typeDb = new TypeDB(sig.ToString(), typeSignatures);
            return new ScriptCompilationResult
            {
                m_Assemblies = assemblyNames.ToArray(),
                m_TypeDB = typeDb,
            };
        }

        static string CopyAssemblyToOutput(string srcDll, string outputFolder, string fileName)
        {
            if (string.IsNullOrEmpty(outputFolder)) return srcDll;
            string dst = Path.Combine(outputFolder, fileName);
            try
            {
                if (!string.Equals(Path.GetFullPath(srcDll), Path.GetFullPath(dst), StringComparison.Ordinal))
                {
                    var srcInfo = new FileInfo(srcDll);
                    var dstInfo = new FileInfo(dst);
                    if (!dstInfo.Exists
                        || dstInfo.Length != srcInfo.Length
                        || dstInfo.LastWriteTimeUtc != srcInfo.LastWriteTimeUtc)
                    {
                        File.Copy(srcDll, dst, overwrite: true);
                    }
                }
                return dst;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"Unbound: PlayerBuildInterface failed to copy '{srcDll}' to '{dst}': {ex.Message}");
                return srcDll;
            }
        }

        static Dictionary<string, string> ExtractSerializedTypeSignatures(List<string> dllPaths)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (dllPaths == null || dllPaths.Count == 0) return result;
            var sigProvider = new MetadataTypeNameProvider();
            for (int i = 0; i < dllPaths.Count; i++)
            {
                var path = dllPaths[i];
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                try
                {
                    using var stream = File.OpenRead(path);
                    using var pe = new PEReader(stream);
                    if (!pe.HasMetadata) continue;
                    var reader = pe.GetMetadataReader();
                    string asmName = reader.GetString(reader.GetAssemblyDefinition().Name);
                    foreach (var tdHandle in reader.TypeDefinitions)
                    {
                        var td = reader.GetTypeDefinition(tdHandle);
                        string name = reader.GetString(td.Name);
                        if (string.IsNullOrEmpty(name) || name == "<Module>" || name.StartsWith("<", StringComparison.Ordinal))
                            continue;
                        string fullName = BuildTypeFullName(reader, tdHandle);
                        var sb = new StringBuilder();
                        sb.Append(asmName).Append("::").Append(fullName);
                        bool anyField = false;
                        foreach (var fHandle in td.GetFields())
                        {
                            var f = reader.GetFieldDefinition(fHandle);
                            if ((f.Attributes & FieldAttributes.Static) != 0) continue;
#pragma warning disable SYSLIB0050
                            if ((f.Attributes & FieldAttributes.NotSerialized) != 0) continue;
#pragma warning restore SYSLIB0050
                            bool isPublic = (f.Attributes & FieldAttributes.FieldAccessMask) == FieldAttributes.Public;
                            if (!isPublic && !HasSerializeAttribute(reader, f)) continue;
                            string fieldName = reader.GetString(f.Name);
                            string fieldType = f.DecodeSignature(sigProvider, genericContext: null);
                            sb.Append(';').Append(fieldName).Append(':').Append(fieldType);
                            anyField = true;
                        }
#pragma warning disable SYSLIB0050
                        if (anyField || (td.Attributes & TypeAttributes.Serializable) != 0 || IsUnityObjectBase(reader, td))
#pragma warning restore SYSLIB0050
                        {
                            string entry = sb.ToString();
                            result[asmName + "::" + fullName] = entry;
                            if (!result.ContainsKey(fullName))
                                result[fullName] = entry;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"Unbound: PlayerBuildInterface TypeDB inspection skipped '{path}': {ex.Message}");
                }
            }
            return result;
        }

        static bool HasSerializeAttribute(MetadataReader reader, FieldDefinition field)
        {
            foreach (var caHandle in field.GetCustomAttributes())
            {
                var ca = reader.GetCustomAttribute(caHandle);
                string attrName = GetAttributeTypeName(reader, ca.Constructor);
                if (attrName == "UnityEngine.SerializeField" || attrName == "UnityEngine.SerializeReference")
                    return true;
            }
            return false;
        }

        static bool IsUnityObjectBase(MetadataReader reader, TypeDefinition td)
        {
            if (td.BaseType.IsNil) return false;
            string baseName = GetEntityFullName(reader, td.BaseType);
            return baseName == "UnityEngine.MonoBehaviour"
                || baseName == "UnityEngine.ScriptableObject"
                || baseName == "UnityEngine.Object";
        }

        static string GetAttributeTypeName(MetadataReader reader, EntityHandle ctor)
        {
            if (ctor.Kind == HandleKind.MemberReference)
            {
                var mr = reader.GetMemberReference((MemberReferenceHandle)ctor);
                return GetEntityFullName(reader, mr.Parent);
            }
            if (ctor.Kind == HandleKind.MethodDefinition)
            {
                var md = reader.GetMethodDefinition((MethodDefinitionHandle)ctor);
                var td = reader.GetTypeDefinition(md.GetDeclaringType());
                string ns = reader.GetString(td.Namespace);
                string n = reader.GetString(td.Name);
                return string.IsNullOrEmpty(ns) ? n : ns + "." + n;
            }
            return "";
        }

        static string BuildTypeFullName(MetadataReader reader, TypeDefinitionHandle handle)
        {
            var td = reader.GetTypeDefinition(handle);
            string name = reader.GetString(td.Name);
            var declaring = td.GetDeclaringType();
            if (!declaring.IsNil)
                return BuildTypeFullName(reader, declaring) + "+" + name;
            string ns = reader.GetString(td.Namespace);
            return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
        }

        static string GetEntityFullName(MetadataReader reader, EntityHandle handle)
        {
            if (handle.Kind == HandleKind.TypeReference)
            {
                var tr = reader.GetTypeReference((TypeReferenceHandle)handle);
                string ns = reader.GetString(tr.Namespace);
                string n = reader.GetString(tr.Name);
                return string.IsNullOrEmpty(ns) ? n : ns + "." + n;
            }
            if (handle.Kind == HandleKind.TypeDefinition)
            {
                var td = reader.GetTypeDefinition((TypeDefinitionHandle)handle);
                string ns = reader.GetString(td.Namespace);
                string n = reader.GetString(td.Name);
                return string.IsNullOrEmpty(ns) ? n : ns + "." + n;
            }
            return "";
        }

        sealed class MetadataTypeNameProvider : ISignatureTypeProvider<string, object>
        {
            public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[]";
            public string GetByReferenceType(string elementType) => elementType + "&";
            public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
            public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) =>
                genericType + "<" + string.Join(",", typeArguments) + ">";
            public string GetGenericMethodParameter(object genericContext, int index) => "!!" + index;
            public string GetGenericTypeParameter(object genericContext, int index) => "!" + index;
            public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
            public string GetPinnedType(string elementType) => elementType;
            public string GetPointerType(string elementType) => elementType + "*";
            public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
            public string GetSZArrayType(string elementType) => elementType + "[]";
            public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
                BuildTypeFullName(reader, handle);
            public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
                GetEntityFullName(reader, handle);
            public string GetTypeFromSpecification(MetadataReader reader, object genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
                reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        }
    }
}
