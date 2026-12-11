using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace 摄像头识别二维码.Services;

/// <summary>
/// 相机曝光与增益控制模式。
/// </summary>
public enum ExposureControlMode
{
    /// <summary>
    /// 连续自动调节曝光和增益。
    /// </summary>
    Auto = 0,

    /// <summary>
    /// 自动测光一次后锁定当前曝光和增益。
    /// </summary>
    Locked = 1,

    /// <summary>
    /// 手动指定曝光时间与增益。
    /// </summary>
    Manual = 2,
}

/// <summary>
/// 需要跨启动持久化的相机与界面参数。
/// </summary>
public sealed class CameraSettings
{
    public const float DefaultGamma = 1.0f;
    public const float MinGamma = 0.1f;
    public const float MaxGamma = 4.0f;

    public ExposureControlMode ExposureMode { get; set; } = ExposureControlMode.Auto;

    /// <summary>
    /// 手动曝光时间（微秒）；为 null 表示尚未指定，首次切手动时沿用相机当前实测值。
    /// </summary>
    public float? ExposureTimeUs { get; set; }

    /// <summary>
    /// 手动增益（dB）；为 null 表示尚未指定，首次切手动时沿用相机当前实测值。
    /// </summary>
    public float? GainDb { get; set; }

    public bool GammaEnabled { get; set; }

    public float Gamma { get; set; } = DefaultGamma;

    public bool FocusAssistEnabled { get; set; } = true;

    public CameraSettings Clone() => new()
    {
        ExposureMode = ExposureMode,
        ExposureTimeUs = ExposureTimeUs,
        GainDb = GainDb,
        GammaEnabled = GammaEnabled,
        Gamma = Gamma,
        FocusAssistEnabled = FocusAssistEnabled,
    };
}

/// <summary>
/// 将相机常用参数以 JSON 保存到本机应用数据目录，避免重启软件后重复调参。
/// </summary>
public static class CameraSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "摄像头识别二维码",
        "camera-settings.json");

    public static CameraSettings Load(string? filePath = null)
    {
        var path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath;
        if (!File.Exists(path))
        {
            return new CameraSettings();
        }

        try
        {
            var json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<CameraSettings>(json, JsonOptions);
            return Normalize(loaded ?? new CameraSettings());
        }
        catch
        {
            // 配置文件损坏或被外部占用时回退默认配置，不阻断程序启动。
            return new CameraSettings();
        }
    }

    public static void Save(CameraSettings settings, string? filePath = null)
    {
        var path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var normalized = Normalize(settings.Clone());
        var json = JsonSerializer.Serialize(normalized, JsonOptions);
        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, path, overwrite: true);
    }

    public static CameraSettings Normalize(CameraSettings settings)
    {
        if (!Enum.IsDefined(settings.ExposureMode))
        {
            settings.ExposureMode = ExposureControlMode.Auto;
        }

        if (settings.ExposureTimeUs is { } exposure
            && (!float.IsFinite(exposure) || exposure <= 0))
        {
            settings.ExposureTimeUs = null;
        }

        if (settings.GainDb is { } gain
            && (!float.IsFinite(gain) || gain < 0))
        {
            settings.GainDb = null;
        }

        settings.Gamma = float.IsFinite(settings.Gamma)
            ? Math.Clamp(settings.Gamma, CameraSettings.MinGamma, CameraSettings.MaxGamma)
            : CameraSettings.DefaultGamma;

        return settings;
    }
}
