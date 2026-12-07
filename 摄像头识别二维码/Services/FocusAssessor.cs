using OpenCvSharp;

namespace 摄像头识别二维码.Services;

/// <summary>
/// 对焦辅助的一帧结果。调用方获得所有权，用完后必须释放。
/// </summary>
public sealed class FocusUpdate : IDisposable
{
    public FocusUpdate(Mat crop, Rect2f sampleRegion, Rect2f? labelRegion, double score)
    {
        Crop = crop;
        SampleRegion = sampleRegion;
        LabelRegion = labelRegion;
        Score = score;
    }

    /// <summary>
    /// 原始画面的 1:1 裁剪。
    /// </summary>
    public Mat Crop { get; }

    /// <summary>
    /// 裁剪区域在整幅画面里的归一化位置，取值 0~1。
    /// </summary>
    public Rect2f SampleRegion { get; }

    /// <summary>
    /// 评分所用的铭牌在整幅画面里的归一化位置；没有可用的铭牌位置时为 null，这时改用画面中心评分。
    /// </summary>
    public Rect2f? LabelRegion { get; }

    /// <summary>
    /// 清晰度，0~100，越大越清晰。70 以上识别比较稳妥，55 以下多半识别不了。
    /// </summary>
    public double Score { get; }

    public void Dispose() => Crop.Dispose();
}

/// <summary>
/// 对焦辅助：在缩小的预览图上找铭牌，从原始画面里裁出 1:1 的局部，并给出清晰度。
/// 预览图被缩小过，看不出是否合焦，所以裁剪和评分都用原始画面。
/// 实例记着上一次找到的铭牌位置，每段预览新建一个。
/// </summary>
public sealed class FocusAssessor
{
    public const int CropWidth = 320;
    public const int CropHeight = 240;

    private const int ScoreSize = 256;
    private const double KeepLastLabelSeconds = 3;

    private const int HoldFrames = 5;

    private Rect2f? _lastLabelRegion;
    private Point2f? _lastSharpPoint;
    private Point2f? _pendingPoint;
    private int _pendingCount;
    private DateTime _lastLabelSeen = DateTime.MinValue;

    public FocusUpdate Measure(Mat frame, Mat preview)
    {
        var labelRegion = FindLabelRegion(preview);
        var centerX = frame.Width / 2.0;
        var centerY = frame.Height / 2.0;
        var side = frame.Height * 0.3;
        if (labelRegion is { } label)
        {
            var point = _lastSharpPoint
                ?? new Point2f(label.X + label.Width / 2, label.Y + label.Height / 2);
            centerX = point.X * frame.Width;
            centerY = point.Y * frame.Height;
            side = 0.6 * Math.Min(label.Width * frame.Width, label.Height * frame.Height);
        }

        var crop = Crop(frame, centerX, centerY, out var cropRect);
        try
        {
            var score = Score(frame, centerX, centerY, side);
            return new FocusUpdate(crop, ToNormalized(cropRect, frame), labelRegion, score);
        }
        catch
        {
            crop.Dispose();
            throw;
        }
    }

    // 在预览图上找铭牌，像素少、速度快。
    // 检测偶尔失败时（铭牌偏暗、贴着亮物体）沿用几秒内找到的位置，免得取样框来回跳。
    private Rect2f? FindLabelRegion(Mat preview)
    {
        if (PhotoQrReader.FindLargestLabel(preview) is { } box)
        {
            // 预览图是原始画面等比缩小的，位置直接用预览图的尺寸归一化。
            // 取样点落在铭牌里细节最多的位置（通常是二维码），而不是圆标正中或整幅画面正中。
            var region = new Rect2f(
                box.X / (float)preview.Width,
                box.Y / (float)preview.Height,
                box.Width / (float)preview.Width,
                box.Height / (float)preview.Height);
            _lastLabelRegion = region;
            _lastSharpPoint = HoldSharpPoint(SharpPoint(preview, box));
            _lastLabelSeen = DateTime.UtcNow;
            return region;
        }

        if (_lastLabelRegion is { } recent && (DateTime.UtcNow - _lastLabelSeen).TotalSeconds < KeepLastLabelSeconds)
        {
            return recent;
        }

        _lastLabelRegion = null;
        _lastSharpPoint = null;
        _pendingPoint = null;
        _pendingCount = 0;
        return null;
    }

    // 圆边、大字和二维码的对比度差不多，每帧的最高点会在这几处之间跳。
    // 新位置要连续出现几帧才挪过去，短跳变保持原地。
    private Point2f HoldSharpPoint(Point2f candidate)
    {
        if (_lastSharpPoint is not { } held)
        {
            return candidate;
        }

        if (Near(held, candidate))
        {
            _pendingPoint = null;
            _pendingCount = 0;
            return held;
        }

        if (_pendingPoint is { } pending && Near(pending, candidate))
        {
            _pendingCount++;
        }
        else
        {
            _pendingPoint = candidate;
            _pendingCount = 1;
        }

        if (_pendingCount < HoldFrames)
        {
            return held;
        }

        _pendingPoint = null;
        _pendingCount = 0;
        return candidate;
    }

    private static bool Near(Point2f left, Point2f right)
    {
        var dx = left.X - right.X;
        var dy = left.Y - right.Y;
        return dx * dx + dy * dy < 0.0004;
    }

    // 在铭牌内部找黑白变化最密的一点。二维码不在圆标正中，对准正中只能看到型号文字。
    // 黑塑料外圈的边缘对比很强，先往里收一圈，再让深色模块比白边更有权重。
    private static Point2f SharpPoint(Mat preview, Rect label)
    {
        var shrinkX = (int)Math.Round(label.Width * 0.22);
        var shrinkY = (int)Math.Round(label.Height * 0.22);
        var x = Math.Clamp(label.X + shrinkX, 0, Math.Max(0, preview.Width - 1));
        var y = Math.Clamp(label.Y + shrinkY, 0, Math.Max(0, preview.Height - 1));
        var width = Math.Clamp(label.Width - shrinkX * 2, 1, preview.Width - x);
        var height = Math.Clamp(label.Height - shrinkY * 2, 1, preview.Height - y);
        if (width < 8 || height < 8)
        {
            return new Point2f(
                (label.X + label.Width / 2f) / preview.Width,
                (label.Y + label.Height / 2f) / preview.Height);
        }

        using var view = new Mat(preview, new Rect(x, y, width, height));
        using var gray = new Mat();
        Cv2.CvtColor(view, gray, ColorConversionCodes.BGR2GRAY);
        using var blurred = new Mat();
        Cv2.GaussianBlur(gray, blurred, new Size(0, 0), 1.2);
        using var edges = new Mat();
        Cv2.Absdiff(gray, blurred, edges);
        using var dark = new Mat();
        Cv2.Subtract(Scalar.All(255), gray, dark);
        using var energy = new Mat();
        Cv2.Multiply(edges, dark, energy, 1.0 / 255.0);
        var box = Math.Clamp(Math.Min(width, height) / 4, 9, 81);
        if (box % 2 == 0)
        {
            box++;
        }

        using var pooled = new Mat();
        Cv2.Blur(energy, pooled, new Size(box, box));
        Cv2.MinMaxLoc(pooled, out _, out _, out _, out var peak);
        return new Point2f((x + peak.X) / (float)preview.Width, (y + peak.Y) / (float)preview.Height);
    }

    // 以给定点为中心裁固定大小的局部；靠近画面边缘时整体向内挪，不超出画面。
    private static Mat Crop(Mat frame, double centerX, double centerY, out Rect rect)
    {
        var width = Math.Min(CropWidth, frame.Width);
        var height = Math.Min(CropHeight, frame.Height);
        var x = Math.Clamp((int)Math.Round(centerX) - width / 2, 0, frame.Width - width);
        var y = Math.Clamp((int)Math.Round(centerY) - height / 2, 0, frame.Height - height);
        rect = new Rect(x, y, width, height);
        using var view = new Mat(frame, rect);
        return view.Clone();
    }

    // 取铭牌中部（没有铭牌位置时取画面中心）缩放到固定大小，用拉普拉斯方差衡量清晰度。
    // 先轻微平滑压掉图像噪声：不平滑的话，光线暗、增益高时分数反映的是噪点多少而不是清晰度。
    // 再按平均亮度归一化，这样曝光变化不影响分数。
    // 模糊和清晰之间能差近百倍，所以最后取对数换算到 0~100。
    // 刻度用能识别的样本标定过：样本清晰时约 97，模糊到开始识别失败时在 55~70 之间。
    private static double Score(Mat frame, double centerX, double centerY, double side)
    {
        var half = (int)Math.Round(side / 2);
        half = Math.Clamp(half, 8, Math.Min(frame.Width, frame.Height) / 2);
        var x = Math.Clamp((int)Math.Round(centerX) - half, 0, frame.Width - half * 2);
        var y = Math.Clamp((int)Math.Round(centerY) - half, 0, frame.Height - half * 2);
        using var view = new Mat(frame, new Rect(x, y, half * 2, half * 2));
        using var gray = new Mat();
        Cv2.CvtColor(view, gray, ColorConversionCodes.BGR2GRAY);
        using var small = new Mat();
        Cv2.Resize(gray, small, new Size(ScoreSize, ScoreSize), 0, 0, InterpolationFlags.Area);
        Cv2.GaussianBlur(small, small, new Size(0, 0), 1.0);
        using var laplacian = new Mat();
        Cv2.Laplacian(small, laplacian, MatType.CV_64F);
        Cv2.MeanStdDev(laplacian, out _, out var deviation);
        Cv2.MeanStdDev(small, out var brightness, out _);
        var sharpness = deviation.Val0 * deviation.Val0 / Math.Max(1.0, brightness.Val0 * brightness.Val0);
        return Math.Clamp((Math.Log10(Math.Max(sharpness, 1e-6)) + 4.0) / 1.9 * 100.0, 0.0, 100.0);
    }

    private static Rect2f ToNormalized(Rect rect, Mat frame)
    {
        return new Rect2f(
            rect.X / (float)frame.Width,
            rect.Y / (float)frame.Height,
            rect.Width / (float)frame.Width,
            rect.Height / (float)frame.Height);
    }
}
