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

            if (watcher == null) { return; }

            watcher.ProcessExited -= OnStremioProcessExited;
            if (config.CloseWithStremio) {
                watcher.ProcessExited += OnStremioProcessExited;
            }
        }

        void OnStremioProcessExited() {
            appRoot.Dispatcher.Invoke(() => {
                appRoot.MainView.Close();
            });
        }

        void OnAppExit() {
            if (watcher == null) { return; }

            watcher.ProcessExited -= OnStremioProcessExited;
            watcher.StopProcess();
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
            CloseRequest?.Invoke(null);
        }

        void OnCopyAddonUrl(object arg) {
            // the manifest is the url stremio installs the addon from
            Clipboard.SetText($"http://localhost:{WebServer.Port}/manifest.json");
        }
    }
}
