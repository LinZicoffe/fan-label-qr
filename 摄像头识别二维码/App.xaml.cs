using System.Windows;
using 摄像头识别二维码.Services;

namespace 摄像头识别二维码;

/// <summary>
/// 应用程序入口，负责在进程退出时释放海康 SDK 全局资源。
/// </summary>
public partial class App : Application
{
    protected override void OnExit(ExitEventArgs e)
    {
        CameraQrService.ShutdownSdk();
        base.OnExit(e);
    }
}
