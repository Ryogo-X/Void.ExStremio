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
            // stremio is electron - many processes share the exe name. kill every path match;
            // when none matches (the exe moved, e.g. an auto-update into a versioned folder),
            // fall back to the name so autoclose still works
            var name = Path.GetFileNameWithoutExtension(exePath);
            var processes = Process.GetProcessesByName(name);
            var matched = processes.Where(MatchesExePath).ToArray();
            var targets = matched.Length > 0 ? matched : processes;
            Log($"stop: exePath={exePath} name={name} found=[{string.Join(",", processes.Select(p => p.Id))}] matched=[{string.Join(",", matched.Select(p => p.Id))}]");

            foreach (var process in targets) {
                try {
                    process.Kill(true);
                    Log($"killed {process.Id}");
                } catch (Exception ex) {
                    // access denied (elevated stremio) or already exited - keep going
                    Log($"kill {process.Id} failed: {ex}");
                } finally {
                    process.Dispose();
                }
            }
        }

        // lightweight trace for the autoclose path - the app has no console, so failures
        // (nothing found, access denied) are only visible here
        static void Log(string message) {
            try {
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "autoclose.log");
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            } catch {
                // logging must never break the kill path
            }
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