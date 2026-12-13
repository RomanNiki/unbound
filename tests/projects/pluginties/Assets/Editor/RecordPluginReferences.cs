using System;
using System.IO;
using System.Linq;
using UnityEditor.Compilation;

public static class RecordPluginReferences
{
    public static void Record()
    {
        Write(Environment.GetEnvironmentVariable("PLUGIN_TIES_OUT"), AssembliesType.Editor);
        var playerOut = Environment.GetEnvironmentVariable("PLUGIN_TIES_PLAYER_OUT");
        if (!string.IsNullOrEmpty(playerOut))
            Write(playerOut, AssembliesType.Player);
    }

    static void Write(string outputPath, AssembliesType type)
    {
        using var output = File.CreateText(outputPath);
        foreach (var assembly in CompilationPipeline.GetAssemblies(type)
                     .OrderBy(a => a.name, StringComparer.Ordinal))
        {
            foreach (var referencePath in assembly.compiledAssemblyReferences
                         .Where(p => Path.GetFileName(p).StartsWith("ProbeTie", StringComparison.Ordinal))
                         .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal))
                output.WriteLine($"{assembly.name}\t{referencePath}");
        }
        output.WriteLine("complete");
    }
}
