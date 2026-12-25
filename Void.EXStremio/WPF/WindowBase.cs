using System;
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
            if (isDialog) {
                DialogResult = value;
            }
            Close();
        }
    }

    interface ICanRequestClose {
        event Action<bool?> CloseRequest;
    }
}
