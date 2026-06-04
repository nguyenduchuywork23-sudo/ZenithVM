using System;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Writer;

namespace ZenithVM.Protector
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            PrintHeader();

            if (args.Length < 1)
            {
                PrintUsage();
                return 1;
            }

            bool hybridMode = args.Any(a => string.Equals(a, "--hybrid", StringComparison.OrdinalIgnoreCase));
            bool strictVmFlag = args.Any(a => string.Equals(a, "--strict-vm", StringComparison.OrdinalIgnoreCase));
            bool withSymbols = args.Any(a => string.Equals(a, "--with-symbols", StringComparison.OrdinalIgnoreCase));
            if (hybridMode && strictVmFlag)
            {
                LogError("Khong the dung dong thoi --hybrid va --strict-vm.");
                PrintUsage();
                return 1;
            }

            // Strict VM is the default release mode. --hybrid is debug/coverage mode.
            bool strictVm = !hybridMode;
            string? inputArg = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
            if (string.IsNullOrWhiteSpace(inputArg))
            {
                PrintUsage();
                return 1;
            }

            string originalInputPath = Path.GetFullPath(inputArg);
            if (!File.Exists(originalInputPath))
            {
                LogError($"Khong tim thay file: {originalInputPath}");
                return 1;
            }

            try
            {
                string managedInputPath = OutputPackager.ResolveManagedInputPath(originalInputPath, LogInfo);
                LogInfo($"Dang tai assembly: {Path.GetFileName(managedInputPath)}");
                LogInfo(strictVm
                    ? "Mode: strict VM (release gate ON, fallback OFF)"
                    : "Mode: hybrid (debug mode, fallback ON)");
                if (strictVm && withSymbols)
                {
                    LogInfo("Bo qua --with-symbols trong strict mode (release khong copy PDB).");
                    withSymbols = false;
                }

                ModuleDefMD module = ModuleDefMD.Load(managedInputPath);
                var virtualizer = new MethodVirtualizer(module, enableFallback: !strictVm);
                VirtualizationReport report = virtualizer.Run();

                if (report.ProtectedCount == 0)
                {
                    LogError("Khong co method nao du dieu kien ao hoa.");
                    return 2;
                }

                string outputDir = Path.Combine(Path.GetDirectoryName(managedInputPath) ?? ".", "zenith_done");
                Directory.CreateDirectory(outputDir);

                string outputPath = Path.Combine(outputDir, Path.GetFileName(managedInputPath));
                var writerOptions = new ModuleWriterOptions(module);
                writerOptions.MetadataOptions.Flags |= MetadataFlags.PreserveAll;
                module.Write(outputPath, writerOptions);

                OutputPackager.CopySupportFiles(
                    originalInputPath,
                    managedInputPath,
                    outputDir,
                    includeSymbols: withSymbols,
                    LogInfo);
                string methodReportPath = Path.Combine(outputDir, "zenith_method_report.csv");
                string methodReportJsonPath = Path.Combine(outputDir, "zenith_method_report.json");
                string vmSummaryPath = Path.Combine(outputDir, "vm_report.json");
                string skippedMethodsPath = Path.Combine(outputDir, "skipped_methods.json");
                string fallbackMethodsPath = Path.Combine(outputDir, "fallback_methods.json");
                report.WriteMethodReportCsv(methodReportPath);
                report.WriteMethodReportJson(methodReportJsonPath);
                report.WriteVmSummaryJson(vmSummaryPath);
                report.WriteSkippedMethodsJson(skippedMethodsPath);
                report.WriteFallbackMethodsJson(fallbackMethodsPath);

                PrintSuccess($"\n[ZENITH] File output: {outputPath}");
                PrintSuccess("[ZENITH] Trang thai: Protection completed.");
                PrintSuccess($"[ZENITH] Total methods: {report.TotalMethodCount}, policy-excluded: {report.PolicyExcludedCount}");
                PrintSuccess($"[ZENITH] Strict VM: {report.StrictVmCount}/{report.CandidateCount} candidates");
                PrintSuccess($"[ZENITH] Fallback wrapped: {report.FallbackWrappedCount}");
                PrintSuccess($"[ZENITH] Skipped: {report.SkippedCount}");
                PrintSuccess($"[ZENITH] Protected total (strict+fallback): {report.ProtectedCount}/{report.CandidateCount}");
                PrintSuccess($"[ZENITH] Method report: {methodReportPath}");
                PrintSuccess($"[ZENITH] Method report JSON: {methodReportJsonPath}");
                PrintSuccess($"[ZENITH] VM summary JSON: {vmSummaryPath}");
                PrintSuccess($"[ZENITH] Skipped methods JSON: {skippedMethodsPath}");
                PrintSuccess($"[ZENITH] Fallback methods JSON: {fallbackMethodsPath}");

                if (strictVm && (report.SkippedCount > 0 || report.FallbackWrappedCount > 0))
                {
                    LogError($"[ZENITH] Strict release gate FAILED: skipped={report.SkippedCount}, fallback={report.FallbackWrappedCount}.");
                    return 3;
                }

                return 0;
            }
            catch (Exception ex)
            {
                LogError($"Loi nghiem trong: {ex.Message}");
                return 1;
            }
        }

        private static void PrintHeader()
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("=== ZENITH VM PROTECTOR ===");
            Console.ResetColor();
        }

        private static void PrintUsage() => Console.WriteLine("Su dung: ZenithVM.Protector.exe <path_to_assembly> [--hybrid | --strict-vm] [--with-symbols]\nMac dinh: strict VM (khong fallback, khong copy PDB).");
        private static void LogInfo(string msg) => Console.WriteLine($"[*] {msg}");
        private static void LogError(string msg)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[!] {msg}");
            Console.ResetColor();
        }

        private static void PrintSuccess(string msg)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine(msg);
            Console.ResetColor();
        }
    }
}
