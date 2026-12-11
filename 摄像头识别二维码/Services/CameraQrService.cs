using System.IO;
using System.Runtime.InteropServices;
using OpenCvSharp;
using MvCameraControl;

namespace 摄像头识别二维码.Services;

public sealed class CameraOption
{
    public CameraOption(string serialNumber, string name, bool isAccessible = true)
    {
        SerialNumber = serialNumber;
        Name = name;
        IsAccessible = isAccessible;
    }

    public string SerialNumber { get; }

    public string Name { get; }

    /// <summary>
    /// 枚举时是否可独占打开；为 false 通常表示已被 MVS 客户端或其他程序占用。
    /// </summary>
    public bool IsAccessible { get; }
}

/// <summary>
/// 相机连接过程中的状态通知（如断线重连中、已恢复），不依赖 WPF 控件类型。
/// </summary>
public sealed record CameraNotice(string Title, string Message, bool IsWarning = false);

/// <summary>
/// 相机单个浮点节点的实时读数与合法范围。
/// </summary>
public readonly record struct FloatParameterInfo(float Value, float Min, float Max, bool Available);

/// <summary>
/// 从相机读回的一组实时画质参数，用于界面显示与手动接管。
/// </summary>
public sealed class CameraParameterSnapshot
{
    public CameraParameterSnapshot(
        ExposureControlMode exposureMode,
        FloatParameterInfo exposureTime,
        FloatParameterInfo gain,
        bool gammaEnabled,
        FloatParameterInfo gamma,
        int controlVersion)
    {
        ExposureMode = exposureMode;
        ExposureTime = exposureTime;
        Gain = gain;
        GammaEnabled = gammaEnabled;
        Gamma = gamma;
        ControlVersion = controlVersion;
    }

    public ExposureControlMode ExposureMode { get; }

    public FloatParameterInfo ExposureTime { get; }

    public FloatParameterInfo Gain { get; }

    public bool GammaEnabled { get; }

    public FloatParameterInfo Gamma { get; }

    /// <summary>
    /// 生成本快照时已应用的控制版本号，界面可用它跳过滑块拖动期间的旧读数。
    /// </summary>
    public int ControlVersion { get; }
}

public sealed class ScanUpdate
{
    public ScanUpdate(
        Mat preview,
        FocusUpdate? focus = null,
        int focusRegionVersion = 0,
        CameraParameterSnapshot? parameters = null)
    {
        Preview = preview;
        Focus = focus;
        FocusRegionVersion = focusRegionVersion;
        Parameters = parameters;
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

    /// <summary>
    /// 相机当前的曝光、增益与 Gamma 实时参数。
    /// </summary>
    public CameraParameterSnapshot? Parameters { get; }
}

public sealed class CameraQrService
{
    private const int PreviewWidth = 1600;
    private const uint FastGigEEnumTimeoutMs = 250;
    private const uint FallbackGigEEnumTimeoutMs = 1000;
    private const int DisconnectTimeoutLimit = 5;
    private const int MaxReconnectAttempts = 5;
    private const int ReconnectDelayMs = 2000;
    private const int ParameterRefreshIntervalMs = 500;
    private const string RuntimeEnvName = "MVCAM_COMMON_RUNENV";

    private static readonly object SdkLock = new();
    private static bool _sdkReady;

    private readonly object _frameLock = new();
    private readonly object _focusRegionLock = new();
    private readonly object _controlLock = new();
    private Mat? _latestFrame;
    private Mat? _grabBuffer;
    private Rect2f? _manualFocusRegion;
    private int _focusRegionVersion;
    private CameraControlState _controlState = new(
        ExposureControlMode.Auto,
        null,
        null,
        false,
        CameraSettings.DefaultGamma,
        0);
    private int _controlVersion;
    private volatile bool _focusAssist;

    private sealed record CameraControlState(
        ExposureControlMode ExposureMode,
        float? ExposureTimeUs,
        float? GainDb,
        bool GammaEnabled,
        float Gamma,
        int RemeterGeneration);

    /// <summary>
    /// 是否让每帧预览附带对焦辅助的结果。界面线程写，取流线程读。
    /// </summary>
    public bool FocusAssistEnabled
    {
        get => _focusAssist;
        set => _focusAssist = value;
    }

    /// <summary>
    /// 更新期望的相机曝光、增益与 Gamma 控制参数，返回递增后的版本号。
    /// 界面线程写，取流线程在下一帧应用到相机（未在预览时在开始预览时生效）。
    /// </summary>
    public int UpdateCameraControl(
        ExposureControlMode exposureMode,
        float? exposureTimeUs,
        float? gainDb,
        bool gammaEnabled,
        float gamma,
        bool triggerRemeter = false)
    {
        lock (_controlLock)
        {
            var remeter = _controlState.RemeterGeneration;
            if (exposureMode == ExposureControlMode.Locked
                && (triggerRemeter || _controlState.ExposureMode != ExposureControlMode.Locked))
            {
                remeter++;
            }

            _controlState = new CameraControlState(
                exposureMode,
                exposureTimeUs,
                gainDb,
                gammaEnabled,
                Math.Clamp(gamma, CameraSettings.MinGamma, CameraSettings.MaxGamma),
                remeter);
            return ++_controlVersion;
        }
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
        var devices = EnumGigEDevices();

        var options = new List<CameraOption>();
        foreach (var device in devices)
        {
            var accessible = DeviceEnumerator.IsDeviceAccessible(device, DeviceAccessMode.AccessExclusive);
            var ip = device is IGigEDeviceInfo gige ? FormatIp(gige.CurrentIp) : string.Empty;
            var baseName = string.IsNullOrWhiteSpace(ip)
                ? $"{device.ModelName} ({device.SerialNumber})"
                : $"{device.ModelName}  {ip}";
            var name = accessible ? baseName : $"{baseName}（已被占用）";
            options.Add(new CameraOption(device.SerialNumber, name, accessible));
        }

        return options;
    }

    // SetGigEDeviceEnumTimeout 是按每张网卡分别等待的；在装有虚拟机/VPN 虚拟网卡的电脑上，
    // 直接设 3000ms 会被乘以网卡数量导致卡住二十多秒。先用短超时快速扫描，没找到再延长超时补扫一次。
    private static List<IDeviceInfo> EnumGigEDevices()
    {
        var devices = EnumGigEDevicesOnce(FastGigEEnumTimeoutMs);
        if (devices.Count == 0)
        {
            devices = EnumGigEDevicesOnce(FallbackGigEEnumTimeoutMs);
        }

        return devices;
    }

    private static List<IDeviceInfo> EnumGigEDevicesOnce(uint timeoutMs)
    {
        DeviceEnumerator.SetGigEDeviceEnumTimeout(timeoutMs);
        var result = DeviceEnumerator.EnumDevices(DeviceTLayerType.MvGigEDevice, out var devices);
        if (result != MvError.MV_OK)
        {
            throw new InvalidOperationException($"枚举海康相机失败，错误码 0x{result:X8}。");
        }

        return devices;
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
        Action<ScanUpdate> publish,
        Action<CameraNotice>? onNotice = null)
    {
        EnsureSdk();
        var reconnecting = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                IDevice device;
                if (!reconnecting)
                {
                    device = OpenDevice(serialNumber);
                }
                else
                {
                    device = await ReconnectDeviceAsync(serialNumber, cancellationToken, onNotice)
                        .ConfigureAwait(false);
                    onNotice?.Invoke(new CameraNotice(
                        "相机已重连",
                        "海康相机已重新连接，已恢复预览并重新应用当前参数。",
                        IsWarning: false));
                }

                var disconnected = await StreamSessionAsync(
                    device,
                    cancellationToken,
                    tryAcquirePublish,
                    releasePublish,
                    publish).ConfigureAwait(false);

                if (!disconnected || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                reconnecting = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _grabBuffer?.Dispose();
            _grabBuffer = null;
            lock (_frameLock)
            {
                _latestFrame?.Dispose();
                _latestFrame = null;
            }
        }
    }

    private async Task<IDevice> ReconnectDeviceAsync(
        string serialNumber,
        CancellationToken cancellationToken,
        Action<CameraNotice>? onNotice)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= MaxReconnectAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onNotice?.Invoke(new CameraNotice(
                "相机已断开",
                $"检测到海康相机断线，正在尝试第 {attempt}/{MaxReconnectAttempts} 次重连……",
                IsWarning: true));

            await Task.Delay(ReconnectDelayMs, cancellationToken).ConfigureAwait(false);
            try
            {
                return OpenDevice(serialNumber);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        var detail = lastError is null ? string.Empty : $"最后一次错误：{lastError.Message}";
        throw new InvalidOperationException(
            $"海康相机已断开，自动重连 {MaxReconnectAttempts} 次均失败。请检查网线、供电和网卡 IP 后重新开始预览。{detail}");
    }

    private async Task<bool> StreamSessionAsync(
        IDevice device,
        CancellationToken cancellationToken,
        Func<bool> tryAcquirePublish,
        Action releasePublish,
        Action<ScanUpdate> publish)
    {
        var disconnected = false;
        void OnDeviceException(object? sender, DeviceExceptionArgs args)
        {
            if (args.MsgType == DeviceExceptionType.DisConnect)
            {
                Volatile.Write(ref disconnected, true);
            }
        }

        using (device)
        {
            var grabber = device.StreamGrabber;
            device.DeviceExceptionEvent += OnDeviceException;
            var started = false;
            try
            {
                grabber.SetImageNodeNum(3);
                var startResult = grabber.StartGrabbing(StreamGrabStrategy.LatestImageOnly);
                if (startResult != MvError.MV_OK)
                {
                    throw new InvalidOperationException($"海康相机开始取流失败，错误码 0x{startResult:X8}。");
                }

                started = true;
                var emptyReads = 0;
                var lastPreview = DateTime.MinValue;
                var lastParamRead = DateTime.MinValue;
                var assessor = new FocusAssessor();
                var appliedVersion = -1;
                CameraControlState? lastApplied = null;
                CameraParameterSnapshot? latestParameters = null;

                while (!cancellationToken.IsCancellationRequested)
                {
                    if (Volatile.Read(ref disconnected))
                    {
                        return true;
                    }

                    CameraControlState desiredControl;
                    int desiredVersion;
                    lock (_controlLock)
                    {
                        desiredControl = _controlState;
                        desiredVersion = _controlVersion;
                    }

                    if (desiredVersion != appliedVersion)
                    {
                        ApplyCameraControl(device, desiredControl, lastApplied);
                        lastApplied = desiredControl;
                        appliedVersion = desiredVersion;
                        latestParameters = ReadParameterSnapshot(device, desiredControl.ExposureMode, appliedVersion);
                        lastParamRead = DateTime.UtcNow;
                    }
                    else if ((DateTime.UtcNow - lastParamRead).TotalMilliseconds >= ParameterRefreshIntervalMs
                        && lastApplied is not null)
                    {
                        latestParameters = ReadParameterSnapshot(device, lastApplied.ExposureMode, appliedVersion);
                        lastParamRead = DateTime.UtcNow;
                    }

                    var grabbed = grabber.GetImageBuffer(1000, out var frame);
                    if (Volatile.Read(ref disconnected))
                    {
                        if (grabbed == MvError.MV_OK && frame is not null)
                        {
                            grabber.FreeImageBuffer(frame);
                        }

                        return true;
                    }

                    if (grabbed != MvError.MV_OK || frame?.Image is null)
                    {
                        emptyReads++;
                        if (emptyReads >= DisconnectTimeoutLimit)
                        {
                            return true;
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
                        publish(new ScanUpdate(display, focus, focusRegionVersion, latestParameters));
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

                return false;
            }
            finally
            {
                device.DeviceExceptionEvent -= OnDeviceException;
                if (started)
                {
                    try
                    {
                        grabber.StopGrabbing();
                    }
                    catch (MvException)
                    {
                    }
                }

                try
                {
                    device.Close();
                }
                catch (MvException)
                {
                }
            }
        }
    }

    private static IDevice OpenDevice(string serialNumber)
    {
        var devices = EnumGigEDevices();

        var info = devices.FirstOrDefault(device => device.SerialNumber == serialNumber)
            ?? throw new InvalidOperationException("没有找到所选海康相机。请确认网线已连接，并用刷新重新搜索。");

        var deviceHandle = DeviceFactory.CreateDevice(info);
        var opened = deviceHandle.Open();
        if (opened != MvError.MV_OK)
        {
            deviceHandle.Close();
            deviceHandle.Dispose();
            throw new InvalidOperationException($"打开海康相机失败，错误码 0x{opened:X8}。请确认没有被 MVS 客户端占用。");
        }

        TrySet(deviceHandle, "TriggerMode", "Off");
        TrySet(deviceHandle, "PixelFormat", "Mono8");
        ResetFullRoi(deviceHandle);
        if (deviceHandle is IGigEDevice gige
            && gige.GetOptimalPacketSize(out var packetSize) == MvError.MV_OK
            && packetSize > 0)
        {
            deviceHandle.Parameters.SetIntValue("GevSCPSPacketSize", packetSize);
        }

        return deviceHandle;
    }

    // 防止相机之前在 MVS 客户端里被设置过局部裁剪（ROI），开始取流前先恢复全分辨率。
    // GenICam 规范要求先将 OffsetX/OffsetY 归零，才能把 Width/Height 恢复到最大值。
    private static void ResetFullRoi(IDevice device)
    {
        TrySetIntToMin(device, "OffsetX");
        TrySetIntToMin(device, "OffsetY");
        TrySetIntToMax(device, "Width");
        TrySetIntToMax(device, "Height");
    }

    private static void TrySetIntToMin(IDevice device, string key)
    {
        try
        {
            if (device.Parameters.GetIntValue(key, out var value) == MvError.MV_OK && value.CurValue != value.Min)
            {
                device.Parameters.SetIntValue(key, value.Min);
            }
        }
        catch (MvException)
        {
        }
    }

    private static void TrySetIntToMax(IDevice device, string key)
    {
        try
        {
            if (device.Parameters.GetIntValue(key, out var value) == MvError.MV_OK)
            {
                var target = AlignIntValue(value.Max, value.Min, value.Max, value.Inc);
                if (value.CurValue != target)
                {
                    device.Parameters.SetIntValue(key, target);
                }
            }
        }
        catch (MvException)
        {
        }
    }

    /// <summary>
    /// 将整数参数值钳位到 [min, max] 并按步长 inc 向下对齐，满足 GenICam 节点步进要求。
    /// </summary>
    public static long AlignIntValue(long target, long min, long max, long inc)
    {
        if (max < min)
        {
            return min;
        }

        var clamped = Math.Clamp(target, min, max);
        if (inc <= 1)
        {
            return clamped;
        }

        return min + ((clamped - min) / inc) * inc;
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

    private static void TrySetBool(IDevice device, string key, bool value)
    {
        try
        {
            device.Parameters.SetBoolValue(key, value);
        }
        catch (MvException)
        {
        }
    }

    private static void TrySetFloatClamped(IDevice device, string key, float value)
    {
        if (!float.IsFinite(value))
        {
            return;
        }

        try
        {
            var clamped = value;
            if (device.Parameters.GetFloatValue(key, out var info) == MvError.MV_OK)
            {
                clamped = Math.Clamp(value, info.Min, info.Max);
            }

            device.Parameters.SetFloatValue(key, clamped);
        }
        catch (MvException)
        {
        }
    }

    private static FloatParameterInfo TryReadFloat(IDevice device, string key)
    {
        try
        {
            if (device.Parameters.GetFloatValue(key, out var info) == MvError.MV_OK)
            {
                return new FloatParameterInfo(info.CurValue, info.Min, info.Max, Available: true);
            }
        }
        catch (MvException)
        {
        }

        return new FloatParameterInfo(0, 0, 0, Available: false);
    }

    private static bool TryReadBool(IDevice device, string key)
    {
        try
        {
            if (device.Parameters.GetBoolValue(key, out var value) == MvError.MV_OK)
            {
                return value;
            }
        }
        catch (MvException)
        {
        }

        return false;
    }

    // 统一应用曝光模式、手动曝光/增益和 Gamma：
    // 1. 仅在刚切入「锁定」或用户主动点「重新测光」时才触发 Once，避免调 Gamma 时意外重新测光；
    // 2. 手动模式先关闭自动曝光/自动增益，再把目标值钳位到相机合法范围内写入；
    // 3. 开启 Gamma 时优先尝试切到 User 模式，再写入目标 Gamma 曲线值。
    private static void ApplyCameraControl(
        IDevice device,
        CameraControlState desired,
        CameraControlState? previous)
    {
        var modeChanged = previous is null || previous.ExposureMode != desired.ExposureMode;
        switch (desired.ExposureMode)
        {
            case ExposureControlMode.Auto:
                if (modeChanged)
                {
                    TrySet(device, "ExposureAuto", "Continuous");
                    TrySet(device, "GainAuto", "Continuous");
                }

                break;

            case ExposureControlMode.Locked:
                if (modeChanged || previous!.RemeterGeneration != desired.RemeterGeneration)
                {
                    TrySet(device, "ExposureAuto", "Once");
                    TrySet(device, "GainAuto", "Once");
                }

                break;

            case ExposureControlMode.Manual:
                if (modeChanged)
                {
                    TrySet(device, "ExposureAuto", "Off");
                    TrySet(device, "GainAuto", "Off");
                }

                if (desired.ExposureTimeUs is { } exposureUs
                    && (modeChanged || previous?.ExposureTimeUs != exposureUs))
                {
                    TrySetFloatClamped(device, "ExposureTime", exposureUs);
                }

                if (desired.GainDb is { } gainDb
                    && (modeChanged || previous?.GainDb != gainDb))
                {
                    TrySetFloatClamped(device, "Gain", gainDb);
                }

                break;
        }

        var gammaToggleChanged = previous is null || previous.GammaEnabled != desired.GammaEnabled;
        var gammaValueChanged = previous is null || Math.Abs(previous.Gamma - desired.Gamma) > 0.001f;
        if (gammaToggleChanged)
        {
            TrySetBool(device, "GammaEnable", desired.GammaEnabled);
        }

        if (desired.GammaEnabled && (gammaToggleChanged || gammaValueChanged))
        {
            TrySet(device, "GammaSelector", "User");
            TrySetFloatClamped(device, "Gamma", desired.Gamma);
        }
    }

    private static CameraParameterSnapshot ReadParameterSnapshot(
        IDevice device,
        ExposureControlMode mode,
        int controlVersion)
    {
        var exposure = TryReadFloat(device, "ExposureTime");
        var gain = TryReadFloat(device, "Gain");
        var gammaEnabled = TryReadBool(device, "GammaEnable");
        var gamma = TryReadFloat(device, "Gamma");
        return new CameraParameterSnapshot(mode, exposure, gain, gammaEnabled, gamma, controlVersion);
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

    private static readonly string[] FallbackRuntimeDirectories =
    [
        @"C:\Program Files (x86)\Common Files\MVS\Runtime\Win64_x64",
        @"D:\海康相机\MVS\Development\Libraries\win64",
    ];

    /// <summary>
    /// 按优先级生成海康 MVS 原生运行库的候选目录：优先使用安装 MVS 时自动设置的
    /// MVCAM_COMMON_RUNENV 环境变量，再回退到常见默认路径。
    /// </summary>
    public static IReadOnlyList<string> BuildRuntimeSearchPaths(string? envRunEnv)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            var trimmed = candidate.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (trimmed.Length > 0 && seen.Add(trimmed))
            {
                candidates.Add(trimmed);
            }
        }

        if (!string.IsNullOrWhiteSpace(envRunEnv))
        {
            var baseDir = envRunEnv.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Add(Path.Combine(baseDir, "Win64_x64"));
            Add(baseDir);
        }

        foreach (var fallback in FallbackRuntimeDirectories)
        {
            Add(fallback);
        }

        return candidates;
    }

    /// <summary>
    /// 从候选目录中选出第一个存在且可用（默认要求存在目录，若提供校验器则按校验器判定）的运行库路径。
    /// </summary>
    public static string? ResolveRuntimeDirectory(string? envRunEnv, Func<string, bool> directoryExists)
    {
        foreach (var path in BuildRuntimeSearchPaths(envRunEnv))
        {
            if (directoryExists(path))
            {
                return path;
            }
        }

        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);

    /// <summary>
    /// 释放海康 SDK 全局资源；仅在应用程序退出时调用一次。
    /// </summary>
    public static void ShutdownSdk()
    {
        lock (SdkLock)
        {
            if (!_sdkReady)
            {
                return;
            }

            try
            {
                SDKSystem.Finalize();
            }
            catch
            {
            }
            finally
            {
                _sdkReady = false;
            }
        }
    }

    private static void EnsureSdk()
    {
        lock (SdkLock)
        {
            if (_sdkReady)
            {
                return;
            }

            var envRunEnv = Environment.GetEnvironmentVariable(RuntimeEnvName);
            var runtime = ResolveRuntimeDirectory(
                envRunEnv,
                dir => Directory.Exists(dir) && File.Exists(Path.Combine(dir, "MvCameraControl.dll")));
            runtime ??= ResolveRuntimeDirectory(envRunEnv, Directory.Exists);
            if (runtime is null)
            {
                throw new InvalidOperationException(
                    $"未找到海康 MVS 运行库。请确认已安装海康 MVS 客户端，或检查系统环境变量 {RuntimeEnvName}。");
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
