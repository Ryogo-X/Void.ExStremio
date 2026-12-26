using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Void.EXStremio.Models {
    internal class AppRoot {
        public event Action? Exit;
        public event Action<IConfig>? ConfigReloaded;
        public Window MainView {
            get { return Application.Current.MainWindow; }
        }
        public Dispatcher Dispatcher {
            get { return Application.Current.Dispatcher; }
        }
        // set by ReloadConfig, which the constructor always runs
        public IConfig Config { get; private set; } = null!;

        public AppRoot() {
            Application.Current.Exit += OnApplicationExit;
            ReloadConfig();
        }

        void OnApplicationExit(object sender, ExitEventArgs e) {
            Log("application exit event fired");
            Exit?.Invoke();
        }

        public void ReloadConfig() {
            Config = Models.Config.Load() ?? new Config();
            ConfigReloaded?.Invoke(Config);
        }

        // lightweight trace for the close/exit path - see MainViewModel.Log
        static void Log(string message) {
            try {
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "autoclose.log");
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            } catch {
                // logging must never break the exit path
            }
        }
    }
}
