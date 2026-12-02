using CommunityToolkit.DocumentExtraction.PdfPig;
using CommunityToolkit.DocumentExtraction.VisionLanguageModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DocumentExtraction;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;

namespace Jellyfin.SemanticDiscovery.SemanticService.Reading;

public static class PageReading
{
    /// <summary>The keyed <see cref="DocumentExtractionClient"/> that reads book PDFs.</summary>
    public const string BookReader = "books";

    /// <summary>The chat routes this sample can register, keyed by Aspire connection string name.</summary>
    /// <remarks>
    /// To add a provider, add an entry here that registers a keyed <see cref="IChatClient"/>
    /// under the route name, then list the name in <c>Reading:ChatRoutes</c>.
    /// </remarks>
    private static readonly Dictionary<string, Action<IHostApplicationBuilder, string>> Providers = new()
    {
        // A cloud model (Azure OpenAI, Entra ID auth, no keys). Fast.
        ["page-reader"] = (builder, name) => builder.AddAzureOpenAIClient(name).AddKeyedChatClient(name).UseLogging(),

        // A local vision model in Ollama. Private and free, but slower.
        ["vision-model"] = (builder, name) => builder.AddOllamaApiClient(name).AddKeyedChatClient(name)
            .UseLogging()
            .ConfigureOptions(options =>
            {
                // Qwen models "think" by default; turning that off keeps a page to seconds.
                options.MaxOutputTokens ??= 8192;
                options.Temperature ??= 0;
                options.AdditionalProperties ??= [];
                options.AdditionalProperties["think"] = false;
                options.AdditionalProperties["num_ctx"] = 16384;
            }),
    };

    /// <summary>
    /// Registers the book reader: PdfPig reads the text layer, and any page with almost
    /// no text (a scanned page) goes to a vision model instead.
    /// </summary>
    public static IHostApplicationBuilder AddPageReading(this IHostApplicationBuilder builder)
    {
        string[] routes = ResolveRoutes(builder.Configuration);
        foreach (string route in routes)
        {
            Providers[route](builder, route);
        }

        if (routes.Length > 0)
        {
            // One IChatClient for the app. It tries each route in order and moves on when one fails
            // (each route's UseLogging() records the failure).
            builder.Services.AddChatClient(sp => new OrderedFailoverChatClient(
                    routes.Select(route => sp.GetRequiredKeyedService<IChatClient>(route)).ToList(),
                    leaveOpen: true))
                .UseLogging();
        }

        int minimumCharactersPerPage = builder.Configuration.GetValue("Reading:MinimumTextCharactersPerPage", 100);
        bool forceVision = builder.Configuration.GetValue("Reading:ForceVision", false);

        // The first middleware you add is the outermost: logging, then the scanned-page fallback, then PdfPig.
        builder.Services.AddKeyedDocumentExtractionClient(BookReader, _ => CreateTextReader())
            .UseLogging()
            .Use((inner, sp) => sp.GetService<IChatClient>() is { } chat
                ? new ScannedPageFallback(
                    inner,
                    CreateVisionReader(chat),
                    minimumCharactersPerPage,
                    forceVision,
                    sp.GetRequiredService<ILogger<ScannedPageFallback>>())
                : inner);

        return builder;
    }

    /// <summary>
    /// The connection string names listed in <c>Reading:ChatRoutes</c>, in order, that have
    /// a connection string. A route without one (for example, no local model) is skipped.
    /// </summary>
    internal static string[] ResolveRoutes(IConfiguration configuration)
    {
        string[] configured = configuration.GetSection("Reading:ChatRoutes").Get<string[]>() ?? ["page-reader", "vision-model"];
        if (configured.FirstOrDefault(name => !Providers.ContainsKey(name)) is { } unknown)
        {
            throw new InvalidOperationException(
                $"Reading:ChatRoutes lists '{unknown}', but PageReading.Providers has no registration for it. " +
                $"Known routes: {string.Join(", ", Providers.Keys)}.");
        }

        return configured.Where(name => configuration.GetConnectionString(name) is { Length: > 0 }).Distinct().ToArray();
    }

    /// <summary>
    /// PdfPig reads the text layer. Docstrum groups words into blocks, and a block in
    /// 13 pt type or larger is a heading.
    /// </summary>
    internal static DocumentExtractionClient CreateTextReader() => new PdfPigDocumentExtractionClient(
        pageSegmenter: DocstrumBoundingBoxes.Instance,
        roleResolver: block => block.TextLines[0].Words[0].Letters[0].PointSize >= 13 ? "heading" : null);

    /// <summary>
    /// A vision language model reads page images, so rasterize each PDF page first.
    /// Structured output returns headings and tables; if a reply doesn't match the
    /// schema, read the page again as plain markdown.
    /// </summary>
    internal static PdfPageRasterizer CreateVisionReader(IChatClient chat) =>
        new PdfPageRasterizer(new PlainMarkdownRetry(
            new VisionLanguageModelDocumentExtractionClient(chat, new() { UseStructuredOutput = true }),
            new VisionLanguageModelDocumentExtractionClient(chat, new() { UseStructuredOutput = false })));
}
