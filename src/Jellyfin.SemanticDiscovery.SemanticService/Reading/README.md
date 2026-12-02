# Reading

Turns a PDF into a structured document (headings, paragraphs, tables, figures, page
numbers) with `Microsoft.Extensions.DocumentExtraction`.

**Key file:** [PageReading.cs](PageReading.cs). It registers one keyed
`DocumentExtractionClient` (`"books"`) and builds it from middleware, the same way
`IChatClient` pipelines are built:

```csharp
builder.Services.AddKeyedDocumentExtractionClient(BookReader, _ => new PdfPigDocumentExtractionClient(...))
    .UseLogging()
    .Use((inner, sp) => new ScannedPageFallback(inner, CreateVisionReader(chat), ...));
```

| File | Role |
| --- | --- |
| [PageReading.cs](PageReading.cs) | Registrations: chat routes, the failover `IChatClient`, and the reader pipeline |
| [ScannedPageFallback.cs](ScannedPageFallback.cs) | Middleware. Counts PdfPig's text per page. Pages with 100 or fewer characters go to the vision reader, and their sections replace PdfPig's, in page order. |
| [PdfPageRasterizer.cs](PdfPageRasterizer.cs) | Middleware. Renders a page (or every page) to PNG with [PDFtoImage](https://github.com/sungaila/PDFtoImage) and adds page numbers. Also holds `PlainMarkdownRetry`, which re-reads a page as plain markdown if a small model's structured output doesn't parse. |

## The chat model behind the vision reader

`OrderedFailoverChatClient` (Microsoft.Extensions.AI, experimental `MEAI001`) wraps
the routes listed in `Reading:ChatRoutes` and tries them in that order. The defaults:

1. `page-reader`: an Azure OpenAI deployment, authenticated with Microsoft Entra ID.
2. `vision-model`: a local Ollama model. Its options (temperature 0, `think = false`,
   a larger context) are set with `ConfigureOptions`.

A route is registered only if its connection string exists. To reorder routes, or to use only one, change `Reading:ChatRoutes`. With no routes, there's
no vision reader, and PdfPig handles everything.

Each route has its own `UseLogging()`, so when route 1 fails the service logs
`GetResponseAsync failed.` with the error, and the page goes to route 2.

## Swapping things

- **A different text reader**: replace `PdfPigDocumentExtractionClient` with any
  `DocumentExtractionClient` (for example, Azure Document Intelligence).
- **A different vision model**: add an entry to `PageReading.Providers` that registers a
  keyed `IChatClient` (any one that accepts images), give it a connection string, and add
  its name to `Reading:ChatRoutes`.

For more patterns (routing by file type, OCR, layout models), see
[dotnet-document-extraction-samples](https://github.com/luisquintanilla/dotnet-document-extraction-samples).
