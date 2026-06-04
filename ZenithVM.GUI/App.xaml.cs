using System.Windows;
using System.IO;
using System;

namespace ZenithVM.GUI
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            DispatcherUnhandledException += App_DispatcherUnhandledException;
            base.OnStartup(e);
        }

        private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            File.WriteAllText("crash.log", e.Exception.ToString());
            MessageBox.Show($"Crashed: {e.Exception.Message}\nCheck crash.log for details.");
            e.Handled = true;
            Shutdown();
        }
    }
}
