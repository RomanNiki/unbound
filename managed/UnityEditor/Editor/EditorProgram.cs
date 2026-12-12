using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor.Utils
{
    /// <summary>
    /// Background line reader for a child process stream, matching Unity 6000.0.71f1
    /// (<c>tests/projects/editorutilsprogram</c>).
    /// </summary>
    internal partial class ProcessOutputStreamReader : IDisposable
    {
        readonly Func<bool> hostProcessExited;
        readonly StreamReader stream;
        internal List<string> lines;
        readonly Thread thread;

        internal ProcessOutputStreamReader(Process p, StreamReader stream)
            : this(() => p.HasExited, stream)
        {
        }

        internal ProcessOutputStreamReader(Func<bool> hostProcessExited, StreamReader stream)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.ProcessOutputStreamReader.ctor");
                return;
            }
            this.hostProcessExited = hostProcessExited;
            this.stream = stream;
            lines = new List<string>();
            thread = new Thread(ThreadFunc) { IsBackground = true };
            thread.Start();
        }

        public void Dispose()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.ProcessOutputStreamReader.Dispose");
                return;
            }
            if (stream == null) return;
            lock (stream)
            {
                stream.Dispose();
            }
        }

        void ThreadFunc()
        {
            try
            {
                while (true)
                {
                    string line;
                    lock (stream)
                    {
                        if (stream == null || stream.BaseStream == null)
                            return;
                        line = stream.ReadLine();
                    }

                    if (line == null)
                        return;
                    lock (lines)
                    {
                        lines.Add(line);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                lock (lines)
                {
                    lines.Add("Could not read output because an ObjectDisposedException was thrown.");
                }
            }
        }

        internal string[] GetOutput()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.ProcessOutputStreamReader.GetOutput");
                return Array.Empty<string>();
            }
            if (hostProcessExited())
                thread.Join();
            lock (lines)
            {
                return lines.ToArray();
            }
        }
    }

    /// <summary>
    /// Internal external-process runner with redirected standard streams, matching Unity 6000.0.71f1
    /// (<c>tests/projects/editorutilsprogram</c>).
    /// </summary>
    internal partial class Program : IDisposable
    {
        const int k_SleepTimeoutMilliseconds = 10;

        ProcessOutputStreamReader _stdout;
        ProcessOutputStreamReader _stderr;
        Stream _stdin;
        public Process _process;

        protected Program()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.ctor");
                return;
            }
            _process = new Process();
        }

        public Program(ProcessStartInfo si) : this()
        {
            if (!Compat.EditorUtilsProgramMeasured) return;
            _process.StartInfo = si;
        }

        public void Start() => Start(null);

        public void Start(EventHandler exitCallback)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.Start");
                return;
            }
            if (exitCallback != null)
            {
                _process.EnableRaisingEvents = true;
                _process.Exited += exitCallback;
            }

            _process.StartInfo.RedirectStandardInput = true;
            _process.StartInfo.RedirectStandardError = true;
            _process.StartInfo.RedirectStandardOutput = true;
            _process.StartInfo.UseShellExecute = false;

            _process.Start();
            _stdout = new ProcessOutputStreamReader(_process, _process.StandardOutput);
            _stderr = new ProcessOutputStreamReader(_process, _process.StandardError);
            _stdin = _process.StandardInput.BaseStream;
        }

        public ProcessStartInfo GetProcessStartInfo()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.GetProcessStartInfo");
                return default;
            }
            return _process.StartInfo;
        }

        public void LogProcessStartInfo()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.LogProcessStartInfo");
                return;
            }
            foreach (string line in RetrieveProcessStartInfo())
                Console.WriteLine(line);
        }

        public List<string> RetrieveProcessStartInfo()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.RetrieveProcessStartInfo");
                return new List<string>();
            }
            return _process != null
                ? RetrieveProcessStartInfo(_process.StartInfo)
                : new List<string> { "Failed to retrieve process startInfo" };
        }

        static List<string> RetrieveProcessStartInfo(ProcessStartInfo si)
        {
            var args = si.Arguments ?? string.Empty;
            var processStartInfo = new List<string> { "Filename: " + si.FileName, "Arguments: " + args };

            foreach (DictionaryEntry envVar in si.EnvironmentVariables)
            {
                string key = envVar.Key?.ToString();
                if (key != null && key.StartsWith("MONO", StringComparison.Ordinal))
                    processStartInfo.Add($"{key}: {envVar.Value}");
            }

            int responsefileindex = args.IndexOf("Temp/UnityTempFile", StringComparison.Ordinal);
            if (responsefileindex > 0)
            {
                var responsefile = args.Substring(responsefileindex);
                processStartInfo.Add($"Responsefile: {responsefile} Contents: ");
                processStartInfo.Add(File.ReadAllText(responsefile));
            }

            return processStartInfo;
        }

        public string GetAllOutput()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.GetAllOutput");
                return default;
            }
            var sb = new StringBuilder();
            sb.AppendLine("stdout:");
            foreach (var s in GetStandardOutput())
                sb.AppendLine(s);
            sb.AppendLine("stderr:");
            foreach (var s in GetErrorOutput())
                sb.AppendLine(s);
            return sb.ToString();
        }

        public bool HasExited
        {
            get
            {
                if (!Compat.EditorUtilsProgramMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Utils.Program.HasExited");
                    return default;
                }
                if (_process == null)
                    throw new InvalidOperationException("You cannot call HasExited before calling Start");
                try
                {
                    return _process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            }
        }

        public int ExitCode
        {
            get
            {
                if (!Compat.EditorUtilsProgramMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Utils.Program.ExitCode");
                    return default;
                }
                return _process.ExitCode;
            }
        }

        public int Id
        {
            get
            {
                if (!Compat.EditorUtilsProgramMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Utils.Program.Id");
                    return default;
                }
                return _process.Id;
            }
        }

        public void Dispose()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.Dispose");
                return;
            }
            Kill();
            _process.Dispose();
            _stdin?.Dispose();
            _stdout?.Dispose();
            _stderr?.Dispose();
        }

        public void Kill()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.Kill");
                return;
            }
            if (!HasExited)
            {
                _process.Kill();
                _process.WaitForExit();
            }
        }

        public Stream GetStandardInput()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.GetStandardInput");
                return default;
            }
            return _stdin;
        }

        public string[] GetStandardOutput()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.GetStandardOutput");
                return Array.Empty<string>();
            }
            return _stdout.GetOutput();
        }

        public string GetStandardOutputAsString()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.GetStandardOutputAsString");
                return default;
            }
            return GetOutputAsString(GetStandardOutput());
        }

        public string[] GetErrorOutput()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.GetErrorOutput");
                return Array.Empty<string>();
            }
            return _stderr.GetOutput();
        }

        public string GetErrorOutputAsString()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.GetErrorOutputAsString");
                return default;
            }
            return GetOutputAsString(GetErrorOutput());
        }

        static string GetOutputAsString(string[] output)
        {
            var sb = new StringBuilder();
            foreach (var t in output)
                sb.AppendLine(t);
            return sb.ToString();
        }

        public void WaitForExit()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.WaitForExit");
                return;
            }
            if (Application.platform == RuntimePlatform.OSXEditor)
            {
                while (!_process.HasExited)
                    Thread.Sleep(k_SleepTimeoutMilliseconds);
            }
            else
            {
                _process.WaitForExit();
            }
        }

        public bool WaitForExit(int milliseconds)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.Program.WaitForExit");
                return default;
            }
            if (Application.platform == RuntimePlatform.OSXEditor)
            {
                var sw = Stopwatch.StartNew();
                while (!_process.HasExited && sw.ElapsedMilliseconds < milliseconds)
                    Thread.Sleep(k_SleepTimeoutMilliseconds);
                return _process.HasExited;
            }
            return _process.WaitForExit(milliseconds);
        }
    }
}
