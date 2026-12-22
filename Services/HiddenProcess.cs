using System.Diagnostics;

namespace VpnCampusGuard.Services;

internal static class HiddenProcess
{
    internal sealed record Result(int? ExitCode, string Output, string Error)
    {
        public bool Success => ExitCode == 0;
        public string Details => string.Join(Environment.NewLine, new[] { Output.Trim(), Error.Trim() }.Where(s => s.Length != 0));
    }

    public static async Task<Result> RunAsync(string fileName, IEnumerable<string> arguments, int timeoutMs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo(fileName)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeoutMs);
        try
        {
            if (!process.Start())
                return new(null, string.Empty, $"无法启动 {fileName}。");
        }
        catch (Exception ex) when (VpnDetector.IsProcessError(ex))
        {
            return new(null, string.Empty, ex.Message);
        }

        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error).ConfigureAwait(false);
            return new(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (VpnDetector.IsProcessError(ex) || ex is AggregateException) { }
            token.ThrowIfCancellationRequested();
            return new(null, string.Empty, $"{fileName} 在 {timeoutMs}ms 内未完成。");
        }
    }
}
