using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;

namespace UnifierTSL.Publisher;

public class PluginsBuilder(string RelativePluginProjectDir)
{
    public ImmutableArray<string> BuildPlugins(string rid) {
        var solutionDir = Utils.Solution.SolutionRoot;

        var pluginDir = Path.Combine(solutionDir, RelativePluginProjectDir);
        var pluginDirInfo = new DirectoryInfo(pluginDir);

        var projects = pluginDirInfo
            .GetDirectories()
            .SelectMany(d => d.GetFiles("*.csproj"))
            .ToList();

        return Build(rid, solutionDir, projects);
    }
    public ImmutableArray<string> BuildPlugins(string rid, params IReadOnlyList<string> excludedProjectNames) {
        var solutionDir = Utils.Solution.SolutionRoot;

        var excluded = new HashSet<string>(excludedProjectNames, StringComparer.OrdinalIgnoreCase);
        var pluginDir = Path.Combine(solutionDir, RelativePluginProjectDir);
        var pluginDirInfo = new DirectoryInfo(pluginDir);

        List<FileInfo> projects = [];

        foreach (var project in pluginDirInfo.GetDirectories().SelectMany(d => d.GetFiles("*.csproj"))) {
            var name = Path.GetFileNameWithoutExtension(project.Name);
            if (excluded.Contains(name)) {
                continue;
            }
            projects.Add(project);
        }

        return Build(rid, solutionDir, projects);
    }

    static ImmutableArray<string> Build(string rid, string solutionDir, List<FileInfo> projects) {
        List<string> files = [];

        for (int i = 0; i < projects.Count; i++) {
            var project = projects[i];
            var relativePath = Path.GetRelativePath(solutionDir, project.FullName);
            var projectName = Path.GetFileNameWithoutExtension(project.Name);
            var outputDir = Path.Combine(Utils.Solution.DefaultOutputPath, "plugins-publish", projectName);

            if (Directory.Exists(outputDir)) {
                Directory.Delete(outputDir, recursive: true);
            }
            Directory.CreateDirectory(outputDir);

            var startInfo = new ProcessStartInfo {
                FileName = "dotnet",
                Arguments = $"build \"{project.FullName}\" -c {Utils.Solution.configuration} -o \"{outputDir}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.Default,
                StandardOutputEncoding = Encoding.Default,
            };

            using var process = new Process { StartInfo = startInfo };
            process.Start();

            Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
            Task<string> errorTask = process.StandardError.ReadToEndAsync();

            process.WaitForExit();

            string output = outputTask.GetAwaiter().GetResult();
            string error = errorTask.GetAwaiter().GetResult();

            if (process.ExitCode != 0) {
                throw new InvalidOperationException(
                    $"Failed to publish {relativePath}: {error}\nStdout: {output}");
            }

            var assemblyPath = Path.Combine(outputDir, projectName + ".dll");
            if (!File.Exists(assemblyPath)) {
                throw new InvalidOperationException($"Build output is missing {assemblyPath}");
            }
            files.Add(assemblyPath);

            var symbolsPath = Path.Combine(outputDir, projectName + ".pdb");
            if (File.Exists(symbolsPath)) {
                files.Add(symbolsPath);
            }
        }

        return [.. files];
    }
}
