using KnowledgeAgent.Application;
using KnowledgeAgent.Infrastructure;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// OCR fallback is bounded in process count and time: a scanned PDF cannot make the worker spawn an
/// OCR process for every page forever, and one slow page cannot consume the whole document budget.
/// </summary>
public sealed class PdfOcrLimitTests
{
    private static PdfOptions Settings(int maxPages = 20, int pageTimeoutSeconds = 30) => new()
    {
        OcrFallback = true,
        OcrMaxPages = maxPages,
        OcrTimeoutSeconds = 120,
        OcrPageTimeoutSeconds = pageTimeoutSeconds,
        PdfToPpmPath = "pdftoppm",
        TesseractPath = "tesseract"
    };

    [Fact]
    public async Task OcrStopsAtTheConfiguredPageCapAndSpawnsNoMoreProcesses()
    {
        var rasterizerCalls = 0;
        var recognizerCalls = 0;
        var pagesSeen = new List<int>();

        Task<string> FakeTool(string executable, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (executable == "pdftoppm")
            {
                rasterizerCalls++;
                var index = -1;
                for (var i = 0; i < arguments.Count; i++)
                {
                    if (arguments[i] == "-f") { index = i + 1; break; }
                }
                pagesSeen.Add(int.Parse(arguments[index]));
                File.WriteAllText(arguments[^1] + ".png", "image");
                return Task.FromResult(string.Empty);
            }

            recognizerCalls++;
            return Task.FromResult("recognized text");
        }

        var pages = new[] { 1, 2, 3, 4, 5 };
        var recognized = await PdfPageOcr.RecognizeAsync(
            Settings(maxPages: 2), null, [1], pages, default, FakeTool);

        Assert.Equal([1, 2], pagesSeen);
        Assert.Equal([1, 2], recognized.Keys.OrderBy(number => number).ToArray());
        Assert.Equal(2, rasterizerCalls);
        Assert.Equal(2, recognizerCalls);
    }

    [Fact]
    public async Task OcrPerPageTimeoutSkipsTheSlowPageAndContinuesWithTheNext()
    {
        var rasterizerCalls = 0;

        async Task<string> FakeTool(string executable, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            if (executable == "pdftoppm")
            {
                rasterizerCalls++;
                File.WriteAllText(arguments[^1] + ".png", "image");
                return string.Empty;
            }

            var page = Path.GetFileName(arguments[0]);
            if (page.StartsWith("page-2", StringComparison.Ordinal))
                await Task.Delay(Timeout.Infinite, ct);
            return "recognized text";
        }

        var pages = new[] { 1, 2, 3 };
        var recognized = await PdfPageOcr.RecognizeAsync(
            Settings(pageTimeoutSeconds: 1), null, [1], pages, default, FakeTool);

        Assert.Equal(3, rasterizerCalls);
        Assert.Equal([1, 3], recognized.Keys.OrderBy(number => number).ToArray());
    }

    [Fact]
    public async Task OcrExtractsEveryPageWhenBelowTheCapAndTimeout()
    {
        var rasterizerCalls = 0;
        Task<string> FakeTool(string executable, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (executable == "pdftoppm")
            {
                rasterizerCalls++;
                File.WriteAllText(arguments[^1] + ".png", "image");
                return Task.FromResult(string.Empty);
            }

            return Task.FromResult("page body");
        }

        var pages = new[] { 1, 2, 3 };
        var recognized = await PdfPageOcr.RecognizeAsync(
            Settings(maxPages: 5), null, [1], pages, default, FakeTool);

        Assert.Equal(3, rasterizerCalls);
        Assert.Equal([1, 2, 3], recognized.Keys.OrderBy(number => number).ToArray());
        Assert.All(recognized.Values, text => Assert.Equal("page body", text));
    }
}
