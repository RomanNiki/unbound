using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace UnityEditorInternal
{
    public partial class InternalEditorUtility
    {
        static readonly char[] s_InvalidFileNameCharacters = Path.GetInvalidFileNameChars();

        public static bool IsValidFileName(string filename) =>
            !string.IsNullOrEmpty(filename) && filename == RemoveInvalidCharsFromFileName(filename, false);

        public static string RemoveInvalidCharsFromFileName(string filename, bool logIfInvalidChars)
        {
            if (string.IsNullOrEmpty(filename)) return filename;
            filename = filename.Trim();
            int firstInvalid = filename.IndexOfAny(s_InvalidFileNameCharacters);
            if (firstInvalid < 0) return filename;

            var cleaned = new StringBuilder(filename.Length);
            cleaned.Append(filename, 0, firstInvalid);
            for (int i = firstInvalid + 1; i < filename.Length; i++)
                if (Array.IndexOf(s_InvalidFileNameCharacters, filename[i]) < 0)
                    cleaned.Append(filename[i]);

            if (logIfInvalidChars)
            {
                string invalid = GetDisplayStringOfInvalidCharsOfFileName(filename);
                string plural = invalid.Length > 1 ? "s" : "";
                Debug.LogWarningFormat("A filename cannot contain the following character{0}:  {1}", plural, invalid);
            }
            return cleaned.ToString();
        }

        public static string GetDisplayStringOfInvalidCharsOfFileName(string filename)
        {
            if (string.IsNullOrEmpty(filename)) return "";
            int firstInvalid = filename.IndexOfAny(s_InvalidFileNameCharacters);
            if (firstInvalid < 0) return "";

            var seen = new HashSet<char>();
            var invalid = new StringBuilder();
            for (int i = firstInvalid; i < filename.Length; i++)
            {
                char c = filename[i];
                if (Array.IndexOf(s_InvalidFileNameCharacters, c) < 0 || !seen.Add(c))
                    continue;
                if (invalid.Length > 0) invalid.Append(' ');
                invalid.Append(c);
            }
            return invalid.ToString();
        }
    }
}
