namespace UnityEditor
{
    internal partial interface IFileOpenInfo
    {
        string FilePath { get; set; }
        int LineNumber { get; set; }
    }

    /// <summary>File and line target passed to code-editor open hooks (matches Unity 6000.0.71f1,
    /// tests/projects/editorsettings fileopen.*: defaults to empty path and line 1).</summary>
    internal partial class FileOpenInfo : IFileOpenInfo
    {
        public FileOpenInfo() { }

        public string FilePath { get; set; } = "";
        public int LineNumber { get; set; } = 1;
    }
}
