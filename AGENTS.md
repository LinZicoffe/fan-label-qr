# AGENTS.md

面向 ZCode 代理的项目说明。文档、注释、界面文字和异常信息一律使用中文。

## 项目概览

海康威视工业相机（MV-CU200-20GM，GigE 网口）拍摄风扇铭牌，识别铭牌上的二维码。工作区包含两个独立部分，识别算法互相对应：

- `摄像头识别二维码/`：WPF 桌面程序，流程为 刷新相机 → 开始预览 → 拍照识别 → 结果列表（复制/清空）。
  技术栈：.NET 9（`net9.0-windows`）、WPF-UI、OpenCvSharp4、ZXingCpp、MvCameraControl.Net.Standard。
- `fan-label-recognition/`：Python 命令行工具。轮询 `pic/` 目录离线解码二维码，或对单张图片解码并附带 OCR。

```
摄像头识别二维码.sln                  只包含下面一个项目
摄像头识别二维码/
  App.xaml                           固定 Light 主题
  MainWindow.xaml(.cs)               全部界面和交互（纯 code-behind，无 MVVM 框架）
  Models/QrCodeItem.cs               结果列表项
  Services/CameraQrService.cs        海康 SDK 封装：枚举、打开、ROI 复位、断线重连、参数读写、取流、推送预览
  Services/CameraSettingsStore.cs    相机曝光/增益/Gamma 与对焦开关的本地 JSON 配置持久化
  Services/PhotoQrReader.cs          纯函数：一张照片 → 解码结果 + 标注图
  Services/PhotoSaver.cs             把拍照画面存成图片文件（先编码到内存再写文件）
  Services/FocusAssessor.cs          对焦辅助：找铭牌、裁 1:1 局部、算清晰度
fan-label-recognition/
  read_fan_label.py                  主脚本
  requirements-fan-label.txt         依赖（全部精确锁版本）
  一键运行.cmd                       用 .venv 启动脚本
  pic/                               轮询目录，放入图片即自动解码
  samples/                           验证用样本图（simulated/ 含空白、不匹配、模拟铭牌）
fan-label-recognition.zip            Python 工具的打包备份，只读、约 160 MB，不要解析或修改
```

工作区不是 Git 仓库。`.vs/`、`bin/`、`obj/`、`.venv/`、`.mimosa/` 都是生成目录，不要手工修改。

## 构建与运行

在工作区根目录执行。路径含中文和 `#`，必须加引号：

```bash
dotnet build "摄像头识别二维码.sln"            # 已验证通过（0 警告 0 错误）
dotnet build "摄像头识别二维码.sln" -c Release
dotnet run --project "摄像头识别二维码"        # 启动桌面程序
```

- 只能运行在 Windows x64：`PlatformTarget=x64`，并依赖 OpenCvSharp 和海康 SDK 的 Win64 原生库。
- 运行时必须安装海康 MVS 客户端，见「海康 SDK（MVS）」一节。没有相机和 MVS 就无法端到端运行，代理能自动验证的只有构建通过；涉及相机或识别效果的改动需要用户现场验证。
- 没有测试项目、lint 或格式化配置。
- `Services` 里不依赖相机的部分（`PhotoQrReader`、`FocusAssessor`、`PhotoSaver`）可以离线实测：在临时目录建一个控制台项目，用 `<Compile Include>` 链接这些源文件，再喂真实照片。
- 界面也能离线测：临时 WPF 项目 `ProjectReference` 主程序，在 `[STAThread]` 线程上 `new App().InitializeComponent()` 后创建 `MainWindow`，放到屏幕外 `Show()`，用 `DispatcherFrame` 手动泵消息，私有成员通过反射调用。改过 `MainWindow` 就跑一遍，构造窗口这一步能拦住启动崩溃。
- 只能由用户现场验证的：真实取流和曝光参数的效果。

Python 工具在 `fan-label-recognition/` 目录下运行：

```bat
一键运行.cmd                              :: 轮询 pic\，每秒一次，每个文件输出一行 JSON
一键运行.cmd --once                       :: 扫描一次 pic\ 后退出
一键运行.cmd samples\五风扇实拍.jpg       :: 单图模式，输出二维码和 OCR 结果
```

`fan-label-recognition/.venv` 是在另一台机器上创建的（`pyvenv.cfg` 指向 `C:\Users\papa2\...` 下的 Python 3.10），在本机无法启动，`一键运行.cmd` 会直接报错。使用前需要重建（本机可用 Python 3.11 / 3.12；重建后能否装上全部锁定版本尚未验证）：

```bat
py -3.11 -m venv .venv
.venv\Scripts\pip install -r requirements-fan-label.txt
```

## WPF 项目的结构与线程规则

- 依赖方向是 `MainWindow` → `Services` → 第三方库。`Services` 里不能出现 WPF 控件或 `Dispatcher`（`CameraQrService` 目前只引用 OpenCvSharp 和海康 SDK）。新能力加在 `Services`，`MainWindow` 只负责编排和展示。
- 相机取流循环、相机枚举、`PhotoQrReader.Read` 都在 `Task.Run` 的后台线程执行，不碰界面对象。帧回传界面的唯一通道是 `publish(ScanUpdate)` → `MainWindow.PublishFrame` → `Dispatcher.BeginInvoke(DispatcherPriority.Render, …)`。
- 「正在运行」统一用 `_scanTask is { IsCompleted: false }` 判断，停止靠 `_scanCts.Cancel()`（`OnClosing` 也会取消）。`async void` 事件处理在更新界面前先判断 `IsLoaded`。
- `CameraQrService.FocusAssistEnabled` 和 `UpdateCameraControl(...)` 是界面线程写、取流线程读的控制入口（控制状态由 `_controlLock` 和递增版本号保护，避免旧快照回写覆盖当前拖动）。取流循环每帧检查控制版本号并应用，同时定期回传 `CameraParameterSnapshot`。

### Mat 与 BitmapSource 的所有权

OpenCvSharp 的 `Mat` 持有非托管内存。写错不会产生编译错误，只会泄漏内存或让预览卡死：

- `ScanUpdate.Preview`、`ScanUpdate.Focus`（里面有 `Crop`）和 `PhotoScan.Image` 把所有权移交给接收方，接收方用完必须 `Dispose()`；界面侧统一走 `MainWindow.Discard`。新增这类属性时用 XML 注释写明「调用方获得所有权，用完后必须释放」。
- 窗口长期持有的 `Mat`（如最近一次拍照的 `_lastShot`）换新时先释放旧的，并在 `OnClosing` 里释放。交给后台线程处理前先 `Clone()`，避免处理途中被换掉。
- 预览节流靠 `_publishGate`：后台线程用 `TryAcquirePublish()` 抢到名额才会生成预览帧。界面侧拿到 `ScanUpdate` 后，无论走哪条路径（`_holdPreview` 为真、Dispatcher 已关闭、抛异常）都必须 `Dispose` 并调用 `ReleasePublish()`，漏掉任何一条预览就会永久停住。
- 后台线程产生的 `BitmapSource` 在赋给 `Image.Source` 之前必须 `Freeze()`（见 `ShowMat`）。
- 海康 SDK 的帧缓冲在 `grabber.FreeImageBuffer(frame)` 之后失效，`ToBgr` 必须在此之前把数据拷贝出来。
- 预览帧宽上限 1600（`PreviewWidth`），两次推送间隔至少 100 ms。拍照识别用的是 `_latestFrame` 的全分辨率副本，不是预览帧。

### 对焦辅助

- 预览图被缩到 1600 宽，屏幕上又再缩一次，看不出是否合焦。所以 `FocusAssessor` 的 1:1 裁剪和评分都用原始画面，只有铭牌检测在预览图上做。
- 清晰度 0~100，按能识别的样本标定过：清晰时约 97，模糊到开始识别失败时在 55~70 之间。阈值 70 写在 `MainWindow.ShowFocus`。铭牌很远、每个二维码模块不到约 3 像素时分数会偏低。
- 评分前必须先轻微平滑，否则光线暗、增益高时噪点会被当成清晰。
- 检测偶尔失败时沿用 3 秒内找到的铭牌位置，所以 `FocusAssessor` 每段预览新建一个实例。
- 放大窗叠在预览画面上，只在预览进行中显示（`MainWindow.UpdateFocusPanel`）。预览区域是靠画面撑开的，没有画面时放大窗会占位，把「摄像头未开启」的提示挤没。
- 第一帧画面到来时布局还没更新，`PreviewImage.ActualWidth` 仍是 0，取样框要从第二帧起才画得出来。

## 海康 SDK（MVS）

- `MvCameraControl.Net.Standard` NuGet 包只带托管程序集，原生 `MvCameraControl.dll` 等来自本机安装的 MVS 运行库。
- 调用任何 `MvCameraControl` API 之前必须先执行 `CameraQrService.EnsureSdk()`。它优先探测系统环境变量 `MVCAM_COMMON_RUNENV`（依次检查其 `Win64_x64` 子目录与自身），再回退 `C:\Program Files (x86)\Common Files\MVS\Runtime\Win64_x64` 和 `D:\海康相机\MVS\Development\Libraries\win64`，调用 `SetDllDirectory` 并追加 `PATH` 后执行 `SDKSystem.Initialize()`，全程只执行一次；进程退出时由 `App.OnExit` 调用 `CameraQrService.ShutdownSdk()` 执行 `SDKSystem.Finalize()`。新增 SDK 调用要复用它，不要另外初始化。
- 只枚举 GigE 相机（`DeviceTLayerType.MvGigEDevice`）并按序列号打开，枚举时调用 `DeviceEnumerator.IsDeviceAccessible(..., AccessExclusive)` 标注是否被占用，不支持 USB 相机。
- 打开后的固定设置：`TriggerMode=Off`、`PixelFormat=Mono8`、按先 `OffsetX/OffsetY` 归零再 `Width/Height` 取步长对齐最大值的顺序复位全分辨率 ROI、`GevSCPSPacketSize` 取最优值、`SetImageNodeNum(3)`。曝光、增益与 Gamma 在取流循环中通过 `UpdateCameraControl` 按需应用（`Auto` / `Locked` / `Manual` + `GammaEnable`/`GammaSelector`/`Gamma`），相机不支持的参数由 `TrySet*` 静默跳过。
- 相机被 MVS 客户端占用时打开失败；预览期间订阅 `IDevice.DeviceExceptionEvent` 监听断线，并结合连续 5 次取图超时触发自动重连（最多重试 5 次、每次间隔 2 秒，重连后恢复参数继续取流）。SDK 错误统一写成带 `0x{code:X8}` 错误码的中文信息。
- `ToBgr` 只支持 Mono8 和 BGR8 两种像素格式。

## 识别算法：C# 与 Python 要保持一致

`PhotoQrReader.Read` 对应 `read_fan_label.py` 的 `read_photo_qr`，思路相同：先用 zxing-cpp 读整张图；再用 Otsu 阈值和闭运算找出白色圆形铭牌；对没有结果的铭牌区域按 1、2、3、4、6 倍依次放大重试，每个倍率先试原图、再试自适应阈值。

调整铭牌检测阈值（最小边长、宽高比、圆度、覆盖率、外扩边距）、放大倍率或自适应阈值参数时，两个文件要一起改。

`PhotoQrReader.FindLargestLabel` 只给对焦辅助用：过滤条件与 `Read` 相同，但第一次找不到时会把连到画面边缘的亮背景去掉，在掩码上再找一次。风扇放在白色台面上时，铭牌会被台面包成内孔，不这样做就找不到。`Read` 没有这一步。

C# 版比 Python 版多出的行为：

- 最多保留 `MaxCodes = 10` 个结果（超出时界面提示已截断），并按文本去重。
- `ReadDigitalZoom` 兜底：整图锐化后放大 2 倍，再把中心 60% 区域放大 3 倍，仅在图宽不超过 2200 时执行。
- 结果按中心 X、再按 Y 排序，并在原图上画带编号的框。

OCR 只存在于 Python 单图模式（RapidOCR，模型路径显式指向 rapidocr 包内目录，避免联网下载）。WPF 程序只解码二维码。

## 代码与界面约定

- 所有文件使用 CRLF 换行。Visual Studio 模板生成的文件带 UTF-8 BOM，后加的文件不带；编辑现有文件时保持原样。
- 启用了 `Nullable` 和 `ImplicitUsings`，使用文件范围命名空间。项目名、命名空间、程序集名、`x:Class` 都是中文的 `摄像头识别二维码`，新增代码沿用。
- 没有日志框架。运行状态全部通过 `MainWindow.SetStatus(标题, 消息, 级别)` 显示在 `StatusBar`（`ui:InfoBar`）上，该方法会跳过重复内容。新增状态提示走这个方法。
- 异常信息面向操作员，用中文写清原因和下一步操作，例如「请确认没有被 MVS 客户端占用」。
- 界面使用 WPF-UI：窗口继承 `ui:FluentWindow`，控件优先用 `ui:Button`、`ui:Card`、`ui:InfoBar` 和 `ui:SymbolIcon` 图标，命名空间是 `xmlns:ui="http://schemas.lepo.co/wpfui/2022/xaml"`。主题在 `App.xaml` 固定为 Light。
- XAML 里写了 `IsChecked="True"` 的开关在界面加载途中就会触发一次 `Checked`，那时排在它后面的控件还没建好。开关的事件处理函数开头必须判断 `IsLoaded` 并直接返回，初始状态由构造函数里的 `SyncCameraOptions` 负责。
- Python 脚本用 `cv2.imdecode` 从字节读图以支持中文路径，不要改成 `cv2.imread`。
- C# 侧图片落盘统一走 `PhotoSaver`（`Cv2.ImEncode` 编码到内存，再 `File.WriteAllBytes`），和 Python 侧的做法保持一致，不要直接用 `Cv2.ImWrite` 传路径。

## Shell 注意事项

- 工作区路径含 `#` 和中文。Git Bash 中不加引号的 `#` 会开始注释，命令里的路径一律加引号。
- 根目录下的 `摄像头识别二维码/` 是项目目录，与工作区同名。Bash 的 `cd` 会改变本会话后续命令的工作目录，命令里用绝对路径或先回到根目录，避免把文件写进项目目录。
