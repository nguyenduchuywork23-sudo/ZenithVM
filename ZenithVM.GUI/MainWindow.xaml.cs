using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using dnlib.DotNet;
using ZenithVM.Protector;

namespace ZenithVM.GUI
{
    public partial class MainWindow : Window
    {
        private string? _selectedFilePath;
        public ObservableCollection<string> Logs { get; } = new ObservableCollection<string>();

        public MainWindow()
        {
            InitializeComponent();
            LogViewer.ItemsSource = Logs;
            Logs.Add($"[{DateTime.Now:HH:mm:ss}] ZenithVM Core Loaded.");
            Logs.Add($"[{DateTime.Now:HH:mm:ss}] Waiting for input assembly...");
        }

        private void AddLog(string message)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                Logs.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
            });
        }

        private void Border_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
                return;

            string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
            if (files.Length == 0)
                return;

            string file = files[0];
            if (!file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show("Please drop a .NET Assembly (.dll or .exe)", "Invalid File", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _selectedFilePath = file;
            FileNameText.Text = Path.GetFileName(file);
            FileNameText.Foreground = System.Windows.Media.Brushes.Cyan;
            AddLog($"Loaded: {Path.GetFileName(file)}");
        }

        private async void VirtBtn_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_selectedFilePath))
            {
                MessageBox.Show("Please drag and drop a file first.", "No File", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            VirtBtn.IsEnabled = false;
            AddLog("VIRTUALIZATION STARTED...");

            ProcessResult result = await Task.Run(() => ProcessAssembly(_selectedFilePath));

            VirtBtn.IsEnabled = true;

            if (result.Success)
            {
                AddLog("-------------------------------------");
                AddLog("SUCCESS: VIRTUALIZATION COMPLETE!");
                AddLog($"LOCATION: {result.OutputPath}");
                MessageBox.Show(result.Message, "ZenithVM", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                AddLog($"ERROR: {result.Message}");
                MessageBox.Show(result.Message, "ZenithVM Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private ProcessResult ProcessAssembly(string inputPath)
        {
            try
            {
                AddLog("Resolving input...");
                string managedPath = OutputPackager.ResolveManagedInputPath(inputPath, AddLog);

                AddLog("Loading module...");
                ModuleDefMD module = ModuleDefMD.Load(managedPath);

                var virtualizer = new MethodVirtualizer(module);
                VirtualizationReport report = virtualizer.Run();
                AddLog($"Virtualized methods: {report.VirtualizedCount}/{report.CandidateCount}");

                if (report.VirtualizedCount == 0)
                {
                    return ProcessResult.Fail("No compatible methods were virtualized.");
                }

                string outputDir = Path.Combine(Path.GetDirectoryName(managedPath) ?? string.Empty, "zenith_done");
                Directory.CreateDirectory(outputDir);

                string outputPath = Path.Combine(outputDir, Path.GetFileName(managedPath));
                AddLog($"Saving protected assembly: {Path.GetFileName(outputPath)}");
                module.Write(outputPath);

                OutputPackager.CopySupportFiles(inputPath, managedPath, outputDir, AddLog);

                return ProcessResult.Ok($"Virtualization completed.\nOutput: {outputPath}", outputPath);
            }
            catch (Exception ex)
            {
                return ProcessResult.Fail(ex.Message);
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
        private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            DragMove();
        }

        private readonly struct ProcessResult
        {
            private ProcessResult(bool success, string message, string? outputPath)
            {
                Success = success;
                Message = message;
                OutputPath = outputPath;
            }

            public bool Success { get; }
            public string Message { get; }
            public string? OutputPath { get; }

            public static ProcessResult Ok(string message, string outputPath) => new ProcessResult(true, message, outputPath);
            public static ProcessResult Fail(string message) => new ProcessResult(false, message, null);
        }
    }
}
