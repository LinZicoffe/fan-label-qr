using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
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
    private Rect2f? _manualFocusRegion;
    private int _focusRegionVersion;
    private Rect2f? _lastFocusSampleRegion;
    private bool _lastFocusTracked;
    private bool _isDraggingFocus;
    private System.Windows.Point _focusDragStart;
    private System.Windows.Rect _focusDragImageRect;

    // 找不到铭牌时清晰度按画面中心计算，用这个值代替铭牌大小，避免最佳值每帧都被重置。
    private const double UnknownLabelSize = 1;
    private const double MinFocusDragDistance = 8;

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
        _lastFocusSampleRegion = null;
        CancelFocusDrag();
        ClearManualFocusRegion(announce: false);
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
        CancelFocusDrag();
        FocusCanvas.Cursor = null;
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
            CancelFocusDrag();
            FocusCanvas.Cursor = null;
            FocusOutline.Visibility = Visibility.Collapsed;
            _lastFocusSampleRegion = null;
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
        if (!assist)
        {
            ClearManualFocusRegion(announce: false);
        }

        SetStatus(
            assist ? "对焦辅助已打开" : "对焦辅助已关闭",
            assist
                ? "放大窗显示取样处的画面和清晰度。越大越清晰，70 以上识别比较稳妥；在画面上左键拖框可手动指定区域，右键恢复自动。"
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
                            if (update.FocusRegionVersion == _focusRegionVersion)
                            {
                                ShowFocus(update.Focus);
                            }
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

    // 对焦辅助：显示取样处的局部画面和清晰度。最佳值用来找对焦环的最高点；
    // 自动模式下铭牌大小变了说明距离变了，不同距离的清晰度不能互比，要重新计最佳值。
    private void ShowFocus(FocusUpdate? focus)
    {
        if (focus is null || FocusAssistSwitch.IsChecked != true)
        {
            _lastFocusSampleRegion = null;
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

        var size = focus.IsManual
            ? focus.SampleRegion.Width
            : focus.LabelRegion?.Width ?? UnknownLabelSize;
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
        var tracked = focus.IsManual || focus.LabelRegion is not null;
        _lastFocusSampleRegion = focus.SampleRegion;
        _lastFocusTracked = tracked;
        if (!_isDraggingFocus)
        {
            PlaceFocusOutline(focus.SampleRegion, tracked);
        }
    }

    // 算出预览画面实际显示在 FocusCanvas 里的矩形位置。
    // Image 用 Uniform 拉伸时，WPF 会把 PreviewImage 缩成画面比例并居中摆在父 Grid 里，
    // 四周留出的黑边属于父 Grid / FocusCanvas 而不在 PreviewImage 内部；
    // 必须用 TranslatePoint 把 PreviewImage 原点换算到 FocusCanvas 坐标系，蓝框和画框才不会偏移一个黑边宽度。
    private bool TryGetPreviewImageRect(out System.Windows.Rect imageRect)
    {
        if (PreviewImage.Source is not BitmapSource bitmap
            || PreviewImage.ActualWidth <= 0
            || PreviewImage.ActualHeight <= 0
            || bitmap.PixelWidth <= 0
            || bitmap.PixelHeight <= 0)
        {
            imageRect = System.Windows.Rect.Empty;
            return false;
        }

        var scale = Math.Min(
            PreviewImage.ActualWidth / bitmap.PixelWidth,
            PreviewImage.ActualHeight / bitmap.PixelHeight);
        var shownWidth = bitmap.PixelWidth * scale;
        var shownHeight = bitmap.PixelHeight * scale;
        var origin = PreviewImage.TranslatePoint(new System.Windows.Point(0, 0), FocusCanvas);
        var left = origin.X + (PreviewImage.ActualWidth - shownWidth) / 2;
        var top = origin.Y + (PreviewImage.ActualHeight - shownHeight) / 2;
        imageRect = new System.Windows.Rect(left, top, shownWidth, shownHeight);
        return shownWidth > 0 && shownHeight > 0;
    }

    // 取样框要贴在缩放后的预览画面上，按 TryGetPreviewImageRect 算出的实际画面区域定位。
    private void PlaceFocusOutline(Rect2f region, bool tracked)
    {
        if (!TryGetPreviewImageRect(out var imageRect))
        {
            FocusOutline.Visibility = Visibility.Collapsed;
            return;
        }

        FocusOutline.Width = Math.Max(4, region.Width * imageRect.Width);
        FocusOutline.Height = Math.Max(3, region.Height * imageRect.Height);
        System.Windows.Controls.Canvas.SetLeft(FocusOutline, imageRect.X + region.X * imageRect.Width);
        System.Windows.Controls.Canvas.SetTop(FocusOutline, imageRect.Y + region.Y * imageRect.Height);
        FocusOutline.Stroke = (Brush)FindResource(tracked ? "TrackedBrush" : "WarnBrush");
        FocusOutline.Visibility = Visibility.Visible;
    }

    private bool CanSelectFocusRegion()
    {
        return _scanTask is { IsCompleted: false }
            && !_holdPreview
            && FocusAssistSwitch.IsChecked == true;
    }

    private void FocusCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!CanSelectFocusRegion() || !TryGetPreviewImageRect(out var imageRect))
        {
            return;
        }

        var position = e.GetPosition(FocusCanvas);
        if (!imageRect.Contains(position))
        {
            return;
        }

        _isDraggingFocus = true;
        _focusDragStart = position;
        _focusDragImageRect = imageRect;
        FocusOutline.Visibility = Visibility.Collapsed;
        FocusDragOutline.Visibility = Visibility.Collapsed;
        FocusCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void FocusCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(FocusCanvas);
        if (_isDraggingFocus)
        {
            var dragRect = BuildDragRect(_focusDragStart, ClampToRect(position, _focusDragImageRect));
            if (dragRect.Width >= 2 || dragRect.Height >= 2)
            {
                System.Windows.Controls.Canvas.SetLeft(FocusDragOutline, dragRect.X);
                System.Windows.Controls.Canvas.SetTop(FocusDragOutline, dragRect.Y);
                FocusDragOutline.Width = dragRect.Width;
                FocusDragOutline.Height = dragRect.Height;
                FocusDragOutline.Visibility = Visibility.Visible;
            }
            else
            {
                FocusDragOutline.Visibility = Visibility.Collapsed;
            }

            return;
        }

        UpdateFocusCanvasCursor(position);
    }

    private void FocusCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingFocus)
        {
            return;
        }

        var end = ClampToRect(e.GetPosition(FocusCanvas), _focusDragImageRect);
        var dragRect = BuildDragRect(_focusDragStart, end);
        var imageRect = _focusDragImageRect;
        _isDraggingFocus = false;
        FocusDragOutline.Visibility = Visibility.Collapsed;
        if (FocusCanvas.IsMouseCaptured)
        {
            FocusCanvas.ReleaseMouseCapture();
        }

        e.Handled = true;
        if (dragRect.Width < MinFocusDragDistance || dragRect.Height < MinFocusDragDistance)
        {
            RestoreLastFocusOutline();
            return;
        }

        var normalized = new Rect2f(
            (float)((dragRect.X - imageRect.X) / imageRect.Width),
            (float)((dragRect.Y - imageRect.Y) / imageRect.Height),
            (float)(dragRect.Width / imageRect.Width),
            (float)(dragRect.Height / imageRect.Height));
        ApplyManualFocusRegion(normalized);
    }

    private void FocusCanvas_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingFocus)
        {
            CancelFocusDrag();
            e.Handled = true;
            return;
        }

        if (_manualFocusRegion is not null && CanSelectFocusRegion())
        {
            ClearManualFocusRegion(announce: true);
            e.Handled = true;
        }
    }

    private void FocusCanvas_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isDraggingFocus)
        {
            FocusCanvas.Cursor = null;
        }
    }

    private void FocusCanvas_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDraggingFocus)
        {
            CancelFocusDrag();
        }
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isDraggingFocus)
        {
            CancelFocusDrag();
            e.Handled = true;
        }
    }

    private void ResetFocusRegionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_manualFocusRegion is not null)
        {
            ClearManualFocusRegion(announce: true);
        }
    }

    private void PreviewImage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isDraggingFocus)
        {
            CancelFocusDrag();
            return;
        }

        RestoreLastFocusOutline();
    }

    private void ApplyManualFocusRegion(Rect2f region)
    {
        _manualFocusRegion = region;
        _focusRegionVersion = _scanner.SetManualFocusRegion(region);
        _focusBestScore = 0;
        _focusBestSize = 0;
        _lastFocusSampleRegion = region;
        _lastFocusTracked = true;
        UpdateFocusModeUi();
        PlaceFocusOutline(region, tracked: true);
        SetStatus(
            "已手动框选对焦区域",
            "放大窗与清晰度已按所画区域计算。右键画面或点「恢复自动」可切回自动寻标。",
            InfoBarSeverity.Informational);
    }

    private void ClearManualFocusRegion(bool announce)
    {
        var hadManual = _manualFocusRegion is not null;
        _manualFocusRegion = null;
        _focusRegionVersion = _scanner.SetManualFocusRegion(null);
        _focusBestScore = 0;
        _focusBestSize = 0;
        UpdateFocusModeUi();
        if (announce && hadManual)
        {
            SetStatus(
                "已恢复自动对焦区域",
                "对焦辅助将重新自动寻找铭牌。在画面上按住左键拖框可再次手动指定。",
                InfoBarSeverity.Informational);
        }
    }

    private void UpdateFocusModeUi()
    {
        var manual = _manualFocusRegion is not null;
        ResetFocusRegionButton.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        FocusModeText.Text = manual ? "手动区域（右键可恢复）" : "左键拖框可指定放大区域";
    }

    private void CancelFocusDrag()
    {
        if (!_isDraggingFocus)
        {
            FocusDragOutline.Visibility = Visibility.Collapsed;
            return;
        }

        _isDraggingFocus = false;
        FocusDragOutline.Visibility = Visibility.Collapsed;
        if (FocusCanvas.IsMouseCaptured)
        {
            FocusCanvas.ReleaseMouseCapture();
        }

        RestoreLastFocusOutline();
    }

    private void RestoreLastFocusOutline()
    {
        if (_lastFocusSampleRegion is { } region
            && FocusPanel.Visibility == Visibility.Visible
            && FocusAssistSwitch.IsChecked == true)
        {
            PlaceFocusOutline(region, _lastFocusTracked);
        }
        else
        {
            FocusOutline.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateFocusCanvasCursor(System.Windows.Point position)
    {
        FocusCanvas.Cursor = CanSelectFocusRegion()
            && TryGetPreviewImageRect(out var imageRect)
            && imageRect.Contains(position)
            ? Cursors.Cross
            : null;
    }

    private static System.Windows.Point ClampToRect(System.Windows.Point point, System.Windows.Rect rect)
    {
        return new System.Windows.Point(
            Math.Clamp(point.X, rect.Left, rect.Right),
            Math.Clamp(point.Y, rect.Top, rect.Bottom));
    }

    private static System.Windows.Rect BuildDragRect(System.Windows.Point start, System.Windows.Point end)
    {
        var x = Math.Min(start.X, end.X);
        var y = Math.Min(start.Y, end.Y);
        return new System.Windows.Rect(x, y, Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));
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
        else
        {
            ClearManualFocusRegion(announce: false);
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
