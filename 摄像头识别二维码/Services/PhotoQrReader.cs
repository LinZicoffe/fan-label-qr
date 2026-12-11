using System.Runtime.InteropServices;
using OpenCvSharp;
using ZXingCpp;

namespace 摄像头识别二维码.Services;

public sealed class PhotoQrHit
{
    public PhotoQrHit(int index, string content, Point2f[] corners)
    {
        Index = index;
        Content = content;
        Corners = corners;
    }

    public int Index { get; }

    public string Content { get; }

    public Point2f[] Corners { get; }
}

public sealed class PhotoScan
{
    public PhotoScan(Mat image, IReadOnlyList<PhotoQrHit> codes, bool truncated)
    {
        Image = image;
        Codes = codes;
        Truncated = truncated;
    }

    /// <summary>
    /// 标好二维码位置的照片。调用方用完后必须释放。
    /// </summary>
    public Mat Image { get; }

    public IReadOnlyList<PhotoQrHit> Codes { get; }

    public bool Truncated { get; }
}

/// <summary>
/// 与 fan-label-recognition/read_fan_label.py 的 read_photo_qr 相同：
/// 先用 zxing-cpp 读整张照片，再把白色圆形铭牌放大后重试。
/// </summary>
public static class PhotoQrReader
{
    public const int MaxCodes = 10;

    private static readonly int[] Scales = [1, 2, 3, 4, 6];

    private static readonly Scalar[] BoxColors =
    [
        new(80, 180, 60),
        new(40, 140, 240),
        new(220, 160, 40),
        new(60, 60, 220),
        new(180, 80, 200),
        new(180, 200, 40),
        new(40, 180, 220),
        new(140, 100, 60),
        new(80, 80, 160),
        new(160, 80, 80),
    ];

    public static PhotoScan Read(Mat image)
    {
        var found = FindCodes(image);
        var truncated = found.Count > MaxCodes;
        if (truncated)
        {
            found.RemoveRange(MaxCodes, found.Count - MaxCodes);
        }

        var annotated = image.Clone();
        Draw(annotated, found);
        var hits = new List<PhotoQrHit>(found.Count);
        for (var i = 0; i < found.Count; i++)
        {
            hits.Add(new PhotoQrHit(i + 1, found[i].Text, found[i].Corners));
        }

        return new PhotoScan(annotated, hits, truncated);
    }

    /// <summary>
    /// 找出对焦该对准的白色圆形铭牌，返回它在图中的外接矩形；没有铭牌时返回 null。
    /// 外形过滤与 Read 相同。窗户这类贴着画面边缘、中间又没有印刷细节的亮块不算铭牌；
    /// 风扇放在白台面或窗前时，亮背景会把铭牌包住，第一次找不到就先去掉连到边缘的亮背景再找。
    /// </summary>
    public static Rect? FindLargestLabel(Mat image)
    {
        using var gray = new Mat();
        Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        var found = ChooseLabel(gray, gray);
        if (found is null || IsGlare(gray, found.Value))
        {
            using var isolated = WithoutBorderBackground(gray);
            var hidden = ChooseLabel(isolated, gray);
            if (hidden is not null)
            {
                return hidden;
            }
        }

        return found is { } region && !IsGlare(gray, region) ? region : null;
    }

    // 在圆形候选里挑印刷细节最多的一块。贴边的亮窗、纯白光斑没有铭牌上的文字和二维码。
    private static Rect? ChooseLabel(Mat source, Mat detail)
    {
        Rect? best = null;
        var bestScore = 0.0;
        foreach (var region in FindLabelRegions(source))
        {
            if (TouchesBorder(region, detail.Width, detail.Height))
            {
                continue;
            }

            var score = InteriorDetail(detail, region);
            if (score <= bestScore)
            {
                continue;
            }

            bestScore = score;
            best = region;
        }

        return bestScore < 1 ? null : best;
    }

    private static bool TouchesBorder(Rect region, int width, int height)
    {
        const int margin = 3;
        return region.X <= margin
            || region.Y <= margin
            || region.Right >= width - margin
            || region.Bottom >= height - margin;
    }

    private static bool IsGlare(Mat gray, Rect region)
    {
        using var view = new Mat(gray, region);
        Cv2.MeanStdDev(view, out var mean, out var deviation);
        return mean.Val0 > 235 && deviation.Val0 < 18;
    }

    private static double InteriorDetail(Mat gray, Rect region)
    {
        if (region.Width < 4 || region.Height < 4)
        {
            return 0;
        }

        using var view = new Mat(gray, region);
        Cv2.MeanStdDev(view, out var mean, out var deviation);
        if (mean.Val0 > 245 && deviation.Val0 < 12)
        {
            return 0;
        }

        using var small = new Mat();
        Cv2.Resize(view, small, new Size(64, 64), 0, 0, InterpolationFlags.Area);
        using var laplacian = new Mat();
        Cv2.Laplacian(small, laplacian, MatType.CV_64F);
        Cv2.MeanStdDev(laplacian, out _, out var spread);
        return spread.Val0 * spread.Val0;
    }

    // 把连到画面边缘的亮区域从 Otsu 掩码里去掉，返回只含「被包在里面的亮块」的二值图。
    // 四周补一圈亮边再从角落漫填，就能一次标记所有连到边缘的亮区域。
    private static Mat WithoutBorderBackground(Mat gray)
    {
        using var mask = new Mat();
        Cv2.Threshold(gray, mask, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        using var padded = new Mat();
        Cv2.CopyMakeBorder(mask, padded, 1, 1, 1, 1, BorderTypes.Constant, Scalar.All(255));
        using var fillMask = new Mat(padded.Rows + 2, padded.Cols + 2, MatType.CV_8UC1, Scalar.All(0));
        Cv2.FloodFill(padded, fillMask, new Point(0, 0), Scalar.All(128), out _);

        // 漫填后：128 是连到边缘的背景，0 是暗处，255 才是被包住的亮块。
        var isolated = new Mat();
        using var inner = new Mat(padded, new Rect(1, 1, mask.Width, mask.Height));
        Cv2.Threshold(inner, isolated, 200, 255, ThresholdTypes.Binary);
        return isolated;
    }

    private static List<LocatedCode> FindCodes(Mat image)
    {
        var downscale = Math.Min(image.Width, image.Height) >= 2000;
        var decoded = ReadQr(image, downscale)
            .Select(hit => ToLocated(hit, 0, 0, 1))
            .ToList();

        using var gray = new Mat();
        Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        foreach (var region in FindLabelRegions(gray))
        {
            if (decoded.Any(code => region.Contains((int)code.CenterX, (int)code.CenterY)))
            {
                continue;
            }

            using var view = new Mat(gray, region);
            using var roi = view.Clone();
            foreach (var hit in ReadLabelQr(roi))
            {
                var corners = hit.Corners
                    .Select(point => new Point2f(point.X + region.X, point.Y + region.Y))
                    .ToArray();
                var center = Center(corners);
                decoded.Add(new LocatedCode(hit.Text, corners, center.X, center.Y));
            }
        }

        ReadDigitalZoom(image, decoded);

        return decoded
            .GroupBy(code => code.Text)
            .Select(group => group.First())
            .OrderBy(code => code.CenterX)
            .ThenBy(code => code.CenterY)
            .ToList();
    }

    private static List<RawHit> ReadLabelQr(Mat region)
    {
        foreach (var scale in Scales)
        {
            using var enlarged = new Mat();
            Cv2.Resize(
                region,
                enlarged,
                new Size(region.Width * scale, region.Height * scale),
                0,
                0,
                InterpolationFlags.Cubic);
            var border = 5 * scale;
            using (var padded = Pad(enlarged, border))
            {
                var hits = ReadQr(padded, tryDownscale: false);
                if (hits.Count > 0)
                {
                    return MapToRegion(hits, border, scale);
                }
            }

            var block = 12 * scale + 1;
            if (enlarged.Width <= block || enlarged.Height <= block)
            {
                continue;
            }

            using var binary = new Mat();
            Cv2.AdaptiveThreshold(
                enlarged,
                binary,
                255,
                AdaptiveThresholdTypes.GaussianC,
                ThresholdTypes.Binary,
                block,
                5);
            using var paddedBinary = Pad(binary, border);
            var binaryHits = ReadQr(paddedBinary, tryDownscale: false);
            if (binaryHits.Count > 0)
            {
                return MapToRegion(binaryHits, border, scale);
            }
        }

        return [];
    }

    private static List<Rect> FindLabelRegions(Mat gray)
    {
        using var mask = new Mat();
        Cv2.Threshold(gray, mask, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(11, 11));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        Cv2.FindContours(
            mask,
            out var contours,
            out _,
            RetrievalModes.External,
            ContourApproximationModes.ApproxSimple);

        var minSize = Math.Min(gray.Width, gray.Height) * 0.04;
        var regions = new List<Rect>();
        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            var size = Math.Min(box.Width, box.Height);
            var ratio = box.Height == 0 ? 0 : (double)box.Width / box.Height;
            if (size < minSize || ratio is < 0.8 or > 1.25)
            {
                continue;
            }

            var area = Cv2.ContourArea(contour);
            var perimeter = Cv2.ArcLength(contour, true);
            if (perimeter <= 0 || box.Width <= 0 || box.Height <= 0)
            {
                continue;
            }

            var roundness = 4 * Math.PI * area / (perimeter * perimeter);
            var coverage = area / (box.Width * box.Height);
            if (roundness < 0.76 || coverage is < 0.6 or > 0.87)
            {
                continue;
            }

            var margin = (int)Math.Round(size * 0.06);
            var x = Math.Max(0, box.X - margin);
            var y = Math.Max(0, box.Y - margin);
            var right = Math.Min(gray.Width, box.X + box.Width + margin);
            var bottom = Math.Min(gray.Height, box.Y + box.Height + margin);
            if (right > x && bottom > y)
            {
                regions.Add(new Rect(x, y, right - x, bottom - y));
            }
        }

        return regions;
    }

    private static List<RawHit> ReadQr(Mat image, bool tryDownscale)
    {
        if (image.Empty())
        {
            return [];
        }

        var length = (int)image.Step() * image.Rows;
        var buffer = new byte[length];
        Marshal.Copy(image.Data, buffer, 0, length);
        var format = image.Channels() == 1 ? ImageFormat.Lum : ImageFormat.BGR;
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var view = new ImageView(handle.AddrOfPinnedObject(), image.Width, image.Height, format, (int)image.Step());
            using var reader = new BarcodeReader
            {
                Formats = BarcodeFormat.QRCode,
                TryHarder = true,
                TryRotate = true,
                TryInvert = true,
                TryDownscale = tryDownscale,
                MaxNumberOfSymbols = MaxCodes,
            };

            var found = new List<RawHit>();
            foreach (var barcode in reader.From(view))
            {
                using (barcode)
                {
                    if (!barcode.IsValid || string.IsNullOrWhiteSpace(barcode.Text))
                    {
                        continue;
                    }

                    var position = barcode.Position;
                    found.Add(new RawHit(
                        barcode.Text.Trim(),
                        [
                            ToPoint(position.TopLeft),
                            ToPoint(position.TopRight),
                            ToPoint(position.BottomRight),
                            ToPoint(position.BottomLeft),
                        ]));
                }
            }

            return found;
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// 数字放大只能拉开已经拍清楚的模块，补不回失焦糊掉的细节。
    /// 整幅放大 2 倍，再把画面中心放大 3 倍；铭牌检测失败时仍能扫到较小的码。
    /// </summary>
    private static void ReadDigitalZoom(Mat image, List<LocatedCode> decoded)
    {
        if (decoded.Count >= MaxCodes || image.Width > 2200)
        {
            return;
        }

        using (var sharp = Sharpen(image))
        using (var enlarged = new Mat())
        {
            Cv2.Resize(sharp, enlarged, new Size(sharp.Width * 2, sharp.Height * 2), 0, 0, InterpolationFlags.Cubic);
            AddHits(decoded, ReadQr(enlarged, tryDownscale: false), 0, 0, 2);
        }

        if (decoded.Count >= MaxCodes)
        {
            return;
        }

        var cropWidth = Math.Max(1, (int)(image.Width * 0.6));
        var cropHeight = Math.Max(1, (int)(image.Height * 0.6));
        var originX = (image.Width - cropWidth) / 2;
        var originY = (image.Height - cropHeight) / 2;
        using var centerView = new Mat(image, new Rect(originX, originY, cropWidth, cropHeight));
        using var center = centerView.Clone();
        using var centerSharp = Sharpen(center);
        using var centerBig = new Mat();
        Cv2.Resize(
            centerSharp,
            centerBig,
            new Size(centerSharp.Width * 3, centerSharp.Height * 3),
            0,
            0,
            InterpolationFlags.Cubic);
        AddHits(decoded, ReadQr(centerBig, tryDownscale: false), originX, originY, 3);
    }

    private static void AddHits(List<LocatedCode> decoded, IReadOnlyList<RawHit> hits, double originX, double originY, double scale)
    {
        foreach (var hit in hits)
        {
            if (decoded.Any(code => code.Text == hit.Text))
            {
                continue;
            }

            decoded.Add(ToLocated(hit, originX, originY, scale));
            if (decoded.Count >= MaxCodes)
            {
                return;
            }
        }
    }

    private static LocatedCode ToLocated(RawHit hit, double originX, double originY, double scale)
    {
        var corners = hit.Corners
            .Select(point => new Point2f((float)(originX + point.X / scale), (float)(originY + point.Y / scale)))
            .ToArray();
        var center = Center(corners);
        return new LocatedCode(hit.Text, corners, center.X, center.Y);
    }

    private static Mat Sharpen(Mat source)
    {
        using var blurred = new Mat();
        Cv2.GaussianBlur(source, blurred, new Size(0, 0), 1.1);
        var sharp = new Mat();
        Cv2.AddWeighted(source, 1.5, blurred, -0.5, 0, sharp);
        return sharp;
    }

    private static List<RawHit> MapToRegion(IReadOnlyList<RawHit> hits, int border, int scale)
    {
        return hits
            .Select(hit => new RawHit(
                hit.Text,
                hit.Corners
                    .Select(point => new Point2f((point.X - border) / scale, (point.Y - border) / scale))
                    .ToArray()))
            .ToList();
    }

    private static Mat Pad(Mat source, int border)
    {
        var padded = new Mat();
        Cv2.CopyMakeBorder(source, padded, border, border, border, border, BorderTypes.Constant, Scalar.All(255));
        return padded;
    }

    private static void Draw(Mat image, IReadOnlyList<LocatedCode> codes)
    {
        // 按图像长边自适应缩放线宽与字号（以 1600px 预览宽为基准），避免高分辨率原图缩放到界面显示时标注过细。
        var scale = Math.Max(1.0, Math.Max(image.Width, image.Height) / 1600.0);
        var boxThickness = Math.Max(3, (int)Math.Round(3.5 * scale));
        var fontScale = 0.9 * scale;
        var textThickness = Math.Max(2, (int)Math.Round(2.2 * scale));
        var textMargin = Math.Max(8, (int)Math.Round(10 * scale));

        for (var i = 0; i < codes.Count; i++)
        {
            var corners = codes[i].Corners;
            if (corners.Length != 4)
            {
                continue;
            }

            var polygon = corners
                .Select(point => new Point(
                    (int)Math.Round(Math.Clamp(point.X, 0, image.Width - 1)),
                    (int)Math.Round(Math.Clamp(point.Y, 0, image.Height - 1))))
                .ToArray();
            var color = BoxColors[i % BoxColors.Length];
            Cv2.Polylines(image, [polygon], true, color, boxThickness, LineTypes.AntiAlias);

            var top = polygon.OrderBy(point => point.Y).ThenBy(point => point.X).First();
            var label = (i + 1).ToString();
            var textSize = Cv2.GetTextSize(
                label,
                HersheyFonts.HersheySimplex,
                fontScale,
                textThickness,
                out var baseline);
            var maxX = Math.Max(textMargin, image.Width - textSize.Width - textMargin);
            var textX = Math.Clamp(top.X, textMargin, maxX);
            var minY = textSize.Height + textMargin;
            var maxY = Math.Max(minY, image.Height - baseline - textMargin);
            var textY = Math.Clamp(top.Y - textMargin, minY, maxY);
            Cv2.PutText(
                image,
                label,
                new Point(textX, textY),
                HersheyFonts.HersheySimplex,
                fontScale,
                color,
                textThickness,
                LineTypes.AntiAlias);
        }
    }

    private static Point2f ToPoint(PointI point) => new(point.X, point.Y);

    private static Point2f Center(IReadOnlyList<Point2f> corners)
    {
        var x = corners.Average(point => point.X);
        var y = corners.Average(point => point.Y);
        return new Point2f((float)x, (float)y);
    }

    private readonly record struct RawHit(string Text, Point2f[] Corners);

    private readonly record struct LocatedCode(string Text, Point2f[] Corners, double CenterX, double CenterY);
}
