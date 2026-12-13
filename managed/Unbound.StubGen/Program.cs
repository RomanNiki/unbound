using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Unbound.ApiTools;

namespace Unbound.StubGen;

static class Program
{
    static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            foreach (var line in ex.Message.Replace("\r\n", "\n").Split('\n'))
                Console.Error.WriteLine($"Unbound.StubGen : error UNBOUND001: {line}");
            return 1;
        }
    }

    static int Run(string[] args)
    {
        string family = UnityInstallationLocator.DefaultFamily;
        string implProject = "";
        string implSourceDir = "";
        string outputDir = "";
        string noStubsDll = "";
        string? unboundTarget = null;
        string dotnetExe = "dotnet";
        string? unityPath = null;
        string? scopeArg = null;
        string? noStubsDirName = null;
        var referenceImpls = new System.Collections.Generic.List<string>();
        var extraSourceDirs = new System.Collections.Generic.List<string>();
        bool requireApiReference = IsTruthy(Environment.GetEnvironmentVariable("UNBOUND_REQUIRE_API_REFERENCE"));
        bool verbose = IsTruthy(Environment.GetEnvironmentVariable("UNBOUND_STUBGEN_VERBOSE"));

        for (int i = 0; i < args.Length; i++)
        {
            string Next(string flag) =>
                i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {flag}");

            switch (args[i])
            {
                case "--family": family = Next("--family"); break;
                case "--impl-project": implProject = Next("--impl-project"); break;
                case "--impl-source-dir": implSourceDir = Next("--impl-source-dir"); break;
                case "--output-dir": outputDir = Next("--output-dir"); break;
                case "--nostubs-dll": noStubsDll = Next("--nostubs-dll"); break;
                case "--nostubs-dir-name": noStubsDirName = Next("--nostubs-dir-name"); break;
                case "--unbound-target": unboundTarget = Next("--unbound-target"); break;
                case "--dotnet": dotnetExe = Next("--dotnet"); break;
                case "--unity": unityPath = Next("--unity"); break;
                case "--scope": scopeArg = Next("--scope"); break;
                case "--ref-impl": referenceImpls.Add(Next("--ref-impl")); break;
                case "--extra-source-dir": extraSourceDirs.Add(Next("--extra-source-dir")); break;
                case "--require-api-reference": requireApiReference = true; break;
                case "--verbose": verbose = true; break;
                default: throw new ArgumentException($"Unknown argument: {args[i]}");
            }
        }

        if (string.IsNullOrWhiteSpace(implProject))
            throw new ArgumentException("--impl-project is required");
        if (string.IsNullOrWhiteSpace(implSourceDir))
            implSourceDir = Path.GetDirectoryName(Path.GetFullPath(implProject)) ?? "";
        if (string.IsNullOrWhiteSpace(outputDir))
            throw new ArgumentException("--output-dir is required");
        if (string.IsNullOrWhiteSpace(noStubsDll))
            throw new ArgumentException("--nostubs-dll is required");

        var scope = StubGenerator.ParseScope(scopeArg);
        var reference = UnityInstallationLocator.Locate(family, unityPath, requireApiReference);

        var result = StubGenerationCache.EnsureGenerated(new StubGenerationCache.EnsureOptions
        {
            ReleaseFamily = family,
            UnityManagedEngineDir = reference.ManagedEngineDir,
            PlatformModules = reference.PlatformModules,
            ImplSourceDir = implSourceDir,
            ExtraSourceDirs = extraSourceDirs,
            ImplProjectPath = implProject,
            OutputDir = outputDir,
            Scope = scope,
            ReferenceImplAssemblies = referenceImpls,
            Log = message => Console.Error.WriteLine($"Unbound.StubGen: {message}"),
            BuildNoStubsAssembly = () => BuildNoStubs(dotnetExe, implProject, family, noStubsDll, unboundTarget, noStubsDirName, referenceImpls),
        });

        if (verbose)
        {
            var mode = result.CacheHit ? "cache hit" : $"generated ({result.ChangedFiles} changed)";
            Console.Error.WriteLine(
                $"Unbound.StubGen: family={family} {mode} files={result.FileCount} " +
                $"ms={result.ElapsedMilliseconds} source={reference.DataDir}");
        }
        return 0;
    }

    static string BuildNoStubs(
        string dotnetExe,
        string implProject,
        string family,
        string expectedDll,
        string? unboundTarget,
        string? noStubsDirName,
        System.Collections.Generic.IReadOnlyList<string> referenceImpls)
    {
        var psi = new ProcessStartInfo
        {
            FileName = dotnetExe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("Debug");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("q");
        psi.ArgumentList.Add("-nologo");
        psi.ArgumentList.Add("-clp:ErrorsOnly");
        psi.ArgumentList.Add("-nr:false");
        psi.ArgumentList.Add("-p:UnboundNoStubs=true");
        psi.ArgumentList.Add("-p:UnboundSkipStubGen=true");
        psi.ArgumentList.Add($"-p:UnboundNoStubsProject={Path.GetFileNameWithoutExtension(implProject)}");
        if (!string.IsNullOrWhiteSpace(noStubsDirName))
            psi.ArgumentList.Add($"-p:UnboundNoStubsDirName={noStubsDirName}");
        psi.ArgumentList.Add($"-p:UnboundStubFamily={family}");
        if (referenceImpls.Count > 0 && File.Exists(referenceImpls[0]))
            psi.ArgumentList.Add($"-p:UnboundPrebuiltEngineDll={Path.GetFullPath(referenceImpls[0])}");
        if (!string.IsNullOrWhiteSpace(unboundTarget))
        {
            var fullTarget = Path.GetFullPath(unboundTarget);
            var normalized = fullTarget.EndsWith(Path.DirectorySeparatorChar) || fullTarget.EndsWith(Path.AltDirectorySeparatorChar)
                ? fullTarget
                : fullTarget + Path.DirectorySeparatorChar;
            psi.ArgumentList.Add($"-p:UnboundTarget={normalized}");
        }
        psi.ArgumentList.Add(implProject);

        // Clear MSBuild/Cargo/MSVC vars that should not leak into the nested no-stubs build
        // (vcvarsall.bat sets Platform=x64, which redirects MSBuild OutputPath under x64/).
        psi.Environment.Remove("MSBUILD_EXE_PATH");
        psi.Environment.Remove("MSBuildSDKsPath");
        psi.Environment.Remove("Platform");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{dotnetExe}'.");
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            var output = (stdout.ToString() + stderr.ToString()).Trim();
            var suffix = string.IsNullOrEmpty(output) ? "" : "\n" + output;
            throw new InvalidOperationException(
                $"Building {implProject} without stubs (-p:UnboundNoStubs=true) failed (exit {process.ExitCode}).{suffix}");
        }
        var resolvedDll = Path.GetFullPath(expectedDll);
        if (!File.Exists(resolvedDll))
        {
            throw new FileNotFoundException(
                $"No-stubs build succeeded but did not produce '{resolvedDll}'.", resolvedDll);
        }
        return resolvedDll;
    }

    static bool IsTruthy(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase);
}
