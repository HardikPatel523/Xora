using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Xora.Ude.Pac
{
    /// <summary>One process run: arguments are already validated and quoted by the caller.</summary>
    public sealed class ProcessRequest
    {
        public string FileName { get; set; }

        public IReadOnlyList<string> Arguments { get; set; } = new string[0];

        public string WorkingDirectory { get; set; }

        /// <summary>Show a console window (interactive sign-in needs a window for the Microsoft sign-in broker).</summary>
        public bool ShowWindow { get; set; }

        /// <summary>
        /// Runs in its own console window with nothing redirected, so the developer can answer the tool's own prompt
        /// (for example ModelUtil's delete confirmation). No output is captured; callers verify the outcome themselves.
        /// </summary>
        public bool Interactive { get; set; }

        public TimeSpan Timeout { get; set; } = TimeSpan.FromHours(3);

        public string CommandLine
        {
            get
            {
                var builder = new StringBuilder();
                foreach (var argument in Arguments)
                {
                    if (builder.Length > 0)
                    {
                        builder.Append(' ');
                    }

                    builder.Append(UdeValidation.QuoteArgument(argument));
                }

                return builder.ToString();
            }
        }
    }

    public sealed class ProcessResult
    {
        public int ExitCode { get; set; }

        public bool TimedOut { get; set; }

        public List<string> Lines { get; } = new List<string>();

        public string Output => string.Join(System.Environment.NewLine, Lines);
    }

    /// <summary>Starts processes; replaced by a fake in tests.</summary>
    public interface IProcessRunner
    {
        /// <summary>Runs to completion. <paramref name="onLine"/> receives stdout and stderr lines as they arrive.
        /// Cancellation kills the process tree and throws <see cref="OperationCanceledException"/>.</summary>
        Task<ProcessResult> RunAsync(ProcessRequest request, Action<string> onLine, CancellationToken cancellationToken);
    }

    public sealed class ProcessRunner : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(ProcessRequest request, Action<string> onLine, CancellationToken cancellationToken)
        {
            var result = new ProcessResult();
            if (request.Interactive)
            {
                return await RunInteractiveAsync(request, cancellationToken).ConfigureAwait(false);
            }

            var info = new ProcessStartInfo(request.FileName, request.CommandLine)
            {
                UseShellExecute = false,
                CreateNoWindow = !request.ShowWindow,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true, // closed at once: a prompt reads end-of-file instead of waiting forever
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = string.IsNullOrEmpty(request.WorkingDirectory) ? System.Environment.CurrentDirectory : request.WorkingDirectory,
            };

            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new object();
            var open = 2;

            using (var process = new Process { StartInfo = info, EnableRaisingEvents = true })
            {
                void Receive(string line)
                {
                    if (line == null)
                    {
                        if (Interlocked.Decrement(ref open) == 0)
                        {
                            done.TrySetResult(true);
                        }

                        return;
                    }

                    lock (gate)
                    {
                        result.Lines.Add(line);
                    }

                    try
                    {
                        onLine?.Invoke(line);
                    }
                    catch (Exception)
                    {
                        // A listener must never break the run.
                    }
                }

                process.OutputDataReceived += (s, e) => Receive(e.Data);
                process.ErrorDataReceived += (s, e) => Receive(e.Data);
                process.Start();
                process.StandardInput.Close();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                using (var timeout = new CancellationTokenSource(request.Timeout))
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
                using (linked.Token.Register(() => KillTree(process)))
                {
                    await Task.Run(() => process.WaitForExit(), CancellationToken.None).ConfigureAwait(false);
                    await Task.WhenAny(done.Task, Task.Delay(5000)).ConfigureAwait(false);
                    result.TimedOut = timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
                    cancellationToken.ThrowIfCancellationRequested();
                    result.ExitCode = process.ExitCode;
                }
            }

            return result;
        }

        private static async Task<ProcessResult> RunInteractiveAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            var info = new ProcessStartInfo(request.FileName, request.CommandLine)
            {
                UseShellExecute = false,
                CreateNoWindow = false,
                WorkingDirectory = string.IsNullOrEmpty(request.WorkingDirectory) ? System.Environment.CurrentDirectory : request.WorkingDirectory,
            };

            using (var process = Process.Start(info))
            using (var timeout = new CancellationTokenSource(request.Timeout))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
            using (linked.Token.Register(() => KillTree(process)))
            {
                await Task.Run(() => process.WaitForExit(), CancellationToken.None).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return new ProcessResult { ExitCode = process.ExitCode, TimedOut = timeout.IsCancellationRequested };
            }
        }

        private static void KillTree(Process process)
        {
            try
            {
                if (process.HasExited)
                {
                    return;
                }

                using (var kill = Process.Start(new ProcessStartInfo("taskkill.exe", "/PID " + process.Id + " /T /F") { UseShellExecute = false, CreateNoWindow = true }))
                {
                    kill?.WaitForExit(10000);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
            {
            }
        }
    }
}
