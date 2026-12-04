using System.Text.RegularExpressions;

namespace OcrFreeRead.Services;

public record GlassItem(
    int RowNumber,
    int Width,
    int Height,
    string GlassType,
    bool InheritedFromPrevious,
    string RawLine,
    double Confidence,
    int Quantity = 1
);

public record ParsedGlassOrder(
    string CustomerName,
    List<GlassItem> Items,
    string RawText,
    List<string> Warnings
);

public static partial class GlassOrderParser
{
    // Matches dimensions like 720x840, 720 x 840, 720x840mm, or table rows like "1 950 450 950 x 450 4+4 Temper"
    [GeneratedRegex(@"(?:^|\s)([0-9OoIl]{2,5})\s*[xX×\*х]\s*([0-9OoIl]{2,5})(?:\s*mm)?(?:\s+(.*))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex DimensionLineRegex();

    private static readonly HashSet<string> DittoTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "\"", "''", "``", "“", "”", ",,", "’’", "‘’", "″", "〃", "-", "=", "ayni", "aynı",
        "I", "II", "l", "ll", "|", "||", "/", "//"
    };

    public static ParsedGlassOrder Parse(IEnumerable<(string Text, double Confidence)> lines)
    {
        var rawLines = lines
            .Select(l => (Text: NormalizeLine(l.Text), l.Confidence))
            .Where(l => !string.IsNullOrWhiteSpace(l.Text))
            .ToList();

        var items = new List<GlassItem>();
        var nonDimensionLines = new List<string>();
        var warnings = new List<string>();
        string lastGlassType = string.Empty;
        int row = 1;

        foreach (var (line, confidence) in rawLines)
        {
            var match = DimensionLineRegex().Match(line);
            if (match.Success)
            {
                var wStr = FixDigitConfusions(match.Groups[1].Value);
                var hStr = FixDigitConfusions(match.Groups[2].Value);

                if (int.TryParse(wStr, out int width) && int.TryParse(hStr, out int height))
                {
                    var rest = match.Groups[3].Value.Trim();
                    int quantity = 1;
                    var qtyMatch = Regex.Match(rest, @"(?:^|\s)[xX×\*]?\s*(\d{1,3})\s*adet\b", RegexOptions.IgnoreCase);
                    if (qtyMatch.Success && int.TryParse(qtyMatch.Groups[1].Value, out int parsedQty) && parsedQty > 0)
                    {
                        quantity = parsedQty;
                        rest = (rest[..qtyMatch.Index] + " " + rest[(qtyMatch.Index + qtyMatch.Length)..]).Trim();
                    }

                    bool inherited = false;
                    string glassType;

                    if (string.IsNullOrWhiteSpace(rest) || IsDitto(rest))
                    {
                        if (!string.IsNullOrWhiteSpace(lastGlassType))
                        {
                            glassType = lastGlassType;
                            inherited = true;
                        }
                        else
                        {
                            glassType = "";
                            warnings.Add($"Satır {row} ({width}x{height}): Cam tipi belirtilmemiş veya üst satırdan kopyalanamadı.");
                        }
                    }
                    else
                    {
                        var matched = GlassDictionaryMatcher.Match(rest);
                        glassType = matched.CorrectedText;
                        lastGlassType = glassType;
                        if (matched.Suggestion is not null)
                        {
                            warnings.Add($"Satır {row} ({width}x{height}): '{rest}' yerine '{matched.Suggestion}' olabilir mi?");
                        }
                    }

                    if (confidence < 0.75)
                    {
                        warnings.Add($"Satır {row} ({width}x{height}): Düşük okuma güveni (%{Math.Round(confidence * 100)}), lütfen kontrol edin.");
                    }
                    if (width < 50 || height < 50 || width > 3500 || height > 3500)
                    {
                        warnings.Add($"Satır {row} ({width}x{height}): Olağandışı ölçü (<50 mm veya >3500 mm), lütfen kontrol edin.");
                    }

                    items.Add(new GlassItem(
                        RowNumber: row++,
                        Width: width,
                        Height: height,
                        GlassType: glassType,
                        InheritedFromPrevious: inherited,
                        RawLine: line,
                        Confidence: Math.Round(confidence * 100, 1),
                        Quantity: quantity
                    ));
                    continue;
                }
            }

            nonDimensionLines.Add(line);
        }

        // Prefer explicit "Başlık:" / "Müşteri:" / "Firma:" line if present, otherwise use non-header lines
        var explicitCustomer = nonDimensionLines
            .Select(l => Regex.Match(l, @"^(?:Başlık|Müşteri|Firma)\s*:\s*(.+)$", RegexOptions.IgnoreCase))
            .FirstOrDefault(m => m.Success);

        string customerName;
        if (explicitCustomer is not null)
        {
            customerName = explicitCustomer.Groups[1].Value.Trim();
        }
        else
        {
            var filtered = nonDimensionLines
                .Where(l => !l.StartsWith("Sıra ", StringComparison.OrdinalIgnoreCase)
                         && !l.Equals("Okunan Bilgiler", StringComparison.OrdinalIgnoreCase))
                .ToList();
            customerName = filtered.Count > 1 ? string.Join(" ", filtered) : (filtered.LastOrDefault() ?? "");
        }

        var rawText = string.Join(Environment.NewLine, rawLines.Select(l => l.Text));
        return new ParsedGlassOrder(customerName, items, rawText, warnings);
    }

    private static string NormalizeLine(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        return Regex.Replace(input.Trim(), @"\s+", " ");
    }

    private static string FixDigitConfusions(string token)
    {
        return token
            .Replace('O', '0')
            .Replace('o', '0')
            .Replace('l', '1')
            .Replace('I', '1');
    }

    private static bool IsDitto(string text)
    {
        var cleaned = text.Trim();
        if (DittoTokens.Contains(cleaned)) return true;
        // e.g. quoted punctuation only
        return cleaned.All(c => c is '"' or '\'' or '`' or '“' or '”' or ',' or '’' or '‘' or '″' or '〃');
    }
}
