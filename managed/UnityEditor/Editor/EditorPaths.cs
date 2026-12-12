using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Unbound.Runtime;

namespace UnityEditor.Utils
{
    /// <summary>The Editor's path helpers (internal; packages use them through
    /// InternalsVisibleTo-style access).</summary>
    internal static partial class Paths
    {
        internal static char[] invalidFilenameChars;

        static readonly char[] s_PathSeparators = { '\\', '/' };

        static Paths()
        {
            var uniqueChars = new HashSet<char>(Path.GetInvalidFileNameChars());
            uniqueChars.Add(Path.DirectorySeparatorChar);
            uniqueChars.Add(Path.AltDirectorySeparatorChar);
            invalidFilenameChars = uniqueChars.ToArray();
        }

        public static string Combine(params string[] components)
        {
            if (components.Length < 1) throw new ArgumentException("At least one component must be provided!");
            var path = components[0];
            for (int i = 1; i < components.Length; i++) path = Path.Combine(path, components[i]);
            return path;
        }

        public static string[] Split(string path) =>
            path.Split(Path.DirectorySeparatorChar).Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();

        public static string GetFileOrFolderName(string path)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Paths.GetFileOrFolderName");
                return default;
            }
            if (File.Exists(path))
                return Path.GetFileName(path);
            if (Directory.Exists(path))
            {
                string[] pathSplit = Split(path);
                return pathSplit[pathSplit.Length - 1];
            }
            throw new ArgumentException("Target '" + path + "' does not exist.");
        }

        public static string CreateTempDirectory()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Paths.CreateTempDirectory");
                return default;
            }
            for (int i = 0; i < 32; ++i)
            {
                string tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
                if (File.Exists(tempDirectory) || Directory.Exists(tempDirectory))
                    continue;
                Directory.CreateDirectory(tempDirectory);
                return tempDirectory;
            }
            throw new IOException("CreateTempDirectory failed");
        }

        public static string NormalizePath(this string path) =>
            Path.DirectorySeparatorChar == '\\' ? path.Replace('/', '\\') : path.Replace('\\', Path.DirectorySeparatorChar);

        public static string ConvertSeparatorsToWindows(this string path) => path.Replace('/', '\\');

        public static string ConvertSeparatorsToUnity(this string path) => path.Replace('\\', '/');

        public static string TrimTrailingSlashes(this string path) => path.TrimEnd('/', '\\');

        public static string GetPathRelativeToProjectDirectory(string filePath) =>
            string.Join("/", filePath.ConvertSeparatorsToUnity().TrimTrailingSlashes().Split('/').SkipWhile(s => s != "assets" && s != "Assets"));

        public static string SkipPathPrefix(string path, string prefix) =>
            path.StartsWith(prefix, StringComparison.Ordinal) ? path.Substring(prefix.Length + 1) : path;

        public static string UnifyDirectorySeparator(string path) =>
            path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

        public static bool AreEqual(string pathA, string pathB, bool ignoreCase)
        {
            if ((pathA == "" && pathB == "") || (Compat.EditorUtilsProgramMeasured && pathA == null && pathB == null))
                return true;
            if (string.IsNullOrEmpty(pathA) || string.IsNullOrEmpty(pathB)) return false;
            return string.Compare(Path.GetFullPath(pathA), Path.GetFullPath(pathB),
                ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) == 0;
        }

        public static bool CheckValidAssetPathAndThatDirectoryExists(string assetFilePath, string requiredExtensionWithDot)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Paths.CheckValidAssetPathAndThatDirectoryExists");
                return default;
            }
            if (!IsValidAssetPathWithErrorLogging(assetFilePath, requiredExtensionWithDot))
                return false;

            string dir = Path.GetDirectoryName(assetFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                UnityEngine.Debug.LogError("Parent directory must exist before creating asset at: " + assetFilePath);
                return false;
            }
            return true;
        }

        public static bool IsValidAssetPathWithErrorLogging(string assetPath, string requiredExtensionWithDot)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Paths.IsValidAssetPathWithErrorLogging");
                return default;
            }
            if (!IsValidAssetPath(assetPath, requiredExtensionWithDot, out string errorMsg))
            {
                UnityEngine.Debug.LogError(errorMsg);
                return false;
            }
            return true;
        }

        public static bool IsValidAssetPath(string assetPath)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Paths.IsValidAssetPath");
                return default;
            }
            return IsValidAssetPath(assetPath, null);
        }

        public static bool IsValidAssetPath(string assetPath, string requiredExtensionWithDot)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Paths.IsValidAssetPath");
                return default;
            }
            string errorMsg = null;
            return CheckIfAssetPathIsValid(assetPath, requiredExtensionWithDot, ref errorMsg);
        }

        public static bool IsValidAssetPath(string assetPath, string requiredExtensionWithDot, out string errorMsg)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                errorMsg = default;
                Stubs.NotImplemented("UnityEditor.Utils.Paths.IsValidAssetPath");
                return default;
            }
            errorMsg = string.Empty;
            return CheckIfAssetPathIsValid(assetPath, requiredExtensionWithDot, ref errorMsg);
        }

        static bool CheckIfAssetPathIsValid(string assetPath, string requiredExtensionWithDot, ref string errorMsg)
        {
            string fileName;
            try
            {
                if (string.IsNullOrEmpty(assetPath))
                {
                    if (errorMsg != null)
                        SetFullErrorMessage("Asset path is empty", assetPath, ref errorMsg);
                    return false;
                }

                // Unity 6000.0's Mono Path.GetFileName rejects invalid path characters (such as '\0')
                // with "Illegal characters in path."; .NET Core's Path.GetFileName does not throw.
                if (assetPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                {
                    if (errorMsg != null)
                        SetFullErrorMessage("Illegal characters in path.", assetPath, ref errorMsg);
                    return false;
                }

                fileName = Path.GetFileName(assetPath);
            }
            catch (Exception e)
            {
                if (errorMsg != null)
                    SetFullErrorMessage(e.Message, assetPath, ref errorMsg);
                return false;
            }

            return CheckIfFilenameIsValid(fileName, "asset name", requiredExtensionWithDot, ref errorMsg);
        }

        public static bool IsValidFilename(string assetPath)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Paths.IsValidFilename");
                return default;
            }
            return IsValidFilename(assetPath, null);
        }

        public static bool IsValidFilename(string assetPath, string requiredExtensionWithDot)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Paths.IsValidFilename");
                return default;
            }
            string errorMsg = null;
            return CheckIfFilenameIsValid(assetPath, "filename", requiredExtensionWithDot, ref errorMsg);
        }

        public static bool IsValidFilename(string assetPath, string requiredExtensionWithDot, out string errorMsg)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                errorMsg = default;
                Stubs.NotImplemented("UnityEditor.Utils.Paths.IsValidFilename");
                return default;
            }
            errorMsg = string.Empty;
            return CheckIfFilenameIsValid(assetPath, "filename", requiredExtensionWithDot, ref errorMsg);
        }

        static bool CheckIfFilenameIsValid(string fileName, string argumentName, string requiredExtensionWithDot, ref string errorMsg)
        {
            try
            {
                if (string.IsNullOrEmpty(fileName))
                {
                    if (errorMsg != null)
                        SetFullErrorMessage(string.Format("The {0} is empty", argumentName), fileName, ref errorMsg);
                    return false;
                }

                if (fileName.IndexOfAny(invalidFilenameChars) >= 0)
                {
                    if (errorMsg != null)
                        SetFullErrorMessage(string.Format("The {0} contains invalid characters", argumentName), fileName, ref errorMsg);
                    return false;
                }

                if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    if (errorMsg != null)
                        SetFullErrorMessage("Invalid characters in file name: ", fileName, ref errorMsg);
                    return false;
                }

                if (fileName.StartsWith(".", StringComparison.Ordinal))
                {
                    if (errorMsg != null)
                        SetFullErrorMessage(string.Format("Do not prefix {0} with '.'", argumentName), fileName, ref errorMsg);
                    return false;
                }

                if (fileName.StartsWith(" ", StringComparison.Ordinal))
                {
                    if (errorMsg != null)
                        SetFullErrorMessage(string.Format("Do not prefix {0} with white space", argumentName), fileName, ref errorMsg);
                    return false;
                }

                if (!string.IsNullOrEmpty(requiredExtensionWithDot))
                {
                    string extension = Path.GetExtension(fileName);
                    if (!string.Equals(extension, requiredExtensionWithDot, StringComparison.OrdinalIgnoreCase))
                    {
                        if (errorMsg != null)
                            SetFullErrorMessage(string.Format("Incorrect extension. Required extension is: '{0}'", requiredExtensionWithDot), fileName, ref errorMsg);
                        return false;
                    }
                }
            }
            catch (Exception e)
            {
                if (errorMsg != null)
                    SetFullErrorMessage(e.Message, fileName, ref errorMsg);
                return false;
            }
            return true;
        }

        static void SetFullErrorMessage(string error, string assetPath, ref string errorMsg) =>
            errorMsg = string.Format("Asset path error: '{0}' is not valid: {1}", ToLiteral(assetPath), error);

        static string ToLiteral(string input)
        {
            if (string.IsNullOrEmpty(input))
                return string.Empty;

            var literal = new StringBuilder(input.Length + 2);
            foreach (var c in input)
            {
                switch (c)
                {
                    case '\'': literal.Append(@"\'"); break;
                    case '\"': literal.Append("\\\""); break;
                    case '\\': literal.Append(@"\\"); break;
                    case '\0': literal.Append(@"\0"); break;
                    case '\a': literal.Append(@"\a"); break;
                    case '\b': literal.Append(@"\b"); break;
                    case '\f': literal.Append(@"\f"); break;
                    case '\n': literal.Append(@"\n"); break;
                    case '\r': literal.Append(@"\r"); break;
                    case '\t': literal.Append(@"\t"); break;
                    case '\v': literal.Append(@"\v"); break;
                    default:
                        if (c >= 0x20 && c <= 0x7e)
                        {
                            literal.Append(c);
                        }
                        else
                        {
                            literal.Append(@"\u");
                            literal.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        break;
                }
            }
            return literal.ToString();
        }

        public static string MakeValidFileName(string unsafeFileName)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Paths.MakeValidFileName");
                return default;
            }
            var normalizedFileName = unsafeFileName.Trim().Normalize(NormalizationForm.FormD);
            var stringBuilder = new StringBuilder();

            TextElementEnumerator charEnum = StringInfo.GetTextElementEnumerator(normalizedFileName);
            while (charEnum.MoveNext())
            {
                var c = charEnum.GetTextElement();
                if (c.Length == 1 && Array.IndexOf(invalidFilenameChars, c[0]) >= 0)
                    continue;
                var unicodeCategory = CharUnicodeInfo.GetUnicodeCategory(c, 0);
                if (unicodeCategory != UnicodeCategory.NonSpacingMark)
                    stringBuilder.Append(c);
            }
            return stringBuilder.ToString().Normalize(NormalizationForm.FormC);
        }

        public static string MakeRelativePath(string basePath, string filePath)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Paths.MakeRelativePath");
                return default;
            }
            var basePathComponents = basePath.Split(s_PathSeparators, StringSplitOptions.RemoveEmptyEntries);
            var filePathComponents = filePath.Split(s_PathSeparators, StringSplitOptions.RemoveEmptyEntries);

            int commonParts;
            for (commonParts = 0; commonParts < basePathComponents.Length && commonParts < filePathComponents.Length; commonParts++)
            {
                if (!string.Equals(basePathComponents[commonParts], filePathComponents[commonParts], StringComparison.OrdinalIgnoreCase))
                    break;
            }

            var relativePathParts = new List<string>();
            int parentDirCount = basePathComponents.Length - commonParts;
            for (int i = 0; i < parentDirCount; i++)
                relativePathParts.Add("..");
            for (int i = commonParts; i < filePathComponents.Length; i++)
                relativePathParts.Add(filePathComponents[i]);

            return string.Join("\\", relativePathParts);
        }
    }
}
