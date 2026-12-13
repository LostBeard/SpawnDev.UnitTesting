using System.Diagnostics;
using System.Text;

namespace SpawnDev.UnitTesting
{
    /// <summary>
    /// Runs an exe or dotnet dll
    /// </summary>
    public class ProcessRunner
    {
        public string StdOut { get; set; } = "";
        public string StdErr { get; set; } = "";
        public int ExitCode { get; set; } = -1;
        public string Summary => $"ExitCode: {ExitCode}, StdOut: {StdOut}, StdErr: {StdErr}";
        public bool Success => ExitCode == 0;
        public string Text => string.IsNullOrWhiteSpace(StdOut) ? StdErr ?? "" : StdOut ?? "";
        /// <summary>
        /// How long to wait, after the process exits, for its output streams to end. Long on purpose: a process that
        /// has exited has written everything, and only a loaded machine delays the end of its stream; a short limit
        /// drops the last lines. Only a child process that keeps the handle open reaches it.
        /// </summary>
        public static int OutputDrainTimeoutMs { get; set; } = 120_000;
        /// <summary>
        /// Runs <paramref name="exePath"/> (an exe, or a .dll through <c>dotnet</c>) and captures its output.
        /// </summary>
        /// <param name="exePath">The program, or a .dll to run with <c>dotnet</c>.</param>
        /// <param name="args">Its command line.</param>
        /// <param name="timeout">Milliseconds before the process tree is killed.</param>
        /// <param name="priority">The process's priority class, set as soon as it starts; null keeps the default (Normal).
        /// A harness that runs CPU-heavy test processes beside a latency-bound lane passes BelowNormal: the test processes
        /// still take every idle cycle, but no longer starve the lane (PlaywrightMultiTest on a 4-core / 8-thread i7-4770, 2026-12-13:
        /// four CPU-accelerator test processes left the browser lane's Playwright driver 6-12 s stalls between 0.5 s tests).</param>
        public static async Task<ProcessRunner> Run(string exePath, string args = "", int timeout = 30_000, ProcessPriorityClass? priority = null)
        {
            var ret = new ProcessRunner();
            var psi = new ProcessStartInfo
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            var ext = Path.GetExtension(exePath);
            var isDll = ext.Equals(".dll", StringComparison.OrdinalIgnoreCase);
            if (isDll)
            {
                psi.FileName = "dotnet";
                psi.Arguments = $"\"{exePath}\" {args}";
            }
            else
            {
                psi.FileName = exePath;
                psi.Arguments = args;
            }
            try
            {
                var outputBuilder = new StringBuilder();
                var errorBuilder = new StringBuilder();
                using var proc = new Process();
                proc.StartInfo = psi;
                proc.EnableRaisingEvents = true;

                // Use event-based async reads to avoid pipe buffer deadlocks.
                // ReadToEndAsync can deadlock when the child fills one pipe buffer
                // while the parent is blocked waiting on the other.
                // Stream-close sentinels: OutputDataReceived / ErrorDataReceived each fire
                // once with e.Data == null when the redirected stream reaches EOF (the child
                // closed it). proc.Exited can fire BEFORE the final OutputDataReceived callback
                // (which carries the last line — e.g. the trailing "TEST: {json}" result) has
                // been delivered, and the timed WaitForExit(N) below does NOT drain async
                // readers. Without waiting for these EOF signals the last line is intermittently
                // lost under load (concurrent subprocess runs), surfacing as "Test run failed".
                var outDoneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var errDoneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                proc.OutputDataReceived += (s, e) =>
                {
                    if (e.Data != null) outputBuilder.AppendLine(e.Data);
                    else outDoneTcs.TrySetResult(true);
                };
                proc.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data != null) errorBuilder.AppendLine(e.Data);
                    else errDoneTcs.TrySetResult(true);
                };

                var exitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                proc.Exited += (s, e) => exitTcs.TrySetResult(true);

                proc.Start();
                if (priority is { } priorityClass)
                {
                    // Best effort: a process that already exited, or a platform that refuses the change, keeps its default.
                    try { proc.PriorityClass = priorityClass; } catch (Exception) { }
                }
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                // Wait for exit or timeout
                using var cts = new CancellationTokenSource(timeout);
                using var reg = cts.Token.Register(() => exitTcs.TrySetResult(false));
                var exited = await exitTcs.Task;

                if (exited)
                {
                    // Drain both redirected streams to EOF so the final lines (notably the
                    // trailing "TEST: {json}" result) are captured before we read the builders.
                    // The cap only guards against a grandchild that inherited the handle and keeps
                    // it open. It was 5 s, and on a loaded machine the EOF of a process that had
                    // already exited arrived later than that: the result line was lost and a
                    // passing test read as "exited with code 0 without reporting a result" (3 tests
                    // in the ILGPU 5.4.75 gate on a 4-core i7-4770, 2026-12-13; each passed alone).
                    var drained = Task.WhenAll(outDoneTcs.Task, errDoneTcs.Task);
                    if (await Task.WhenAny(drained, Task.Delay(OutputDrainTimeoutMs)).ConfigureAwait(false) != drained)
                        errorBuilder.AppendLine($"[ProcessRunner] the process exited but its output did not end within {OutputDrainTimeoutMs / 1000} s (a child process may hold it open); the output may be incomplete.");
                    // Timed wait — no-arg WaitForExit() can hang if child processes
                    // inherited redirected stream handles and are still running.
                    proc.WaitForExit(5000);
                    ret.ExitCode = proc.ExitCode;
                }
                else
                {
                    // Timeout — kill the process
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    ret.ExitCode = -1;
                }

                ret.StdOut = outputBuilder.ToString();
                ret.StdErr = errorBuilder.ToString();
            }
            catch (Exception ex)
            {
                ret.StdErr = ex.Message;
                ret.ExitCode = -1;
            }
            return ret;
        }
    }
}
