using System.Diagnostics;
using KnowledgeAgent.Application;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure;

/// <summary>
/// Checks whether the configured OpenCode executable responds to --version. This proves CLI
/// reachability only; provider connectivity is checked by IModelConnectionTester.
/// </summary>
public sealed class OpenCodeCliProbe(IOptions<OpenCodeOptions> options) : IModelCliProbe
{
    public async Task<CliProbeResult> ProbeAsync(CancellationToken ct)
    {
        try
        {
            var executable = OpenCodeCliClient.ResolveExecutable(options.Value.Executable);
            var startInfo = new ProcessStartInfo(executable)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("--version");
            using var process = Process.Start(startInfo);
            if (process is null) return new CliProbeResult(false, "The OpenCode CLI did not start.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                return new CliProbeResult(false, "The OpenCode CLI probe timed out.");
            }

            var output = await stdout;
            var error = await stderr;
            var detail = (string.IsNullOrWhiteSpace(output) ? error : output)
                .Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (detail.Length > 160) detail = detail[..160];
            return process.ExitCode == 0
                ? new CliProbeResult(true, string.IsNullOrWhiteSpace(detail) ? "CLI responds." : detail)
                : new CliProbeResult(false, $"CLI exited with code {process.ExitCode}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new CliProbeResult(false, "The OpenCode CLI is not reachable.");
        }
    }
}
