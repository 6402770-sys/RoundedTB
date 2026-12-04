using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace RoundedTB
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        public App()
        {
            // Record why RoundedTB stopped: it can otherwise die with nothing in rtb.log and the taskbar frozen in its last shape
            AppDomain.CurrentDomain.UnhandledException += (s, e) => LogCrash("Unhandled exception", e.ExceptionObject as Exception);
            DispatcherUnhandledException += (s, e) => LogCrash("Unhandled UI exception", e.Exception);
            TaskScheduler.UnobservedTaskException += (s, e) => LogCrash("Unobserved task exception", e.Exception);
        }

        public static void LogCrash(string what, Exception ex)
        {
            try
            {
                string logPath = (Current?.MainWindow as MainWindow)?.logPath ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rtb.log");
                System.IO.File.AppendAllText(logPath, $"[{DateTime.Now}] {what}: {ex}\n");
            }
            catch (Exception) { }
        }
    }
}
