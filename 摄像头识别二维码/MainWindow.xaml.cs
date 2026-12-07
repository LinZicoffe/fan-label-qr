using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenCvSharp;
using Wpf.Ui.Controls;
using 摄像头识别二维码.Models;
using 摄像头识别二维码.Services;

namespace 摄像头识别二维码;

public partial class MainWindow : FluentWindow
{
    private const string PhotoFilter =
        "PNG 图片 (*.png)|*.png|BMP 位图 (*.bmp)|*.bmp|TIFF 图片 (*.tif;*.tiff)|*.tif;*.tiff|JPEG 图片 (*.jpg)|*.jpg";

    private readonly CameraQrService _scanner = new();
    private readonly ObservableCollection<QrCodeItem> _results = new();
    private CancellationTokenSource? _scanCts;
    private Task? _scanTask;
    private int _publishGate;
    private volatile bool _holdPreview;
    private bool _recognizing;
    private bool _announcedSize;
    private string? _statusTitle;
    private string? _statusMessage;
    private InfoBarSeverity _statusSeverity;

    // 最近一次拍照的原始画面，由窗口持有，换新或关窗时释放。
    private Mat? _lastShot;
    private double _focusBestScore;
    private double _focusBestSize;
    private WriteableBitmap? _previewBitmap;
    private WriteableBitmap? _focusBitmap;

    // 找不到铭牌时清晰度按画面中心计算，用这个值代替铭牌大小，避免最佳值每帧都被重置。
    private const double UnknownLabelSize = 1;

    public MainWindow()
    {
        InitializeComponent();
        ResultList.ItemsSource = _results;
        _results.CollectionChanged += (_, _) => UpdateResultState();
        SyncCameraOptions();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadCamerasAsync();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                SetStatus("检测摄像头失败", ex.Message, InfoBarSeverity.Error);
            }
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (CameraCombo.SelectedItem is not CameraOption camera)
        {
            SetStatus("未选择相机", "请先刷新并选择海康相机。", InfoBarSeverity.Warning);
            return;
        }

        if (_scanTask is { IsCompleted: false })
        {
            return;
        }

        _announcedSize = false;
        _focusBestScore = 0;
        _focusBestSize = 0;
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;
        SetRunning(true);
        SetStatus("正在打开相机", $"正在连接 {camera.Name}。", InfoBarSeverity.Informational);

        try
        {
            _scanTask = Task.Run(
                () => _scanner.RunAsync(camera.SerialNumber, token, TryAcquirePublish, ReleasePublish, PublishFrame),
                token);
            await _scanTask;
            if (IsLoaded && !token.IsCancellationRequested)
            {
                SetStatus("预览已结束", "相机没有继续提供画面。", InfoBarSeverity.Warning);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                SetStatus("相机不可用", ex.Message, InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (IsLoaded)
            {
                SetRunning(false);
                if (token.IsCancellationRequested)
                {
                    SetStatus("已停止", "相机已关闭。", InfoBarSeverity.Informational);
                }
            }
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_scanTask is { IsCompleted: false })
        {
            return;
        }

        await LoadCamerasAsync();
    }

    private async Task LoadCamerasAsync()
    {
        RefreshButton.IsEnabled = false;
        SetStatus("正在搜索海康相机", "正在枚举网口上的 GigE 相机。", InfoBarSeverity.Informational);
        try
        {
            var cameras = await Task.Run(CameraQrService.ProbeCameras);
            if (!IsLoaded)
            {
                return;
            }

            CameraCombo.ItemsSource = cameras.ToList();
            CameraCombo.IsEnabled = cameras.Count > 0;
            StartButton.IsEnabled = cameras.Count > 0;
            if (cameras.Count > 0)
            {
                CameraCombo.SelectedIndex = 0;
                SetStatus("就绪", "已找到海康相机。打开预览后，对准铭牌再拍照识别。", InfoBarSeverity.Success);
            }
            else
            {
                SetStatus(
                    "未检测到海康相机",
                    "请确认 MV-CU200-20GM 已用网线连接，电脑网卡与相机在同一网段，然后点刷新。",
                    InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                StartButton.IsEnabled = false;
                CameraCombo.IsEnabled = false;
                SetStatus("搜索相机失败", ex.Message, InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (IsLoaded && _scanTask is not { IsCompleted: false })
            {
                RefreshButton.IsEnabled = true;
            }
        }
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
    }

    private async void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recognizing || _scanTask is not { IsCompleted: false })
        {
            return;
        }

        var shot = _scanner.CopyLatestFrame();
        if (shot is null)
        {
            SetStatus("还没有画面", "请等预览出现后再拍照。", InfoBarSeverity.Warning);
            return;
        }

        _recognizing = true;
        _holdPreview = true;
        ResumeButton.IsEnabled = true;
        CaptureButton.IsEnabled = false;
        try
        {
            ShowMat(shot);
            SetStatus("正在识别", "已拍照，正在识别整张照片和圆形铭牌。", InfoBarSeverity.Informational);
            var scan = await Task.Run(() => PhotoQrReader.Read(shot));
            try
            {
                if (!IsLoaded)
                {
                    return;
                }

                ShowMat(scan.Image);
                ReplaceResults(scan.Codes);
                if (scan.Codes.Count == 0)
                {
                    SetStatus("未识别到二维码", "可以让铭牌更清晰，或换个角度后再拍一张。", InfoBarSeverity.Warning);
                }
                else if (scan.Truncated)
                {
                    SetStatus("识别结果已截断", "这张照片超过 10 个二维码，仅显示前 10 个。", InfoBarSeverity.Warning);
                }
                else
                {
                    SetStatus("识别完成", $"这张照片识别到 {scan.Codes.Count} 个二维码。", InfoBarSeverity.Success);
                }
            }
            finally
            {
                scan.Image.Dispose();
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                SetStatus("识别失败", ex.Message, InfoBarSeverity.Error);
            }
        }
        finally
        {
            KeepLastShot(shot);
            _recognizing = false;
            if (IsLoaded)
            {
                CaptureButton.IsEnabled = _scanTask is { IsCompleted: false };
            }
        }
    }

    private void ResumeButton_Click(object sender, RoutedEventArgs e)
    {
        _holdPreview = false;
        ResumeButton.IsEnabled = false;
        if (_scanTask is { IsCompleted: false })
        {
            SetStatus("正在预览", "对准铭牌后点击拍照识别。", InfoBarSeverity.Informational);
        }
    }

    // 两个开关的状态交给取流线程：预览中会从下一帧开始生效，没在预览时会在开始预览时生效。
    private void SyncCameraOptions()
    {
        var assist = FocusAssistSwitch.IsChecked == true;
        _scanner.FocusAssistEnabled = assist;
        _scanner.LockExposure = ExposureLockSwitch.IsChecked == true;
        UpdateFocusPanel(_scanTask is { IsCompleted: false });
        _focusBestScore = 0;
        _focusBestSize = 0;
    }

    // 放大窗叠在预览画面上，只在预览进行中显示：预览区域是靠画面撑开的，
    // 没有画面时放大窗会占着位置，把「摄像头未开启」的提示挤没。
    private void UpdateFocusPanel(bool running)
    {
        var visible = running && FocusAssistSwitch.IsChecked == true;
        FocusPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            FocusOutline.Visibility = Visibility.Collapsed;
        }
    }

    private void FocusAssistSwitch_Changed(object sender, RoutedEventArgs e)
    {
        // XAML 里的 IsChecked="True" 会在界面加载途中触发一次 Checked，那时后面的控件还没建好。
        // 初始状态由构造函数里的 SyncCameraOptions 负责，这里只处理用户的操作。
        if (!IsLoaded)
        {
            return;
        }

        SyncCameraOptions();
        var assist = FocusAssistSwitch.IsChecked == true;
        SetStatus(
            assist ? "对焦辅助已打开" : "对焦辅助已关闭",
            assist
                ? "放大窗显示取样处的原始像素。清晰度越大越清晰，70 以上识别比较稳妥；转对焦环时找最高点。"
                : "预览画面不再显示取样框和放大窗。",
            InfoBarSeverity.Informational);
    }

    private void ExposureLockSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        SyncCameraOptions();
        var locked = ExposureLockSwitch.IsChecked == true;
        SetStatus(
            locked ? "曝光已锁定" : "已恢复自动曝光",
            locked
                ? _scanTask is { IsCompleted: false }
                    ? "相机自动测光一次后保持曝光和增益不变。关闭再打开可以重新测光。"
                    : "开始预览时相机自动测光一次，之后保持曝光和增益不变。"
                : "相机连续自动调整曝光和增益。",
            InfoBarSeverity.Informational);
    }

    private async void SavePhotoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastShot is null)
        {
            SetStatus("还没有照片", "请先拍照识别，再保存照片。", InfoBarSeverity.Warning);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "保存照片",
            Filter = PhotoFilter,
            DefaultExt = ".png",
            AddExtension = true,
            FileName = $"铭牌照片_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            InitialDirectory = GetPhotoFolder(),
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        // 复制一份再交给后台线程：保存期间再次拍照会换掉 _lastShot。
        using var photo = _lastShot.Clone();
        var path = dialog.FileName;
        SavePhotoButton.IsEnabled = false;
        SetStatus("正在保存", $"正在写入 {path}。", InfoBarSeverity.Informational);
        try
        {
            var size = await Task.Run(() => PhotoSaver.Save(photo, path));
            if (IsLoaded)
            {
                SetStatus(
                    "照片已保存",
                    $"已保存到 {path}（{size.Width}×{size.Height}）。",
                    InfoBarSeverity.Success);
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                SetStatus("保存失败", ex.Message, InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (IsLoaded)
            {
                SavePhotoButton.IsEnabled = _lastShot is not null;
            }
        }
    }

    /// <summary>
    /// 留住最近一次拍照的原始画面，供「保存照片」使用；窗口已关闭时直接释放。
    /// </summary>
    private void KeepLastShot(Mat shot)
    {
        if (!IsLoaded)
        {
            shot.Dispose();
            return;
        }

        _lastShot?.Dispose();
        _lastShot = shot;
        SavePhotoButton.IsEnabled = true;
    }

    private static string GetPhotoFolder()
    {
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        return Directory.Exists(folder) ? folder : Environment.CurrentDirectory;
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_results.Count == 0)
        {
            SetStatus("没有可复制的内容", "请先拍照识别。", InfoBarSeverity.Warning);
            return;
        }

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, _results.Select(item => item.Content)));
            SetStatus("已复制", "全部识别内容已复制到剪贴板。", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            SetStatus("复制失败", ex.Message, InfoBarSeverity.Error);
        }
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        _results.Clear();
        SetStatus("已清空", "识别记录已清空。", InfoBarSeverity.Informational);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _scanCts?.Cancel();
        _lastShot?.Dispose();
        _lastShot = null;
        base.OnClosing(e);
    }

    private bool TryAcquirePublish() => Interlocked.CompareExchange(ref _publishGate, 1, 0) == 0;

    private void ReleasePublish() => Interlocked.Exchange(ref _publishGate, 0);

    private void PublishFrame(ScanUpdate update)
    {
        if (_holdPreview || Dispatcher.HasShutdownStarted)
        {
            Discard(update);
            return;
        }

        try
        {
            _ = Dispatcher.BeginInvoke(
                DispatcherPriority.Render,
                new Action(() =>
                {
                    try
                    {
                        if (IsLoaded && !_holdPreview)
                        {
                            NoteFrameSize(update.Preview.Width, update.Preview.Height);
                            ShowMat(update.Preview);
                            ShowFocus(update.Focus);
                        }
                    }
                    catch (Exception ex)
                    {
                        if (IsLoaded)
                        {
                            SetStatus("画面更新失败", ex.Message, InfoBarSeverity.Error);
                        }
                    }
                    finally
                    {
                        Discard(update);
                    }
                }));
        }
        catch (InvalidOperationException)
        {
            Discard(update);
        }
    }

    // ScanUpdate 里的 Mat 都归界面线程所有：不管走哪条路径，都必须释放并归还发布名额，
    // 否则会泄漏内存，或者预览永久停住。
    private void Discard(ScanUpdate update)
    {
        update.Preview.Dispose();
        update.Focus?.Dispose();
        ReleasePublish();
    }

    private void NoteFrameSize(int width, int height)
    {
        if (_announcedSize || width <= 0 || height <= 0)
        {
            return;
        }

        _announcedSize = true;
        if (width < 1280)
        {
            SetStatus(
                "正在预览",
                $"当前画面只有 {width}×{height}。MV-CU200-20GM 全分辨率是 5120×3840，请确认相机没有被裁剪。",
                InfoBarSeverity.Warning);
            return;
        }

        SetStatus(
            "正在预览",
            $"当前画面 {width}×{height}。对准铭牌后拍照识别。",
            InfoBarSeverity.Informational);
    }

    private void ShowMat(Mat image)
    {
        _previewBitmap = CopyToLiveBitmap(_previewBitmap, image);
        if (!ReferenceEquals(PreviewImage.Source, _previewBitmap))
        {
            PreviewImage.Source = _previewBitmap;
        }

        PreviewPlaceholder.Visibility = Visibility.Collapsed;
    }

    // 预览在界面线程上反复写入同一张位图。每帧新建 BitmapSource 会把界面线程堵住，画面就顿。
    private static WriteableBitmap CopyToLiveBitmap(WriteableBitmap? current, Mat image)
    {
        if (current is null || current.PixelWidth != image.Width || current.PixelHeight != image.Height)
        {
            current = new WriteableBitmap(image.Width, image.Height, 96, 96, PixelFormats.Bgr24, null);
        }

        var length = (int)image.Step() * image.Rows;
        current.WritePixels(
            new Int32Rect(0, 0, image.Width, image.Height),
            image.Data,
            length,
            (int)image.Step());
        return current;
    }

    // 对焦辅助：显示取样处的原始像素和清晰度。最佳值用来找对焦环的最高点；
    // 铭牌大小变了说明距离变了，不同距离的清晰度不能互比，要重新计最佳值。
    private void ShowFocus(FocusUpdate? focus)
    {
        if (focus is null)
        {
            FocusOutline.Visibility = Visibility.Collapsed;
            return;
        }

        _focusBitmap = CopyToLiveBitmap(_focusBitmap, focus.Crop);
        if (!ReferenceEquals(FocusImage.Source, _focusBitmap))
        {
            FocusImage.Source = _focusBitmap;
        }
        FocusScoreText.Text = $"清晰度 {focus.Score:F0}";
        FocusScoreText.Foreground = (Brush)FindResource(focus.Score >= 70 ? "GoodBrush" : "WarnBrush");

        var size = focus.LabelRegion?.Width ?? UnknownLabelSize;
        if (_focusBestSize <= 0 || Math.Abs(size - _focusBestSize) > _focusBestSize * 0.15)
        {
            _focusBestScore = focus.Score;
            _focusBestSize = size;
        }
        else if (focus.Score > _focusBestScore)
        {
            _focusBestScore = focus.Score;
        }

        FocusBestText.Text = $"最佳 {_focusBestScore:F0}";
        FocusBarFill.Width = _focusBestScore > 0 ? FocusBarTrack.ActualWidth * focus.Score / _focusBestScore : 0;
        PlaceFocusOutline(focus.SampleRegion, focus.LabelRegion is not null);
    }

    // 取样框要贴在缩放后的预览画面上：Image 用 Uniform 拉伸，先算出画面实际显示的位置和大小。
    private void PlaceFocusOutline(Rect2f region, bool tracked)
    {
        if (PreviewImage.Source is not BitmapSource bitmap
            || PreviewImage.ActualWidth <= 0
            || PreviewImage.ActualHeight <= 0)
        {
            FocusOutline.Visibility = Visibility.Collapsed;
            return;
        }

        var scale = Math.Min(
            PreviewImage.ActualWidth / bitmap.PixelWidth,
            PreviewImage.ActualHeight / bitmap.PixelHeight);
        var shownWidth = bitmap.PixelWidth * scale;
        var shownHeight = bitmap.PixelHeight * scale;
        FocusOutline.Width = Math.Max(4, region.Width * shownWidth);
        FocusOutline.Height = Math.Max(3, region.Height * shownHeight);
        System.Windows.Controls.Canvas.SetLeft(
            FocusOutline,
            (PreviewImage.ActualWidth - shownWidth) / 2 + region.X * shownWidth);
        System.Windows.Controls.Canvas.SetTop(
            FocusOutline,
            (PreviewImage.ActualHeight - shownHeight) / 2 + region.Y * shownHeight);
        FocusOutline.Stroke = (Brush)FindResource(tracked ? "TrackedBrush" : "WarnBrush");
        FocusOutline.Visibility = Visibility.Visible;
    }

    private void ReplaceResults(IReadOnlyList<PhotoQrHit> codes)
    {
        _results.Clear();
        foreach (var code in codes)
        {
            _results.Add(new QrCodeItem(code.Index, code.Content, DateTime.Now));
        }
    }

    private void SetRunning(bool running)
    {
        var hasCamera = CameraCombo.Items.Count > 0;
        StartButton.IsEnabled = !running && hasCamera;
        StopButton.IsEnabled = running;
        CameraCombo.IsEnabled = !running && hasCamera;
        CaptureButton.IsEnabled = running && !_recognizing;
        RefreshButton.IsEnabled = !running;
        if (running)
        {
            _holdPreview = false;
        }

        UpdateFocusPanel(running);
        ResumeButton.IsEnabled = false;
    }

    private void UpdateResultState()
    {
        CountText.Text = $"{_results.Count} 个";
        EmptyHint.Visibility = _results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStatus(string title, string message, InfoBarSeverity severity)
    {
        if (_statusTitle == title && _statusMessage == message && _statusSeverity == severity)
        {
            return;
        }

        _statusTitle = title;
        _statusMessage = message;
        _statusSeverity = severity;
        StatusBar.Title = title;
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
    }
}
