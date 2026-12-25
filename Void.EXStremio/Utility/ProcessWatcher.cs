using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Void.EXStremio.Utility {
    internal class ProcessWatcher {
        readonly string exePath;

        public event Action? ProcessStarted;
        public event Action? ProcessExited;

        CancellationTokenSource? cts;
        public bool IsProcessRunning { get; private set; }
        public bool IsWatching { get; private set; }

        public ProcessWatcher(string exePath) {
            this.exePath = exePath;
        }

        public void StartWatching() {
            if (IsWatching) { return; }

            IsWatching = true;
            cts = new CancellationTokenSource();
            var token = cts.Token;
            Task.Run(async () => {
                while (!token.IsCancellationRequested) {
                    using var process = GetProcess();
                    var wasRunning = IsProcessRunning;
                    IsProcessRunning = process != null;

                    if (!wasRunning && IsProcessRunning) {
                        ProcessStarted?.Invoke();
                        try {
                            await process!.WaitForExitAsync(token);
                        } catch (OperationCanceledException) { }
                        continue;
                    } else if (wasRunning && !IsProcessRunning) {
                        ProcessExited?.Invoke();
                    }

                    try {
                        await Task.Delay(1000, token);
                    } catch (OperationCanceledException) { }
                }
            });
        }

        public void StopWatching() {
            IsWatching = false;
            cts?.Cancel();
        }

        public void RunProcess() {
            var process = GetProcess();
            if (process != null) {
                process.Dispose();
                return;
            }

            // the process keeps running after disposal; this only releases the handle
            Process.Start(exePath)?.Dispose();
        }

        public void StopProcess() {
            var process = GetProcess();
            process?.Kill(true);
            process?.Dispose();
        }

        Process? GetProcess() {
            var processName = Path.GetFileNameWithoutExtension(exePath);
            return Process.GetProcessesByName(processName).FirstOrDefault(MatchesExePath);
        }

        bool MatchesExePath(Process process) {
            try {
                // MainModule throws on access-denied/exited processes; those keep the old name-only behavior
                var processPath = process.MainModule?.FileName;
                return string.IsNullOrEmpty(processPath) ||
                       string.Equals(processPath, exePath, StringComparison.OrdinalIgnoreCase);
            } catch {
                return true;
            }
        }
    }
}