using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Void.EXStremio.Models;
using Void.EXStremio.Utility;
using Void.EXStremio.Views;
using Void.EXStremio.Web;
using Void.EXStremio.WPF;

namespace Void.EXStremio.ViewModels {
    internal class MainViewModel : ICanRequestClose {
        readonly AppRoot appRoot;
        ProcessWatcher? watcher;
        // cancelled on app exit so the addon server shuts down gracefully with the shell
        readonly CancellationTokenSource serverCts = new();

        public event Action<bool?>? CloseRequest;
        
        public ICommand SettingsCommand { get; }
        public ICommand CloseCommand { get; }
        public ICommand CopyAddonUrlCommand { get; }

        public MainViewModel(AppRoot appRoot) {
            this.appRoot = appRoot;
            SettingsCommand = new RelayCommand<object>(OnSettings);
            CloseCommand = new RelayCommand<object>(OnClose);
            CopyAddonUrlCommand = new RelayCommand<object>(OnCopyAddonUrl);

            OnConfigReloaded(appRoot.Config);
            appRoot.ConfigReloaded += OnConfigReloaded;
            appRoot.Exit += OnAppShutdown;

            Log($"app start: closeStremio={appRoot.Config.CloseStremio} closeWithStremio={appRoot.Config.CloseWithStremio} exePath={appRoot.Config.StremioExePath ?? "<unset>"}");

            if (appRoot.Config.StartStremio) {
                watcher?.RunProcess();
            }

            _ = RunServerAsync();
        }

        void InitializeWatcher(IConfig config) {
            watcher?.StopWatching();
            watcher = null;

            if (string.IsNullOrWhiteSpace(config.StremioExePath)) { return; }
            if (!File.Exists(appRoot.Config.StremioExePath)) { return; }

            watcher = new ProcessWatcher(config.StremioExePath);
            watcher.StartWatching();
        }

        void OnConfigReloaded(IConfig config) {
            config.InitializeEnvironmentVariables();

            InitializeWatcher(config);

            appRoot.Exit -= OnAppExit;
            if (config.CloseStremio) {
                appRoot.Exit += OnAppExit;
            }
            Log($"config reloaded: closeStremio={config.CloseStremio} watcher={(watcher != null ? "set" : "null")}");

            if (watcher == null) { return; }

            watcher.ProcessExited -= OnStremioProcessExited;
            if (config.CloseWithStremio) {
                watcher.ProcessExited += OnStremioProcessExited;
            }
        }

        void OnStremioProcessExited() {
            Log("stremio exited - closing main view");
            appRoot.Dispatcher.Invoke(() => {
                appRoot.MainView.Close();
            });
        }

        void OnAppExit() {
            Log($"app exit: closeStremio={appRoot.Config.CloseStremio} watcher={(watcher != null ? "set" : "null")} exePath={appRoot.Config.StremioExePath ?? "<unset>"}");

            if (watcher != null) {
                watcher.ProcessExited -= OnStremioProcessExited;
                watcher.StopProcess();
                return;
            }

            // the watcher is only built when the exe path exists at startup - if it moved
            // (stremio auto-update) autoclose would silently do nothing, so fall back to
            // the configured path: matching is name-based anyway
            var exePath = appRoot.Config.StremioExePath;
            if (!string.IsNullOrWhiteSpace(exePath)) {
                new ProcessWatcher(exePath).StopProcess();
            }
        }

        // lightweight trace for the autoclose path - see ProcessWatcher.Log
        static void Log(string message) {
            try {
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "autoclose.log");
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            } catch {
                // logging must never break the exit path
            }
        }

        void OnAppShutdown() {
            serverCts.Cancel();
        }

        async Task RunServerAsync() {
            try {
                await WebServer.RunAsync(Array.Empty<string>(), serverCts.Token);
            } catch (OperationCanceledException) {
                // expected - the app is exiting
            } catch (Exception ex) {
                // surface the failure (e.g. port already in use) instead of letting it vanish unobserved
                appRoot.Dispatcher.Invoke(() => {
                    MessageBox.Show($"EXStremio server failed to start: {ex.Message}", "EXStremio", MessageBoxButton.OK, MessageBoxImage.Error);
                    Application.Current.Shutdown();
                });
            }
        }

        void OnSettings(object arg) {
            var vm = new SettingsViewModel(appRoot);
            var view = new SettingsView();
            view.Owner = appRoot.MainView;
            view.DataContext = vm;

            view.ShowAsDialog();
        }

        void OnClose(object arg) {
            Log("close command invoked");
            if (CloseRequest != null) {
                CloseRequest.Invoke(null);
            } else {
                // no window subscribed (e.g. DataContext wiring missed) - shut the app down
                // directly so the exit handler still closes stremio
                Application.Current.Shutdown();
            }
        }

        void OnCopyAddonUrl(object arg) {
            // the manifest is the url stremio installs the addon from
            Clipboard.SetText($"http://localhost:{WebServer.Port}/manifest.json");
        }
    }
}
