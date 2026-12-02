using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DocumentExtraction;
using Microsoft.Extensions.Documents;

namespace Jellyfin.SemanticDiscovery.SemanticService.Reading;

/// <summary>
/// Middleware that checks the result page by page. A page with almost no text is
/// probably a scan, so only that page goes to the vision reader. Its sections replace
/// the text layer's sections for that page, in page order.
/// </summary>
internal sealed partial class ScannedPageFallback(
    DocumentExtractionClient inner,
    PdfPageRasterizer vision,
    int minimumCharactersPerPage,
    bool forceVision,
    ILogger<ScannedPageFallback> logger) : DelegatingDocumentExtractionClient(inner)
{
    public override async Task<ExtractionDocument> ExtractAsync(
        Stream stream, string identifier, string mediaType,
        DocumentExtractionOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (mediaType != "application/pdf")
        {
            return await base.ExtractAsync(stream, identifier, mediaType, options, cancellationToken);
        }

        // Keep the bytes so scanned pages can be rendered after the text layer is read.
        using MemoryStream buffer = new();
        await stream.CopyToAsync(buffer, cancellationToken);
        byte[] pdf = buffer.ToArray();

        ExtractionDocument document = await base.ExtractAsync(new MemoryStream(pdf), identifier, mediaType, options, cancellationToken);
        int pageCount = PDFtoImage.Conversion.GetPageCount(pdf);
        int[] characters = new int[pageCount + 1];
        foreach (ExtractionDocumentSection section in document.Sections)
        {
            CountCharacters(section, null, characters);
        }

        int[] scannedPages = Enumerable.Range(1, pageCount)
            .Where(page => forceVision || characters[page] <= minimumCharactersPerPage)
            .ToArray();
        if (scannedPages.Length == 0)
        {
            return document;
        }

        if (forceVision)
        {
            LogForcedVision(identifier, pageCount);
        }
        else
        {
            LogScannedPages(identifier, scannedPages.Length, pageCount, string.Join(", ", scannedPages), minimumCharactersPerPage);
        }

        Stopwatch timer = Stopwatch.StartNew();
        Dictionary<int, ExtractionDocument> visionPages = [];
        foreach (int page in scannedPages)
        {
            visionPages[page] = await vision.ReadPageAsync(pdf, page, identifier, options, cancellationToken);
        }

        LogVisionRead(identifier, scannedPages.Length, timer.ElapsedMilliseconds);
        return Splice(identifier, document, visionPages);
    }

    /// <summary>Keeps the text layer's sections for text pages and inserts the vision sections for scanned pages, in page order.</summary>
    private static ExtractionDocument Splice(string identifier, ExtractionDocument textLayer, Dictionary<int, ExtractionDocument> visionPages)
    {
        List<(int Page, ExtractionDocumentSection Section)> sections = [];
        int lastPage = 1;
        foreach (ExtractionDocumentSection section in textLayer.Sections)
        {
            int page = PageOf(section) ?? lastPage;
            lastPage = page;
            if (visionPages.ContainsKey(page))
            {
                continue;
            }

            // A section can run onto the next page; drop anything from a page the vision model re-read.
            section.Elements.RemoveAll(element => PageOf(element) is int p && visionPages.ContainsKey(p));
            sections.Add((page, section));
        }

        sections.AddRange(visionPages.SelectMany(pair => pair.Value.Sections.Select(section => (pair.Key, section))));

        ExtractionDocumentSection[] ordered = [.. sections.OrderBy(s => s.Page).Select(s => s.Section)];
        StringBuilder text = new();
        foreach (ExtractionDocumentSection section in ordered)
        {
            AppendText(section, text);
        }

        ExtractionDocument result = new(identifier, new TextContent(text.ToString().TrimEnd()));
        result.Sections.AddRange(ordered);
        return result;
    }

    private static void CountCharacters(ExtractionDocumentElement element, int? page, int[] characters)
    {
        page = PageOf(element) ?? page;
        if (element is ExtractionDocumentSection section)
        {
            foreach (ExtractionDocumentElement child in section.Elements)
            {
                CountCharacters(child, page, characters);
            }
        }
        else if (element.Content is TextContent text && page is int p && p > 0 && p < characters.Length)
        {
            characters[p] += text.Text.Trim().Length;
        }
    }

    private static void AppendText(ExtractionDocumentElement element, StringBuilder text)
    {
        if (element is ExtractionDocumentSection section)
        {
            foreach (ExtractionDocumentElement child in section.Elements)
            {
                AppendText(child, text);
            }
        }
        else if (element.Content is TextContent { Text.Length: > 0 } content)
        {
            text.AppendLine(content.Text).AppendLine();
        }
    }

    private static int? PageOf(ExtractionDocumentElement element) =>
        element.Sources.FirstOrDefault()?.Page.PageNumber
        ?? (element as ExtractionDocumentSection)?.Elements.Select(PageOf).FirstOrDefault(p => p is not null);

    [LoggerMessage(LogLevel.Information, "{Identifier}: {Scanned} of {PageCount} pages have {Minimum} or fewer characters of text (pages {Pages}). Reading them with the vision model.")]
    private partial void LogScannedPages(string identifier, int scanned, int pageCount, string pages, int minimum);

    [LoggerMessage(LogLevel.Information, "{Identifier}: Reading:ForceVision is on. Reading all {PageCount} pages with the vision model.")]
    private partial void LogForcedVision(string identifier, int pageCount);

    [LoggerMessage(LogLevel.Information, "Vision model read {Count} pages of {Identifier} in {ElapsedMs} ms.")]
    private partial void LogVisionRead(string identifier, int count, long elapsedMs);
}
