using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace OcrFreeRead.Services;

public sealed record TokenUsage(int PromptTokens, int OutputTokens, int TotalTokens);

public sealed class GeminiVisionService
{
    private static readonly HttpClient Http = CreateIpv4PreferredHttpClient();

    private static HttpClient CreateIpv4PreferredHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (context, cancellationToken) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
                var ordered = addresses
                    .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                    .ToArray();

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(ordered, context.DnsEndPoint.Port, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
    }

    public async Task<(ParsedGlassOrder Order, TokenUsage? Usage)> ParseHandwritingAsync(
        byte[] imageBytes,
        string mimeType,
        string apiKey,
        CancellationToken ct = default)
    {
        var base64 = Convert.ToBase64String(imageBytes);

        var prompt = """
            Bu fotoğraftaki cam ölçü kağıdını oku ve SADECE geçerli bir JSON döndür.
            Kurallar:
            1. Türkçe karakterleri (ç, ğ, ı, İ, ö, ş, ü) birebir doğru koru ve bozma.
            2. Her ölçü satırı için width (en, mm tam sayı), height (boy, mm tam sayı), quantity (adet, yazılmamışsa 1), glassType (cam tipi/kod), inheritedFromPrevious (eğer " veya '' gibi denden işareti varsa bir üst satırın glassType değerini kopyala ve true yap, yoksa false) alanlarını doldur.
            3. Eğer birden fazla satır büyük bir parantez "}" veya ok ile tek bir cam tipine (ör. "4+4 temper") bağlanmışsa, o gruptaki tüm satırların glassType alanına o cam tipini yaz.
            4. Eğer satırda "x 5 adet" veya "5 adet" gibi adet varsa quantity alanına yaz, glassType içine koyma.
            5. Ölçü dışındaki müşteri adı / not satırını customerName alanına yaz.
            6. rawText alanına kağıtta okuduğun ham satırları yaz.
            7. Emin olamadığın satırlar için warnings dizisine kısa Türkçe uyarı ekle.

            JSON şeması:
            {
              "customerName": "string",
              "rawText": "string",
              "warnings": ["string"],
              "items": [
                {
                  "rowNumber": 1,
                  "width": 1920,
                  "height": 1500,
                  "quantity": 5,
                  "glassType": "",
                  "inheritedFromPrevious": false,
                  "confidence": 95
                }
              ]
            }
            """;

        var body = new
        {
            contents = new[]
            {
                new
                {
                    parts = new object[]
                    {
                        new { text = prompt },
                        new { inline_data = new { mime_type = mimeType, data = base64 } }
                    }
                }
            },
            generationConfig = new
            {
                temperature = 0.1,
                responseMimeType = "application/json"
            }
        };

        var url = "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:generateContent";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey.Trim());

        using var res = await Http.SendAsync(req, ct);
        var json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Gemini API hatası ({(int)res.StatusCode}): {json}");
        }

        using var doc = JsonDocument.Parse(json);
        var text = doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString();

        TokenUsage? usage = null;
        if (doc.RootElement.TryGetProperty("usageMetadata", out var usageEl))
        {
            int promptTokens = usageEl.TryGetProperty("promptTokenCount", out var p) ? p.GetInt32() : 0;
            int outputTokens = usageEl.TryGetProperty("candidatesTokenCount", out var o) ? o.GetInt32() : 0;
            int totalTokens = usageEl.TryGetProperty("totalTokenCount", out var t) ? t.GetInt32() : promptTokens + outputTokens;
            usage = new TokenUsage(promptTokens, outputTokens, totalTokens);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("Gemini API boş yanıt döndürdü.");
        }

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var parsed = JsonSerializer.Deserialize<GeminiOrderDto>(text, options)
            ?? throw new InvalidOperationException("Gemini JSON yanıtı ayrıştırılamadı.");

        var items = (parsed.Items ?? []).Select((item, idx) =>
        {
            var matched = GlassDictionaryMatcher.Match(item.GlassType ?? "");
            return new GlassItem(
                RowNumber: idx + 1,
                Width: item.Width,
                Height: item.Height,
                GlassType: matched.CorrectedText,
                InheritedFromPrevious: item.InheritedFromPrevious,
                RawLine: $"{item.Width}x{item.Height}" + (item.Quantity > 1 ? $" x{item.Quantity} adet" : "") + $" {matched.CorrectedText}",
                Confidence: item.Confidence > 0 ? item.Confidence : 95,
                Quantity: item.Quantity > 0 ? item.Quantity : 1
            );
        }).ToList();

        var order = new ParsedGlassOrder(
            parsed.CustomerName ?? "",
            items,
            parsed.RawText ?? "",
            parsed.Warnings ?? []
        );

        return (order, usage);
    }

    private sealed class GeminiOrderDto
    {
        public string? CustomerName { get; set; }
        public string? RawText { get; set; }
        public List<string>? Warnings { get; set; }
        public List<GeminiItemDto>? Items { get; set; }
    }

    private sealed class GeminiItemDto
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public int Quantity { get; set; } = 1;
        public string? GlassType { get; set; }
        public bool InheritedFromPrevious { get; set; }
        public double Confidence { get; set; } = 95;
    }
}
