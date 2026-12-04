using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OcrFreeRead.Services;

public sealed record MatchResult(string CorrectedText, bool WasCorrected, string? Suggestion);

public static class GlassDictionaryMatcher
{
    private static readonly Lazy<List<(string Original, string Normalized)>> Keywords = new(LoadKeywords);
    private static readonly Lazy<List<(string Original, string Normalized)>> SingleWords = new(() =>
        Keywords.Value
            .Where(k => !k.Original.Contains(' '))
            .ToList()
    );

    private static List<(string Original, string Normalized)> LoadKeywords()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Data", "glass_keywords.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "Data", "glass_keywords.json")
        };

        var path = candidates.FirstOrDefault(File.Exists);
        if (path is null) return [];

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<string>>(json) ?? [];
            return list
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => (Original: s.Trim(), Normalized: NormalizeForCompare(s)))
                .DistinctBy(x => x.Normalized)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public static MatchResult Match(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || Keywords.Value.Count == 0)
        {
            return new MatchResult(input, false, null);
        }

        var trimmed = input.Trim();
        var normInput = NormalizeForCompare(trimmed);

        // 1. Exact normalized match (e.g. "4+4 temper" -> "4+4 Temper", "gunes kirici" -> "Güneş Kırıcı")
        var exact = Keywords.Value.FirstOrDefault(k => k.Normalized == normInput);
        if (!string.IsNullOrEmpty(exact.Original))
        {
            bool changed = !string.Equals(trimmed, exact.Original, StringComparison.Ordinal);
            return new MatchResult(exact.Original, changed, null);
        }

        // Protect alphanumeric stock codes like "dc4124dc" (has both letters and digits without spaces/+)
        if (LooksLikeStockCode(trimmed))
        {
            return new MatchResult(trimmed, false, null);
        }

        // 2. Full-phrase Levenshtein match
        var bestPhrase = FindBestMatch(normInput, Keywords.Value);
        if (bestPhrase.Score >= 0.74)
        {
            return new MatchResult(bestPhrase.Original, true, null);
        }

        // 3. Word-by-word correction for multi-word descriptions (e.g. "temprli 8 mm rodajli" -> "Temperli 8 mm Rodajlı")
        var words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 1)
        {
            bool anyWordChanged = false;
            var correctedWords = new List<string>(words.Length);

            foreach (var word in words)
            {
                if (LooksLikeStockCode(word) || word.All(char.IsDigit) || word.Equals("mm", StringComparison.OrdinalIgnoreCase))
                {
                    correctedWords.Add(word);
                    continue;
                }

                var normWord = NormalizeForCompare(word);
                var bestWord = FindBestMatch(normWord, SingleWords.Value);
                if (bestWord.Score >= 0.75)
                {
                    if (!string.Equals(word, bestWord.Original, StringComparison.Ordinal))
                    {
                        anyWordChanged = true;
                    }
                    correctedWords.Add(bestWord.Original);
                }
                else
                {
                    correctedWords.Add(word);
                }
            }

            if (anyWordChanged)
            {
                return new MatchResult(string.Join(" ", correctedWords), true, null);
            }
        }

        // 4. Gray-zone suggestion (0.58 - 0.74)
        if (bestPhrase.Score >= 0.58)
        {
            return new MatchResult(trimmed, false, bestPhrase.Original);
        }

        return new MatchResult(trimmed, false, null);
    }

    private static (string Original, double Score) FindBestMatch(
        string normInput,
        List<(string Original, string Normalized)> candidates)
    {
        string bestOriginal = string.Empty;
        double bestScore = 0;

        foreach (var (original, normCandidate) in candidates)
        {
            int maxLen = Math.Max(normInput.Length, normCandidate.Length);
            if (maxLen == 0) continue;

            // Quick length-difference bound to skip obvious non-matches
            if (Math.Abs(normInput.Length - normCandidate.Length) > maxLen * 0.45)
                continue;

            int dist = LevenshteinDistance(normInput, normCandidate);
            double score = 1.0 - (double)dist / maxLen;
            if (score > bestScore)
            {
                bestScore = score;
                bestOriginal = original;
            }
        }

        return (bestOriginal, bestScore);
    }

    private static bool LooksLikeStockCode(string token)
    {
        if (token.Contains(' ') || token.Contains('+')) return false;
        if (Regex.IsMatch(token, @"^\d+mm$", RegexOptions.IgnoreCase)) return false;
        bool hasLetter = token.Any(char.IsLetter);
        bool hasDigit = token.Any(char.IsDigit);
        return hasLetter && hasDigit && token.Length >= 5;
    }

    private static string NormalizeForCompare(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text.ToLowerInvariant())
        {
            sb.Append(ch switch
            {
                'ğ' => 'g',
                'ü' => 'u',
                'ş' => 's',
                'ı' => 'i',
                'ö' => 'o',
                'ç' => 'c',
                _ => ch
            });
        }
        return Regex.Replace(sb.ToString().Trim(), @"\s+", " ");
    }

    private static int LevenshteinDistance(string a, string b)
    {
        int n = a.Length;
        int m = b.Length;
        if (n == 0) return m;
        if (m == 0) return n;

        var prev = new int[m + 1];
        var curr = new int[m + 1];

        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost
                );
            }
            (prev, curr) = (curr, prev);
        }

        return prev[m];
    }
}
