using System.IO;
using OpenCvSharp;

namespace 摄像头识别二维码.Services;

/// <summary>
/// 把拍照得到的画面存成图片文件。
/// </summary>
public static class PhotoSaver
{
    /// <summary>
    /// 按 path 的扩展名保存，返回图片的宽和高。
    /// 相机输出的是 Mono8，这里存回 8 位灰度，和 MVS 客户端保存的原图一致。
    /// 不用 Cv2.ImWrite 直接写路径：它依赖系统语言设置，中文路径不是在每台电脑上都能写出来。
    /// 先编码到内存再用 .NET 写文件，不受影响。
    /// </summary>
    public static (int Width, int Height) Save(Mat photo, string path)
    {
        using var gray = new Mat();
        Cv2.CvtColor(photo, gray, ColorConversionCodes.BGR2GRAY);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension.Length == 0)
        {
            extension = ".png";
        }

        if (!Cv2.ImEncode(extension, gray, out var bytes, Array.Empty<int>()))
        {
            throw new InvalidOperationException($"不支持保存为 {extension} 格式，请换 PNG、BMP、TIFF 或 JPG。");
        }

        File.WriteAllBytes(path, bytes);
        return (gray.Width, gray.Height);
    }
}
