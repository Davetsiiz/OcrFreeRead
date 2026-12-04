using OpenCvSharp;
using Sdcb.PaddleInference;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models;
using Sdcb.PaddleOCR.Models.Online;
using System.Diagnostics;

namespace OcrFreeRead.Services;

public sealed class OcrService : IDisposable
{
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private FullOcrModel? _model;
    private PaddleOcrAll? _ocr;

    public bool IsReady => _ocr is not null;
    public string? InitError { get; private set; }

    public async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        if (_ocr is not null) return;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_ocr is not null) return;
            InitError = null;

            var onlineModel = new OnlineFullModels(
                OnlineDetectionModel.ChineseV5,
                OnlineClassificationModel.ChineseMobileV2,
                LocalDictOnlineRecognizationModel.LatinV5
            );

            _model = await onlineModel.DownloadAsync(ct);
            _ocr = new PaddleOcrAll(_model, PaddleDevice.Onnx())
            {
                AllowRotateDetection = false,
                Enable180Classification = false
            };
        }
        catch (Exception ex)
        {
            InitError = ex.Message;
            throw;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<(ParsedGlassOrder Order, long ElapsedMs)> RecognizeGlassOrderAsync(
        byte[] imageBytes,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        await EnsureInitializedAsync(ct);

        using var rawMat = Cv2.ImDecode(imageBytes, ImreadModes.Color);
        if (rawMat.Empty())
        {
            throw new InvalidOperationException("Geçersiz veya okunamayan görüntü dosyası.");
        }

        using var processedMat = PreprocessImage(rawMat);

        PaddleOcrResult result;
        await _runLock.WaitAsync(ct);
        try
        {
            result = _ocr!.Run(processedMat);
        }
        finally
        {
            _runLock.Release();
        }

        var groupedLines = GroupRegionsIntoLines(result.Regions);
        var parsed = GlassOrderParser.Parse(groupedLines);

        sw.Stop();
        return (parsed, sw.ElapsedMilliseconds);
    }

    private static Mat PreprocessImage(Mat src)
    {
        var working = src.Clone();

        // Auto-invert dark-mode screenshots (white text on dark background) for PaddleOCR
        using (var grayCheck = new Mat())
        {
            Cv2.CvtColor(working, grayCheck, ColorConversionCodes.BGR2GRAY);
            if (Cv2.Mean(grayCheck).Val0 < 110)
            {
                Cv2.BitwiseNot(working, working);
            }
        }

        // Upscale small images so thin characters like '"' and 'x' are preserved
        if (working.Width < 1200)
        {
            double scale = 1200.0 / working.Width;
            var resized = new Mat();
            Cv2.Resize(working, resized, new Size(), scale, scale, InterpolationFlags.Cubic);
            working.Dispose();
            working = resized;
        }
        else if (working.Width > 2600)
        {
            double scale = 2600.0 / working.Width;
            var resized = new Mat();
            Cv2.Resize(working, resized, new Size(), scale, scale, InterpolationFlags.Area);
            working.Dispose();
            working = resized;
        }

        // Apply CLAHE on L-channel to normalize shadows on photographed paper
        using var lab = new Mat();
        Cv2.CvtColor(working, lab, ColorConversionCodes.BGR2Lab);
        var channels = Cv2.Split(lab);
        try
        {
            using var clahe = Cv2.CreateCLAHE(clipLimit: 2.0, tileGridSize: new Size(8, 8));
            clahe.Apply(channels[0], channels[0]);
            Cv2.Merge(channels, lab);
            Cv2.CvtColor(lab, working, ColorConversionCodes.Lab2BGR);
        }
        finally
        {
            foreach (var ch in channels) ch.Dispose();
        }

        return working;
    }

    private static List<(string Text, double Confidence)> GroupRegionsIntoLines(PaddleOcrResultRegion[] regions)
    {
        if (regions.Length == 0) return [];

        var sorted = regions
            .Where(r => !string.IsNullOrWhiteSpace(r.Text))
            .OrderBy(r => r.Rect.Center.Y)
            .ToList();

        var rows = new List<List<PaddleOcrResultRegion>>();

        foreach (var region in sorted)
        {
            float y = region.Rect.Center.Y;
            float h = Math.Min(region.Rect.Size.Height, region.Rect.Size.Width);
            float tolerance = Math.Max(12f, h * 0.65f);

            var matchingRow = rows.LastOrDefault(row =>
            {
                float avgY = row.Average(r => r.Rect.Center.Y);
                return Math.Abs(y - avgY) <= tolerance;
            });

            if (matchingRow is not null)
            {
                matchingRow.Add(region);
            }
            else
            {
                rows.Add([region]);
            }
        }

        return rows
            .Select(row =>
            {
                var ordered = row.OrderBy(r => r.Rect.Center.X).ToList();
                var text = string.Join(" ", ordered.Select(r => r.Text.Trim()));
                double avgConf = ordered.Average(r => (double)r.Score);
                return (text, avgConf);
            })
            .ToList();
    }

    public void Dispose()
    {
        _ocr?.Dispose();
        _initLock.Dispose();
        _runLock.Dispose();
    }
}
