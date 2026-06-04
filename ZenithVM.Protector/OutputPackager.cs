using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ZenithVM.Protector
{
    public static class OutputPackager
    {
        private enum RuntimeFlavor
        {
            ModernDotNet,
            NetFramework
        }

        private static readonly string[] RuntimeDllFiles =
        {
            "ZenithVM.VM.dll",
            "ZenithVM.Shared.dll",
            "ZenithVM.Core.dll"
        };

        private static readonly string[] RuntimePdbFiles =
        {
            "ZenithVM.VM.pdb",
            "ZenithVM.Shared.pdb",
            "ZenithVM.Core.pdb"
        };

        public static string ResolveManagedInputPath(string inputPath, Action<string>? log = null)
        {
            if (!File.Exists(inputPath))
                throw new FileNotFoundException($"Input file not found: {inputPath}");

            if (!inputPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return inputPath;

            string sideBySideDll = Path.ChangeExtension(inputPath, ".dll");
            if (!File.Exists(sideBySideDll))
                return inputPath;

            log?.Invoke($"Detected apphost executable, switching to managed DLL: {Path.GetFileName(sideBySideDll)}");
            return sideBySideDll;
        }

        public static void CopySupportFiles(
            string originalInputPath,
            string managedInputPath,
            string outputDir,
            bool includeSymbols,
            Action<string>? log = null)
        {
            Directory.CreateDirectory(outputDir);

            CopySidecarIfExists(managedInputPath, outputDir, ".runtimeconfig.json", log);
            CopySidecarIfExists(managedInputPath, outputDir, ".deps.json", log);
            if (includeSymbols)
            {
                CopySidecarIfExists(managedInputPath, outputDir, ".pdb", log);
            }
            else
            {
                RemoveSidecarIfExists(managedInputPath, outputDir, ".pdb", log);
            }

            if (!string.Equals(originalInputPath, managedInputPath, StringComparison.OrdinalIgnoreCase))
            {
                string originalExe = Path.ChangeExtension(originalInputPath, ".exe");
                if (File.Exists(originalExe))
                {
                    string destExe = Path.Combine(outputDir, Path.GetFileName(originalExe));
                    File.Copy(originalExe, destExe, overwrite: true);
                    log?.Invoke($"Copied launcher: {Path.GetFileName(originalExe)}");
                }
            }

            RuntimeFlavor flavor = DetectRuntimeFlavor(managedInputPath);
            log?.Invoke(flavor == RuntimeFlavor.NetFramework
                ? "Target runtime detected: .NET Framework (using net472 VM runtime)."
                : "Target runtime detected: modern .NET (using net9 VM runtime).");

            CopyZenithRuntime(outputDir, flavor, includeSymbols, log);
            PatchDepsFileIfPresent(managedInputPath, outputDir, log);
        }

        private static RuntimeFlavor DetectRuntimeFlavor(string managedInputPath)
        {
            // .NET Framework apps generally do not ship *.runtimeconfig.json.
            string runtimeConfigPath = Path.ChangeExtension(managedInputPath, ".runtimeconfig.json");
            return File.Exists(runtimeConfigPath) ? RuntimeFlavor.ModernDotNet : RuntimeFlavor.NetFramework;
        }

        private static void CopyZenithRuntime(string outputDir, RuntimeFlavor flavor, bool includeSymbols, Action<string>? log)
        {
            string baseDir = AppContext.BaseDirectory;
            string[] runtimeDirs = flavor switch
            {
                RuntimeFlavor.NetFramework => new[]
                {
                    Path.Combine(baseDir, "runtime", "net472")
                },
                _ => new[]
                {
                    baseDir
                }
            };

            string[] runtimeFiles = includeSymbols
                ? RuntimeDllFiles.Concat(RuntimePdbFiles).ToArray()
                : RuntimeDllFiles;

            string[] missingRequiredFiles = RuntimeDllFiles.ToArray();

            foreach (var file in runtimeFiles)
            {
                string? source = runtimeDirs
                    .Select(d => Path.Combine(d, file))
                    .FirstOrDefault(File.Exists);

                if (source == null)
                    continue;

                string destination = Path.Combine(outputDir, file);
                File.Copy(source, destination, overwrite: true);
                log?.Invoke($"Copied runtime dependency: {file}");

                missingRequiredFiles = missingRequiredFiles
                    .Where(x => !x.Equals(file, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }

            if (missingRequiredFiles.Length > 0)
            {
                string requiredFlavor = flavor == RuntimeFlavor.NetFramework ? "net472" : "net9.0";
                throw new FileNotFoundException(
                    $"Missing required Zenith runtime files for {requiredFlavor}: {string.Join(", ", missingRequiredFiles)}");
            }

            if (!includeSymbols)
            {
                foreach (var pdb in RuntimePdbFiles)
                    DeleteIfExists(Path.Combine(outputDir, pdb), log);
            }
        }

        private static void CopySidecarIfExists(string sourceAssemblyPath, string outputDir, string sidecarExt, Action<string>? log)
        {
            string source = Path.ChangeExtension(sourceAssemblyPath, sidecarExt);
            if (!File.Exists(source))
                return;

            string destination = Path.Combine(outputDir, Path.GetFileName(source));
            File.Copy(source, destination, overwrite: true);
            log?.Invoke($"Copied {Path.GetFileName(source)}");
        }

        private static void RemoveSidecarIfExists(string sourceAssemblyPath, string outputDir, string sidecarExt, Action<string>? log)
        {
            string destination = Path.Combine(outputDir, Path.GetFileName(Path.ChangeExtension(sourceAssemblyPath, sidecarExt)));
            DeleteIfExists(destination, log);
        }

        private static void DeleteIfExists(string path, Action<string>? log)
        {
            if (!File.Exists(path))
                return;

            File.Delete(path);
            log?.Invoke($"Removed {Path.GetFileName(path)}");
        }

        private static void PatchDepsFileIfPresent(string managedInputPath, string outputDir, Action<string>? log)
        {
            string depsPath = Path.Combine(outputDir, Path.GetFileNameWithoutExtension(managedInputPath) + ".deps.json");
            if (!File.Exists(depsPath))
                return;

            var root = JsonNode.Parse(File.ReadAllText(depsPath)) as JsonObject;
            if (root == null)
                return;

            string? runtimeTargetName = root["runtimeTarget"]?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(runtimeTargetName))
                return;

            var targets = root["targets"] as JsonObject ?? new JsonObject();
            root["targets"] = targets;
            var targetGraph = targets[runtimeTargetName] as JsonObject ?? new JsonObject();
            targets[runtimeTargetName] = targetGraph;

            var libraries = root["libraries"] as JsonObject ?? new JsonObject();
            root["libraries"] = libraries;

            string appKey = libraries.Select(kvp => kvp.Key).FirstOrDefault() ?? (Path.GetFileNameWithoutExtension(managedInputPath) + "/1.0.0");
            var appNode = targetGraph[appKey] as JsonObject ?? new JsonObject();
            targetGraph[appKey] = appNode;
            var appDependencies = appNode["dependencies"] as JsonObject ?? new JsonObject();
            appNode["dependencies"] = appDependencies;
            appDependencies["ZenithVM.VM"] = "1.0.0";

            EnsureTargetLibrary(targetGraph, "ZenithVM.VM/1.0.0", "ZenithVM.VM.dll", new[] { "ZenithVM.Shared", "ZenithVM.Core" });
            EnsureTargetLibrary(targetGraph, "ZenithVM.Shared/1.0.0", "ZenithVM.Shared.dll");
            EnsureTargetLibrary(targetGraph, "ZenithVM.Core/1.0.0", "ZenithVM.Core.dll");

            EnsureLibraryMetadata(libraries, "ZenithVM.VM/1.0.0");
            EnsureLibraryMetadata(libraries, "ZenithVM.Shared/1.0.0");
            EnsureLibraryMetadata(libraries, "ZenithVM.Core/1.0.0");

            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(depsPath, root.ToJsonString(options));
            log?.Invoke($"Patched {Path.GetFileName(depsPath)} with ZenithVM runtime dependencies.");
        }

        private static void EnsureTargetLibrary(JsonObject targetGraph, string libraryKey, string runtimeFile, string[]? dependencies = null)
        {
            var node = targetGraph[libraryKey] as JsonObject ?? new JsonObject();
            targetGraph[libraryKey] = node;

            var runtimeNode = node["runtime"] as JsonObject ?? new JsonObject();
            node["runtime"] = runtimeNode;
            runtimeNode[runtimeFile] = runtimeNode[runtimeFile] ?? new JsonObject();

            if (dependencies != null && dependencies.Length > 0)
            {
                var depsNode = node["dependencies"] as JsonObject ?? new JsonObject();
                node["dependencies"] = depsNode;
                foreach (var dep in dependencies)
                    depsNode[dep] = "1.0.0";
            }
        }

        private static void EnsureLibraryMetadata(JsonObject libraries, string libraryKey)
        {
            var node = libraries[libraryKey] as JsonObject ?? new JsonObject();
            libraries[libraryKey] = node;
            node["type"] = node["type"] ?? "project";
            node["serviceable"] = node["serviceable"] ?? false;
            node["sha512"] = node["sha512"] ?? string.Empty;
        }
    }
}
