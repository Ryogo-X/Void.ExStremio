using System;
using System.IO;
using System.Windows;

namespace Void.EXStremio.WPF {
    public class WindowBase : Window {
        // how the window was opened - the base needs it to know whether setting
        // DialogResult is allowed (only windows shown via ShowDialog accept it).
        // tracked here instead of reflecting into wpf's private _showingAsDialog
        bool isDialog;

        public WindowBase() : base() {
            DataContextChanged += OnDataContextChanged;
        }

        // the sanctioned ways to show a WindowBase; they record the mode IsModal depends on
        public bool? ShowAsDialog() {
            isDialog = true;
            return ShowDialog();
        }

        public void ShowAsModeless() {
            isDialog = false;
            Show();
        }

        void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) {
            if (e.OldValue is ICanRequestClose oldVM) {
                oldVM.CloseRequest -= OnCloseRequested;
            }

            if (e.NewValue is ICanRequestClose newVM) {
                newVM.CloseRequest += OnCloseRequested;
            }
        }

        void OnCloseRequested(bool? value) {
            Log($"close requested (dialog={isDialog}, value={value?.ToString() ?? "null"})");
            try {
                // DialogResult throws when the window is not (still) a modal dialog - nobody
                // reads the ShowDialog result, so Close() alone is enough to end the dialog
                if (isDialog) {
                    try {
                        DialogResult = value;
                    } catch (Exception ex) {
                        Log($"set DialogResult failed, falling back to Close(): {ex.Message}");
                    }
                }
                Close();
                Log("close requested: window closed");
            } catch (Exception ex) {
                Log($"close requested failed: {ex}");
            }
        }

        // lightweight trace for the close path - see MainViewModel.Log
        static void Log(string message) {
            try {
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "autoclose.log");
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            } catch {
                // logging must never break the close path
            }
        }
    }

    interface ICanRequestClose {
        event Action<bool?> CloseRequest;
    }
}
