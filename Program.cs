using OcrFreeRead.Services;
using System.Diagnostics;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<OcrService>();
builder.Services.AddSingleton<GeminiVisionService>();
builder.Services.AddSingleton<PdfOrderService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

// Pre-warm OCR model in background so first scan is fast
var ocrService = app.Services.GetRequiredService<OcrService>();
_ = Task.Run(async () =>
{
    try
    {
        await ocrService.EnsureInitializedAsync();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"OCR model ön yükleme hatası: {ex.Message}");
    }
});

app.MapGet("/api/ocr/health", (OcrService ocr, IConfiguration config) =>
{
    return Results.Ok(new
    {
        ready = ocr.IsReady,
        error = ocr.InitError,
        hasDefaultGeminiKey = !string.IsNullOrWhiteSpace(config["Gemini:ApiKey"])
    });
});

app.MapPost("/api/ocr/parse", async (
    HttpRequest request,
    OcrService ocr,
    GeminiVisionService gemini,
    PdfOrderService pdfService,
    IConfiguration config,
    CancellationToken ct) =>
{
    if (!request.HasFormContentType)
    {
        return Results.BadRequest(new { error = "Lütfen multipart/form-data ile bir görsel veya PDF yükleyin." });
    }

    var form = await request.ReadFormAsync(ct);
    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
    var mode = form["mode"].FirstOrDefault() ?? "auto";
    var apiKey = form["apiKey"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        apiKey = config["Gemini:ApiKey"] ?? "";
    }

    if (file is null || file.Length == 0)
    {
        return Results.BadRequest(new { error = "Dosya seçilmedi veya dosya boş." });
    }

    if (file.Length > 20 * 1024 * 1024)
    {
        return Results.BadRequest(new { error = "Dosya boyutu 20 MB'dan büyük olamaz." });
    }

    using var ms = new MemoryStream();
    await file.CopyToAsync(ms, ct);
    var fileBytes = ms.ToArray();
    bool isPdf = file.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
        || string.Equals(file.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase);

    try
    {
        if (string.Equals(mode, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return Results.BadRequest(new { error = "El yazısı (Gemini Free API) modu için ücretsiz Gemini API anahtarı girin." });
            }

            var sw = Stopwatch.StartNew();
            var mime = isPdf
                ? "application/pdf"
                : (string.IsNullOrWhiteSpace(file.ContentType) ? "image/jpeg" : file.ContentType);
            var (order, usage) = await gemini.ParseHandwritingAsync(fileBytes, mime, apiKey, ct);
            sw.Stop();

            return Results.Ok(new
            {
                customerName = order.CustomerName,
                items = order.Items,
                rawText = order.RawText,
                warnings = order.Warnings,
                elapsedMs = sw.ElapsedMilliseconds,
                usedEngine = "gemini",
                tokenUsage = usage
            });
        }

        if (isPdf)
        {
            var (pdfOrder, pdfMs, pageCount) = await pdfService.ParsePdfAsync(fileBytes, ocr, ct);
            bool pdfNeedsAi = string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(apiKey)
                && (pdfOrder.Items.Count == 0 || pdfOrder.Items.Average(i => i.Confidence) < 80);

            if (pdfNeedsAi)
            {
                var sw = Stopwatch.StartNew();
                var (aiOrder, usage) = await gemini.ParseHandwritingAsync(fileBytes, "application/pdf", apiKey, ct);
                sw.Stop();
                return Results.Ok(new
                {
                    customerName = aiOrder.CustomerName,
                    items = aiOrder.Items,
                    rawText = aiOrder.RawText,
                    warnings = aiOrder.Warnings,
                    elapsedMs = pdfMs + sw.ElapsedMilliseconds,
                    pageCount,
                    usedEngine = "gemini",
                    tokenUsage = usage
                });
            }

            return Results.Ok(new
            {
                customerName = pdfOrder.CustomerName,
                items = pdfOrder.Items,
                rawText = pdfOrder.RawText,
                warnings = pdfOrder.Warnings,
                elapsedMs = pdfMs,
                pageCount,
                usedEngine = "pdf"
            });
        }

        // Image: try local PaddleOCR first (free, fast, great for standard 720x840 slips)
        var (localOrder, localMs) = await ocr.RecognizeGlassOrderAsync(fileBytes, ct);
        int rawLineCount = localOrder.RawText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        bool localIsGood = localOrder.Items.Count > 0
            && localOrder.Warnings.Count == 0
            && localOrder.Items.Average(i => i.Confidence) >= 82
            && localOrder.Items.All(i => i.Confidence >= 70)
            && !(rawLineCount >= 5 && localOrder.Items.Count <= 1);

        if (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase)
            && !localIsGood
            && !string.IsNullOrWhiteSpace(apiKey))
        {
            var sw = Stopwatch.StartNew();
            var mime = string.IsNullOrWhiteSpace(file.ContentType) ? "image/jpeg" : file.ContentType;
            var (aiOrder, usage) = await gemini.ParseHandwritingAsync(fileBytes, mime, apiKey, ct);
            sw.Stop();

            return Results.Ok(new
            {
                customerName = aiOrder.CustomerName,
                items = aiOrder.Items,
                rawText = aiOrder.RawText,
                warnings = aiOrder.Warnings,
                elapsedMs = localMs + sw.ElapsedMilliseconds,
                usedEngine = "gemini",
                tokenUsage = usage
            });
        }

        return Results.Ok(new
        {
            customerName = localOrder.CustomerName,
            items = localOrder.Items,
            rawText = localOrder.RawText,
            warnings = localOrder.Warnings,
            elapsedMs = localMs,
            usedEngine = "local"
        });
    }
    catch (Exception ex)
    {
        return Results.Problem(
            detail: ex.Message,
            title: "OCR işlemi başarısız",
            statusCode: 500
        );
    }
});

app.Run();
