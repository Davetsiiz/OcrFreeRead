using System.Diagnostics;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace OcrFreeRead.Services;

public sealed class PdfOrderService
{
    public async Task<(ParsedGlassOrder Order, long ElapsedMs, int PageCount)> ParsePdfAsync(
        byte[] pdfBytes,
        OcrService ocrService,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var allLines = new List<(string Text, double Confidence)>();
        int pageCount;

        using (var document = PdfDocument.Open(pdfBytes))
        {
            pageCount = document.NumberOfPages;

            foreach (var page in document.GetPages())
            {
                ct.ThrowIfCancellationRequested();
                var words = page.GetWords().ToList();

                if (words.Count > 0)
                {
                    allLines.AddRange(GroupWordsIntoLines(words));
                }
                else
                {
                    // Scanned / image-only PDF page: run OCR on embedded images
                    foreach (var img in page.GetImages())
                    {
                        byte[]? imgBytes = null;
                        if (img.TryGetPng(out var pngBytes))
                        {
                            imgBytes = pngBytes;
                        }
                        else if (img.RawBytes.Length > 0)
                        {
                            imgBytes = img.RawBytes.ToArray();
                        }

                        if (imgBytes is { Length: > 0 })
                        {
                            try
                            {
                                var (imgOrder, _) = await ocrService.RecognizeGlassOrderAsync(imgBytes, ct);
                                if (!string.IsNullOrWhiteSpace(imgOrder.RawText))
                                {
                                    foreach (var l in imgOrder.RawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                                    {
                                        allLines.Add((l, 0.9));
                                    }
                                }
                            }
                            catch
                            {
                                // Skip unreadable raw stream images
                            }
                        }
                    }
                }
            }
        }

        var parsed = GlassOrderParser.Parse(allLines);
        sw.Stop();
        return (parsed, sw.ElapsedMilliseconds, pageCount);
    }

    private static List<(string Text, double Confidence)> GroupWordsIntoLines(List<Word> words)
    {
        var ordered = words
            .Where(w => !string.IsNullOrWhiteSpace(w.Text))
            .OrderByDescending(w => w.BoundingBox.Bottom)
            .ToList();

        var rows = new List<List<Word>>();

        foreach (var word in ordered)
        {
            double y = word.BoundingBox.Bottom;
            double h = Math.Max(6.0, word.BoundingBox.Height);
            double tolerance = h * 0.6;

            var matchingRow = rows.LastOrDefault(row =>
            {
                double avgY = row.Average(w => w.BoundingBox.Bottom);
                return Math.Abs(y - avgY) <= tolerance;
            });

            if (matchingRow is not null)
            {
                matchingRow.Add(word);
            }
            else
            {
                rows.Add([word]);
            }
        }

        return rows
            .Select(row =>
            {
                var lineText = string.Join(" ", row.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text.Trim()));
                return (lineText, 1.0);
            })
            .ToList();
    }
}
