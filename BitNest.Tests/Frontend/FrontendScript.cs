using System.Diagnostics;
using System.Text.Json;

namespace BitNest.Tests.Frontend;

// Node's built-in runtime only: execute complete production scripts against the elements of their real
// HTML page, with controlled HTTP responses (see frontend-harness.js). This is not a browser/layout test.
internal static class FrontendScript
{
    private static string RepoPath(params string[] parts) => Path.GetFullPath(
        Path.Combine([AppContext.BaseDirectory, "../../../..", .. parts]));

    internal static string Read(string fileName) => File.ReadAllText(RepoPath("FrontEnd", fileName));

    /// <summary>Runs FrontEnd/{page}.js inside its page (main uses index.html; others use {page}.html).</summary>
    internal static Task Run(string page, string assertions, bool persistedSession = false, string search = "") =>
        RunPage(page == "main" ? "index.html" : page + ".html", page + ".js", assertions, persistedSession, search);

    /// <summary>
    /// Runs one production script inside an arbitrary page. <paramref name="search"/> becomes
    /// window.location.search (e.g. "?token=abc"). The assertions run as an async function body after the
    /// script has started; they must leave no HTTP request unanswered.
    /// </summary>
    internal static async Task RunPage(string htmlFile, string scriptFile, string assertions,
        bool persistedSession = false, string search = "")
    {
        var html = Read(htmlFile);
        var script = Read(scriptFile);
        var scriptName = Path.GetFileNameWithoutExtension(scriptFile);
        Assert.Matches($"<script\\b[^>]*src=\"{scriptName}\\.js(?:\\?[^\"]*)?\"[^>]*defer", html);
        var harness = File.ReadAllText(RepoPath("BitNest.Tests", "Frontend", "frontend-harness.js"));
        var options = JsonSerializer.Serialize(new { persistedSession, search });
        var body = script + "\n(async () => { await tick();\n" + assertions +
                   "\nassert.equal(pending.length, 0, 'Unanswered HTTP requests: ' + pending.map(r => r.method + ' ' + r.path).join(', '));" +
                   "\nassert.equal(pendingXhrs().length, 0, 'Unanswered XMLHttpRequests');" +
                   "\nconsole.log('Frontend assertions passed');\n})().catch(error => { console.error(error); process.exitCode = 1; });";

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("node", "--input-type=commonjs")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }
        };
        Assert.True(process.Start(), "Frontend behavior tests require Node.js 18+ on PATH.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(
            $"const html = {JsonSerializer.Serialize(html)};\n" +
            $"const options = {options};\n" + harness + "\n" +
            $"eval({JsonSerializer.Serialize(body)});");
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Frontend JavaScript assertions did not finish within 15 seconds.");
        }
        var stdout = await output;
        var stderr = await error;
        Assert.True(process.ExitCode == 0, $"Frontend JavaScript failed:\n{stderr}\n{stdout}");
        Assert.Contains("Frontend assertions passed", stdout);
    }
}
