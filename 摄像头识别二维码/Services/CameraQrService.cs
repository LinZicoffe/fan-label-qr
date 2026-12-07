using System.IO;
using System.Runtime.InteropServices;
using OpenCvSharp;
using MvCameraControl;

namespace 摄像头识别二维码.Services;

public sealed class CameraOption
{
    public CameraOption(string serialNumber, string name)
    {
        SerialNumber = serialNumber;
        Name = name;
    }

    public string SerialNumber { get; }

    public string Name { get; }
}

public sealed class ScanUpdate
{
    public ScanUpdate(Mat preview, FocusUpdate? focus = null, int focusRegionVersion = 0)
    {
        Preview = preview;
        Focus = focus;
        FocusRegionVersion = focusRegionVersion;
    }

    /// <summary>
    /// 调用方获得所有权，用完后必须释放。
    /// </summary>
    public Mat Preview { get; }

    /// <summary>
    /// 对焦辅助的结果，关闭对焦辅助时为 null。调用方获得所有权，用完后必须释放。
    /// </summary>
    public FocusUpdate? Focus { get; }

    /// <summary>
    /// 生成本帧对焦结果时对应的手动区域版本号，用于界面跳过切换前的旧结果。
    /// </summary>
    public int FocusRegionVersion { get; }
}

public sealed class CameraQrService
{
    private const int PreviewWidth = 1600;

    private static readonly object SdkLock = new();
    private static bool _sdkReady;

    private readonly object _frameLock = new();
    private readonly object _focusRegionLock = new();
    private Mat? _latestFrame;
    private Mat? _grabBuffer;
    private Rect2f? _manualFocusRegion;
    private int _focusRegionVersion;
    private volatile bool _focusAssist;
    private volatile bool _lockExposure;

    /// <summary>
    /// 是否让每帧预览附带对焦辅助的结果。界面线程写，取流线程读。
    /// </summary>
    public bool FocusAssistEnabled
    {
        get => _focusAssist;
        set => _focusAssist = value;
    }

    /// <summary>
    /// 是否锁定曝光：锁定时相机自动测光一次，之后曝光和增益保持不变。界面线程写，取流线程读。
    /// </summary>
    public bool LockExposure
    {
        get => _lockExposure;
        set => _lockExposure = value;
    }

    /// <summary>
    /// 设置或清除手动指定的对焦辅助区域（归一化坐标 0~1）。
    /// 返回递增后的版本号，供界面跳过切换前已排队的旧对焦结果。界面线程写，取流线程读。
    /// </summary>
    public int SetManualFocusRegion(Rect2f? region)
    {
        lock (_focusRegionLock)
        {
            _manualFocusRegion = region;
            return ++_focusRegionVersion;
        }
    }

    public static IReadOnlyList<CameraOption> ProbeCameras()
    {
        EnsureSdk();
        DeviceEnumerator.SetGigEDeviceEnumTimeout(3000);
        var result = DeviceEnumerator.EnumDevices(DeviceTLayerType.MvGigEDevice, out var devices);
        if (result != MvError.MV_OK)
        {
            throw new InvalidOperationException($"枚举海康相机失败，错误码 0x{result:X8}。");
        }

        var options = new List<CameraOption>();
        foreach (var device in devices)
        {
            var ip = device is IGigEDeviceInfo gige ? FormatIp(gige.CurrentIp) : string.Empty;
            var name = string.IsNullOrWhiteSpace(ip)
                ? $"{device.ModelName} ({device.SerialNumber})"
                : $"{device.ModelName}  {ip}";
            options.Add(new CameraOption(device.SerialNumber, name));
        }

        return options;
    }

    public Mat? CopyLatestFrame()
    {
        lock (_frameLock)
        {
            if (_latestFrame is null || _latestFrame.Empty())
            {
                return null;
            }

            return _latestFrame.Clone();
        }
    }

    public async Task RunAsync(
        string serialNumber,
        CancellationToken cancellationToken,
        Func<bool> tryAcquirePublish,
        Action releasePublish,
        Action<ScanUpdate> publish)
    {
        EnsureSdk();
        using var device = OpenDevice(serialNumber);
        var grabber = device.StreamGrabber;
        grabber.SetImageNodeNum(3);
        var started = grabber.StartGrabbing(StreamGrabStrategy.LatestImageOnly);
        if (started != MvError.MV_OK)
        {
            throw new InvalidOperationException($"海康相机开始取流失败，错误码 0x{started:X8}。");
        }

        var emptyReads = 0;
        var lastPreview = DateTime.MinValue;
        var assessor = new FocusAssessor();
        var locked = _lockExposure;
        ApplyExposure(device, locked);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (_lockExposure != locked)
                {
                    locked = _lockExposure;
                    ApplyExposure(device, locked);
                }

                var grabbed = grabber.GetImageBuffer(1000, out var frame);
                if (grabbed != MvError.MV_OK || frame?.Image is null)
                {
                    emptyReads++;
                    if (emptyReads >= 8)
                    {
                        throw new InvalidOperationException("海康相机已断开，或连续取图超时。请检查网线和网卡 IP。");
                    }

                    continue;
                }

                emptyReads = 0;
                Mat color;
                try
                {
                    color = PrepareGrabBuffer((int)frame.Image.Width, (int)frame.Image.Height);
                    WriteBgr(frame.Image, color);
                }
                finally
                {
                    grabber.FreeImageBuffer(frame);
                }

                lock (_frameLock)
                {
                    if (_latestFrame is null
                        || _latestFrame.Width != color.Width
                        || _latestFrame.Height != color.Height
                        || _latestFrame.Type() != color.Type())
                    {
                        _latestFrame?.Dispose();
                        _latestFrame = color.Clone();
                    }
                    else
                    {
                        color.CopyTo(_latestFrame);
                    }
                }

                var now = DateTime.UtcNow;
                if ((now - lastPreview).TotalMilliseconds < 100 || !tryAcquirePublish())
                {
                    await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                lastPreview = now;
                Mat? display = null;
                FocusUpdate? focus = null;
                try
                {
                    display = CreatePreview(color);
                    Rect2f? manualRegion;
                    int focusRegionVersion;
                    lock (_focusRegionLock)
                    {
                        manualRegion = _manualFocusRegion;
                        focusRegionVersion = _focusRegionVersion;
                    }

                    if (_focusAssist)
                    {
                        focus = assessor.Measure(color, display, manualRegion);
                    }

                    // 两块 Mat 从这里起归接收方所有。
                    publish(new ScanUpdate(display, focus, focusRegionVersion));
                    display = null;
                    focus = null;
                }
                catch
                {
                    display?.Dispose();
                    focus?.Dispose();
                    releasePublish();
                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            grabber.StopGrabbing();
            device.Close();
            _grabBuffer?.Dispose();
            _grabBuffer = null;
            lock (_frameLock)
            {
                _latestFrame?.Dispose();
                _latestFrame = null;
            }
        }
    }

    private static IDevice OpenDevice(string serialNumber)
    {
        DeviceEnumerator.SetGigEDeviceEnumTimeout(3000);
        var result = DeviceEnumerator.EnumDevices(DeviceTLayerType.MvGigEDevice, out var devices);
        if (result != MvError.MV_OK)
        {
            throw new InvalidOperationException($"枚举海康相机失败，错误码 0x{result:X8}。");
        }

        var info = devices.FirstOrDefault(device => device.SerialNumber == serialNumber)
            ?? throw new InvalidOperationException("没有找到所选海康相机。请确认网线已连接，并用刷新重新搜索。");

        var deviceHandle = DeviceFactory.CreateDevice(info);
        var opened = deviceHandle.Open();
        if (opened != MvError.MV_OK)
        {
            deviceHandle.Close();
            throw new InvalidOperationException($"打开海康相机失败，错误码 0x{opened:X8}。请确认没有被 MVS 客户端占用。");
        }

        TrySet(deviceHandle, "TriggerMode", "Off");
        TrySet(deviceHandle, "PixelFormat", "Mono8");
        if (deviceHandle is IGigEDevice gige
            && gige.GetOptimalPacketSize(out var packetSize) == MvError.MV_OK
            && packetSize > 0)
        {
            deviceHandle.Parameters.SetIntValue("GevSCPSPacketSize", packetSize);
        }

        return deviceHandle;
    }

    private static void TrySet(IDevice device, string key, string value)
    {
        try
        {
            device.Parameters.SetEnumValueByString(key, value);
        }
        catch (MvException)
        {
        }
    }

    // 连续自动曝光会随画面里亮背景的多少起伏；锁定时让相机自动测光一次，然后保持这组曝光和增益。
    private static void ApplyExposure(IDevice device, bool locked)
    {
        var mode = locked ? "Once" : "Continuous";
        TrySet(device, "ExposureAuto", mode);
        TrySet(device, "GainAuto", mode);
    }

    // 取流缓冲整段预览只分配一次。每帧 new 一张 5120×3840 的图会把内存回收打满，预览就一卡一卡的。
    private Mat PrepareGrabBuffer(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException("海康相机返回了空图像。");
        }

        if (_grabBuffer is null
            || _grabBuffer.Width != width
            || _grabBuffer.Height != height
            || _grabBuffer.Type() != MatType.CV_8UC3)
        {
            _grabBuffer?.Dispose();
            _grabBuffer = new Mat(height, width, MatType.CV_8UC3);
        }

        return _grabBuffer;
    }

    private static void WriteBgr(IImage image, Mat destination)
    {
        var width = (int)image.Width;
        var height = (int)image.Height;
        if (image.PixelType == MvGvspPixelType.PixelType_Gvsp_Mono8)
        {
            using var gray = Mat.FromPixelData(height, width, MatType.CV_8UC1, image.PixelDataPtr, width);
            Cv2.CvtColor(gray, destination, ColorConversionCodes.GRAY2BGR);
            return;
        }

        if (image.PixelType == MvGvspPixelType.PixelType_Gvsp_BGR8_Packed)
        {
            using var source = Mat.FromPixelData(height, width, MatType.CV_8UC3, image.PixelDataPtr, (long)width * 3);
            source.CopyTo(destination);
            return;
        }

        throw new InvalidOperationException($"暂不支持的像素格式：{image.PixelType}。");
    }

    private static Mat CreatePreview(Mat color)
    {
        if (color.Width <= PreviewWidth)
        {
            return color.Clone();
        }

        var height = Math.Max(1, (int)Math.Round(color.Height * (PreviewWidth / (double)color.Width)));
        var preview = new Mat();
        Cv2.Resize(color, preview, new Size(PreviewWidth, height), 0, 0, InterpolationFlags.Area);
        return preview;
    }

    private static string FormatIp(uint ip)
    {
        return string.Join(
            ".",
            (ip >> 24) & 0xFF,
            (ip >> 16) & 0xFF,
            (ip >> 8) & 0xFF,
            ip & 0xFF);
    }

    private static readonly string[] RuntimeDirectories =
    [
        @"C:\Program Files (x86)\Common Files\MVS\Runtime\Win64_x64",
        @"D:\海康相机\MVS\Development\Libraries\win64",
    ];

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);

    private static void EnsureSdk()
    {
        lock (SdkLock)
        {
            if (_sdkReady)
            {
                return;
            }

            var runtime = RuntimeDirectories.FirstOrDefault(Directory.Exists);
            if (runtime is null)
            {
                throw new InvalidOperationException("未找到海康 MVS 运行库。请确认已安装到 D:\\海康相机\\MVS。");
            }

            SetDllDirectory(runtime);
            var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            if (!path.Contains(runtime, StringComparison.OrdinalIgnoreCase))
            {
                Environment.SetEnvironmentVariable("PATH", runtime + Path.PathSeparator + path);
            }

            int result;
            try
            {
                result = SDKSystem.Initialize();
            }
            catch (DllNotFoundException)
            {
                throw new InvalidOperationException($"未找到海康运行库 MvCameraControl.dll。已查找 {runtime}。");
            }

            if (result != MvError.MV_OK)
            {
                throw new InvalidOperationException($"初始化海康 SDK 失败，错误码 0x{result:X8}。");
            }

            _sdkReady = true;
        }
    }
}
