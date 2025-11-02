using System;
using System.IO;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Rampastring.Tools;

#if USE_XABE
using Xabe.FFmpeg;
using Xabe.FFmpeg.Downloader;
#endif

namespace DTAClient.DXGUI.Expand
{
    /// <summary>
    /// VideoControl：使用 FFmpeg 将视频解码为 rawvideo 并上传到 MonoGame 的 Texture2D。
    /// - 使用双缓冲（两个 byte[]）来避免读取与上传竞争。
    /// - 支持简单的循环模式（Once / Loop / LoopCount）。
    /// - 提供 LoadFirstFrame() 用于加载首帧预览（短时启动 ffmpeg 并读取一帧）。
    /// 设计原则：尽量不在主线程做阻塞 I/O，所有 I/O 在后台 Task 中进行，上传纹理在 Update() 中做（主线程安全）。
    /// 
    /// 修改说明（2025-10-11）：
    /// - 改进了暂停/恢复行为：Pause() 会让后台读取循环停止从 stdout 读取数据（通过在循环中等待），
    ///   从而让 FFmpeg 在管道满时阻塞，实现真正的“暂停解码”效果；Resume() 会清空缓冲并恢复读取。
    /// - 在 Resume() 中清空双缓冲就绪标志，避免恢复时一口气消费大量滞留帧。
    /// </summary>
    public class VideoControl : IDisposable
    {
        public enum LoopMode { Once, Loop, LoopCount }

        // 事件：播放结束、叠加窗口暂停状态改变（参数：是否被暂停）
        public event EventHandler PlaybackEnded;
        public event EventHandler<bool> OverlayPauseChanged;

        // 基本成员
        private readonly GraphicsDevice _graphicsDevice;
        private readonly string _videoPath;

        // FFmpeg 进程与读取任务
        private Process _ffmpegProc;
        private Task _readTask;
        private CancellationTokenSource _readCts;
        private readonly object _procLock = new object();

        // 智能双缓冲机制（两个缓冲区交替读/写）
        private byte[][] _frameBuffers = new byte[2][];
        private int _currentReadBuffer = 0;     // 下一个写入缓冲区索引
        private int _currentDisplayBuffer = 1;  // 当前用于显示的缓冲区索引
        private readonly object[] _bufferLocks = new object[2] { new object(), new object() };
        private bool[] _bufferReady = new bool[2] { false, false };

        // 纹理与显示状态
        private bool _textureCreated = false;
        private int _consecutiveNoFrames = 0;
        private const int MAX_CONSECUTIVE_NO_FRAMES = 3;

        private Texture2D _videoTexture;
        private int _videoWidth = 1280;
        private int _videoHeight = 800;
        private bool _useRGBA = true;
        private bool _isDisposed = false;
        private bool _isPaused = false;    // 当为 true 时，后台读取循环将暂停读取（真正暂停解码）
        private bool _isPlaying = false;

        // 循环设置
        private LoopMode _loopMode = LoopMode.Once;
        private int _loopCountValue = 1;
        private int _loopCountRemaining = 0;

        // 叠加/暂停交互
        private bool _wasPlayingBeforeOverlay = false;
        private bool _pausedByOverlay = false;

        // 性能统计
        private int _framesDecoded = 0;
        private int _framesDisplayed = 0;
        private Stopwatch _perfTimer = new Stopwatch();

        // 外部可配置属性
        public bool UseAspectFitFullscreen { get; set; } = true;
        public int TargetWidth { get => _videoWidth; set => _videoWidth = value; }
        public int TargetHeight { get => _videoHeight; set => _videoHeight = value; }
        public int TargetFps { get; set; } = 15;
        public bool OutputRGBA { get { return _useRGBA; } set { _useRGBA = value; } }
        public string FfmpegPath { get; set; } = null;

        // 性能监控属性（公开，只读）
        public int FramesPerSecond { get; private set; }
        public int DecodeFramesPerSecond { get; private set; }

        public LoopMode PlaybackLoopMode { get => _loopMode; set => _loopMode = value; }
        public int LoopCountValue { get => _loopCountValue; set => _loopCountValue = value; }
        public Texture2D VideoTexture => _videoTexture;
        public bool IsPlaying => _isPlaying && !_isPaused;
        public bool IsPaused => _isPaused;

        /// <summary>
        /// 构造函数：保存 GraphicsDevice 引用并尝试预创建纹理（以便尽早有纹理对象）
        /// </summary>
        public VideoControl(GraphicsDevice graphicsDevice, string videoPath)
        {
            _graphicsDevice = graphicsDevice ?? throw new ArgumentNullException(nameof(graphicsDevice));
            _videoPath = videoPath ?? throw new ArgumentNullException(nameof(videoPath));

            // 尝试预先创建纹理（宽高使用默认或已设置的 TargetWidth/Height）
            CreateTextureImmediately();
        }

        #region 纹理创建与首帧预览

        /// <summary>
        /// 立即创建 Texture2D（在主线程调用，必须保证 GraphicsDevice 有效）。
        /// 此方法只负责创建 Texture2D 对象，不会填充数据。
        /// </summary>
        private void CreateTextureImmediately()
        {
            try
            {
                if (_isDisposed) return;

                if (_videoTexture == null)
                {
                    // 使用 SurfaceFormat.Color（通常为 RGBA），保持与原实现一致
                    _videoTexture = new Texture2D(_graphicsDevice, _videoWidth, _videoHeight, false, SurfaceFormat.Color);
                    _textureCreated = true;
                    Logger.Log($"VideoControl: 立即创建视频纹理 {_videoWidth}x{_videoHeight}");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"VideoControl: 创建纹理失败: {ex}");
            }
        }

        /// <summary>
        /// 仅启动一次 FFmpeg 并读取第一帧用于预览（短时进程）。
        /// - 不会持续播放，仅用于加载/预览用途。
        /// - 失败时安静记录日志并返回（不抛出异常）。
        /// </summary>
        public void LoadFirstFrame()
        {
            if (_isDisposed) return;

            string ffmpegExec = FFmpegHelper.GetPlatformFFmpegPath();

            if (string.IsNullOrEmpty(ffmpegExec) || !File.Exists(ffmpegExec))
            {
                Logger.Log("VideoControl: 无法加载首帧 — 未找到 ffmpeg 可执行文件。");
                return;
            }

            int bpp = _useRGBA ? 4 : 3;
            int frameSize = _videoWidth * _videoHeight * bpp;
            string pixFmt = _useRGBA ? "rgba" : "rgb24";

            // 参数：从头读取一帧到 stdout（rawvideo）
            string args = $"-hide_banner -loglevel error -ss 0 -i \"{_videoPath}\" -frames:v 1 -f rawvideo -pix_fmt {pixFmt} -s {_videoWidth}x{_videoHeight} -an -sn -";

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegExec,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            try
            {
                using (var proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        Logger.Log("VideoControl: 无法启动 ffmpeg 以读取首帧");
                        return;
                    }

                    proc.BeginErrorReadLine();
                    var stdout = proc.StandardOutput.BaseStream;

                    byte[] buffer = new byte[frameSize];
                    int got = 0;
                    var sw = Stopwatch.StartNew();
                    int timeoutMs = 3000; // 3s 超时保护

                    while (got < frameSize && !proc.HasExited && sw.ElapsedMilliseconds < timeoutMs)
                    {
                        int toRead = frameSize - got;
                        int r = stdout.Read(buffer, got, toRead);
                        if (r <= 0)
                        {
                            // 没有数据时短暂等待
                            Thread.Sleep(5);
                            continue;
                        }
                        got += r;
                    }

                    if (got == frameSize)
                    {
                        try
                        {
                            if (_videoTexture == null)
                                CreateTextureImmediately();

                            // 在原实现中也是在短期线程里直接 SetData，这里保持一致（可能在调用线程上）
                            _videoTexture.SetData(buffer);
                            Logger.Log("VideoControl: 已加载首帧用于预览");
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"VideoControl: 设置首帧纹理失败: {ex}");
                        }
                    }
                    else
                    {
                        Logger.Log($"VideoControl: 读取首帧数据不足 (读取 {got}/{frameSize} 字节)");
                    }

                    // 尝试结束临时进程
                    try { if (!proc.HasExited) proc.Kill(); } catch { }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"VideoControl: 读取首帧失败: {ex}");
            }
        }

        #endregion

        #region 启动 / 停止 FFmpeg 及读取循环

        /// <summary>
        /// 初始化并开始播放视频（同步检查并启动后台读取任务）。
        /// - 会检查视频文件和 ffmpeg 可执行文件是否存在。
        /// - 若 LoopCount 模式启用，则初始化剩余计数。
        /// </summary>
        public void InitializeAndPlay()
        {
            if (_isDisposed) throw new ObjectDisposedException(nameof(VideoControl));
            if (!File.Exists(_videoPath))
                throw new FileNotFoundException("未找到视频文件", _videoPath);

            if (_loopMode == LoopMode.LoopCount)
                _loopCountRemaining = _loopCountValue;

            string ffmpegExec = FFmpegHelper.GetPlatformFFmpegPath();

            if (string.IsNullOrEmpty(ffmpegExec) || !File.Exists(ffmpegExec))
            {
                Logger.Log("未找到 ffmpeg 可执行文件。请安装 ffmpeg 或设置环境变量 FFMPEG_PATH，或在项目中引用 Xabe.FFmpeg.Downloader 自动下载。");
                throw new FileNotFoundException("ffmpeg 可执行文件未找到。");
            }

            StartFfmpegProcess(ffmpegExec, 0);
            _isPlaying = true;
            _isPaused = false;

            Logger.Log($"VideoControl: 开始播放视频，模式: {_loopMode}, 目标帧率: {TargetFps}FPS");
        }

        /// <summary>
        /// 根据优先级查找 ffmpeg 可执行文件路径：
        /// 1) FfmpegPath 属性
        /// 2) 环境变量 FFMPEG_PATH
        /// 3) PATH 环境变量
        /// 4) （可选）使用 Xabe 自动下载（编译时需定义 USE_XABE）
        /// </summary>
        private string ResolveFfmpegPath()
        {
            if (!string.IsNullOrEmpty(FfmpegPath) && File.Exists(FfmpegPath))
                return FfmpegPath;

            var env = Environment.GetEnvironmentVariable("FFMPEG_PATH");
            if (!string.IsNullOrEmpty(env) && File.Exists(env))
                return env;

            string name = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ffmpeg.exe" : "ffmpeg";
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var p in pathEnv.Split(Path.PathSeparator))
            {
                try
                {
                    var candidate = Path.Combine(p.Trim(), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }

#if USE_XABE
            try
            {
                Logger.Log("尝试使用 Xabe.FFmpeg.Downloader 自动获取 ffmpeg...");
                var task = FFmpegDownloader.GetLatestVersion(Xabe.FFmpeg.Downloader.FFmpegVersion.Official);
                task.Wait();
                var exec = Path.Combine(FFmpeg.ExecutablesPath, name);
                if (File.Exists(exec)) return exec;
            }
            catch (Exception ex)
            {
                Logger.Log("使用 Xabe 自动下载 ffmpeg 失败：" + ex.Message);
            }
#endif
            return null;
        }

        /// <summary>
        /// 启动 FFmpeg 进程并创建读取任务。
        /// - startSeconds 可用于跳转（通常为 0）。
        /// - 该方法会先 StopFfmpegProcess() 以确保干净状态。
        /// </summary>
        private void StartFfmpegProcess(string ffmpegExec, long startSeconds)
        {
            lock (_procLock)
            {
                // 先停止已有进程和读取任务，确保干净状态
                StopFfmpegProcess();

                int bpp = _useRGBA ? 4 : 3;
                int frameSize = _videoWidth * _videoHeight * bpp;

                string pixFmt = _useRGBA ? "rgba" : "rgb24";
                string ssArg = startSeconds > 0 ? $"-ss {startSeconds} " : "";

                // 根据循环模式决定是否使用 -stream_loop
                string loopArg = "";
                if (_loopMode == LoopMode.Loop)
                {
                    loopArg = "-stream_loop -1 ";
                }
                else if (_loopMode == LoopMode.LoopCount && _loopCountValue > 1)
                {
                    // 这里使用 -stream_loop N-1 以实现重复 N 次
                    loopArg = $"-stream_loop {_loopCountValue - 1} ";
                }

                // 精简并平衡性能/延迟的参数
                string args = $"-hide_banner -loglevel error {ssArg}{loopArg}-i \"{_videoPath}\" " +
                             $"-f rawvideo -pix_fmt {pixFmt} " +
                             $"-s {_videoWidth}x{_videoHeight} " +
                             $"-r {TargetFps} " +
                             $"-an -sn " +  // 禁用音频和字幕
                             $"-threads 2 " +  // 限制线程数，避免过度占用
                             $"-flags low_delay " +  // 低延迟解码
                             $"-fflags nobuffer " +  // 减少缓冲
                             $"-";

                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegExec,
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                try
                {
                    _ffmpegProc = Process.Start(psi);
                    if (_ffmpegProc == null)
                    {
                        throw new Exception("无法启动FFmpeg进程");
                    }

                    // 适度降低优先级，避免抢占主程序
                    try { _ffmpegProc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

                    _ffmpegProc.ErrorDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data))
                            Logger.Log("FFmpeg: " + e.Data);
                    };
                    _ffmpegProc.BeginErrorReadLine();

                    // 创建读取任务（由后台线程读取 stdout 并填充双缓冲）
                    _readCts = new CancellationTokenSource();
                    _readTask = Task.Run(() => ReadFramesLoop(_ffmpegProc.StandardOutput.BaseStream, _readCts.Token));

                    _perfTimer.Restart();

                    Logger.Log($"VideoControl: FFmpeg进程已启动, 命令行参数: {args}");
                }
                catch (Exception ex)
                {
                    Logger.Log($"VideoControl: 启动FFmpeg进程失败: {ex.Message}");
                    throw;
                }
            }
        }

        /// <summary>
        /// 停止 FFmpeg 进程与读取任务，并尽量清理与缓冲区相关状态。
        /// - 该方法是幂等的（可多次调用且安全）。
        /// </summary>
        private void StopFfmpegProcess()
        {
            lock (_procLock)
            {
                try
                {
                    // 取消读取任务
                    if (_readCts != null)
                    {
                        try
                        {
                            _readCts.Cancel();
                        }
                        catch { }

                        try { _readTask?.Wait(500); } catch { /* 忽略等待超时 */ }
                        _readTask = null;

                        try { _readCts.Dispose(); } catch { }
                        _readCts = null;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"VideoControl: 停止读取任务时出现异常: {ex.Message}");
                }

                try
                {
                    // 停止并释放 FFmpeg 进程
                    if (_ffmpegProc != null)
                    {
                        try
                        {
                            if (!_ffmpegProc.HasExited)
                            {
                                _ffmpegProc.Kill();
                                _ffmpegProc.WaitForExit(500);
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"VideoControl: 终止FFmpeg进程时发生异常: {ex.Message}");
                        }

                        try { _ffmpegProc.Dispose(); } catch { }
                        _ffmpegProc = null;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"VideoControl: 停止FFmpeg进程时出现异常: {ex.Message}");
                }
                finally
                {
                    // 清理缓冲就绪标志，防止旧数据遗留
                    lock (_bufferLocks[0]) { _bufferReady[0] = false; }
                    lock (_bufferLocks[1]) { _bufferReady[1] = false; }

                    // 清空缓冲索引以保证下一次启动从干净状态开始
                    _currentReadBuffer = 0;
                    _currentDisplayBuffer = 1;
                }
            }
        }

        #endregion

        #region 读取循环（后台任务）

        /// <summary>
        /// 后台任务：从 stdout 流读取 rawvideo 帧并填充到双缓冲区。
        /// - 使用异步读并根据 TargetFps 做简单的限速（非精确时钟）。
        /// - 遇到流结束时会调用 HandleFfmpegEnded() 处理循环/结束逻辑。
        /// 
        /// 重要：在本循环顶部检测 _isPaused，当 paused 时不再读取数据（await Task.Delay）
        /// 从而使得 FFmpeg 在 stdout 管道被填满时阻塞，实现真正的“暂停解码”。
        /// </summary>
        private async Task ReadFramesLoop(Stream stdout, CancellationToken ct)
        {
            int bpp = _useRGBA ? 4 : 3;
            int frameSize = _videoWidth * _videoHeight * bpp;

            // 预分配两个缓冲区
            for (int i = 0; i < _frameBuffers.Length; i++)
            {
                _frameBuffers[i] = new byte[frameSize];
            }

            int totalFramesRead = 0;
            bool firstFrame = true;
            Stopwatch frameTimer = new Stopwatch();
            frameTimer.Start();

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // ============ 新增：暂停检查（如果 paused，则等待，不读取 stdout） ============
                    // 这里使用异步等待（Task.Delay）以避免阻塞线程在 lock/Monitor 上
                    while (_isPaused && !ct.IsCancellationRequested)
                    {
                        // 当 paused 时尽量不读取 stdout，等待 50ms 再检查
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }
                    // ==========================================================================

                    // 选择要写入的缓冲区（轮询）
                    int bufferToFill = _currentReadBuffer;

                    // 如果目标缓冲区正在被主线程使用/未消费，则等待一小段时间尝试切换缓冲区
                    int waitCount = 0;
                    while (_bufferReady[bufferToFill] && waitCount < 10)
                    {
                        await Task.Delay(1, ct).ConfigureAwait(false);
                        waitCount++;
                        bufferToFill = (bufferToFill + 1) % _frameBuffers.Length;
                    }

                    // 如果两个缓冲区都忙：跳过当前帧的读取（从流中丢弃 frameSize 字节）
                    if (_bufferReady[bufferToFill])
                    {
                        int skipped = 0;
                        byte[] tempBuffer = new byte[4096];
                        while (skipped < frameSize)
                        {
                            int toRead = Math.Min(tempBuffer.Length, frameSize - skipped);
                            int r = await stdout.ReadAsync(tempBuffer, 0, toRead, ct).ConfigureAwait(false);
                            if (r == 0)
                            {
                                if (!ct.IsCancellationRequested) HandleFfmpegEnded();
                                return;
                            }
                            skipped += r;
                        }
                        _framesDecoded++;
                        continue;
                    }

                    // 正常读取一帧完整数据
                    int got = 0;
                    while (got < frameSize)
                    {
                        int r = await stdout.ReadAsync(_frameBuffers[bufferToFill], got,
                            frameSize - got, ct).ConfigureAwait(false);
                        if (r == 0)
                        {
                            if (!ct.IsCancellationRequested)
                            {
                                Logger.Log("VideoControl: 视频流结束");
                                HandleFfmpegEnded();
                            }
                            return;
                        }
                        got += r;
                    }

                    // 标记缓冲区就绪（主线程会在 Update() 中取走）
                    lock (_bufferLocks[bufferToFill])
                    {
                        _bufferReady[bufferToFill] = true;
                    }

                    totalFramesRead++;
                    _framesDecoded++;
                    _currentReadBuffer = (bufferToFill + 1) % _frameBuffers.Length;

                    if (firstFrame)
                    {
                        Logger.Log($"VideoControl: 第一帧已接收 (总帧: {totalFramesRead})");
                        firstFrame = false;
                    }

                    // 简单的帧率控制：如果解码过快，等待剩余时间
                    double targetFrameTime = 1000.0 / Math.Max(1, TargetFps);
                    double elapsed = frameTimer.Elapsed.TotalMilliseconds;
                    if (elapsed < targetFrameTime)
                    {
                        int waitTime = (int)(targetFrameTime - elapsed);
                        try { await Task.Delay(waitTime, ct).ConfigureAwait(false); } catch (OperationCanceledException) { /* ignore */ }
                    }
                    frameTimer.Restart();
                }
            }
            catch (OperationCanceledException)
            {
                Logger.Log("VideoControl: 帧读取循环被取消");
            }
            catch (Exception ex)
            {
                Logger.Log($"VideoControl: 读取帧循环出现异常: {ex}");
            }
            finally
            {
                frameTimer.Stop();
                Logger.Log($"VideoControl: 读取循环结束，总共读取 {totalFramesRead} 帧");
            }
        }

        #endregion

        #region 播放结束处理（Loop / LoopCount）

        /// <summary>
        /// 处理 FFmpeg 流结束的逻辑：
        /// - LoopMode.Once：触发 PlaybackEnded，并设置 _isPlaying=false
        /// - LoopMode.Loop：尝试自动重启播放
        /// - LoopMode.LoopCount：递减剩余计数，若仍有剩余则重启，否则结束并触发 PlaybackEnded
        /// 注意：此方法可能在后台线程调用，重启进程通过 Task.Run 调用 StartFfmpegProcess 以避免死锁。
        /// </summary>
        private void HandleFfmpegEnded()
        {
            Logger.Log($"VideoControl: 视频播放结束，循环模式: {_loopMode}");

            if (_loopMode == LoopMode.Once)
            {
                _isPlaying = false;
                try { PlaybackEnded?.Invoke(this, EventArgs.Empty); } catch { }
            }
            else if (_loopMode == LoopMode.Loop)
            {
                // 无限循环：立刻重启 FFmpeg（在新任务中启动以避免阻塞当前读取线程）
                Task.Run(() =>
                {
                    try
                    {
                        if (_isDisposed) return;
                        string exec = FFmpegHelper.GetPlatformFFmpegPath();
                        if (string.IsNullOrEmpty(exec)) { Logger.Log("VideoControl: 重启时未找到 ffmpeg"); return; }
                        StartFfmpegProcess(exec, 0);
                        Logger.Log("VideoControl: Loop 模式 - 已重启播放");
                    }
                    catch (Exception ex)
                    {
                        Logger.Log("VideoControl: Loop 模式 - 重启播放失败: " + ex.Message);
                        _isPlaying = false;
                        try { PlaybackEnded?.Invoke(this, EventArgs.Empty); } catch { }
                    }
                });
            }
            else if (_loopMode == LoopMode.LoopCount)
            {
                // 如果有剩余计数则重启，否则结束并触发回调
                _loopCountRemaining = Math.Max(0, _loopCountRemaining - 1);
                Logger.Log($"VideoControl: LoopCount 模式 - 剩余次数: {_loopCountRemaining}");

                if (_loopCountRemaining > 0)
                {
                    Task.Run(() =>
                    {
                        try
                        {
                            if (_isDisposed) return;
                            string exec = FFmpegHelper.GetPlatformFFmpegPath();
                            if (string.IsNullOrEmpty(exec)) { Logger.Log("VideoControl: 重启时未找到 ffmpeg"); return; }
                            StartFfmpegProcess(exec, 0);
                            Logger.Log("VideoControl: LoopCount 模式 - 已重启播放");
                        }
                        catch (Exception ex)
                        {
                            Logger.Log("VideoControl: LoopCount 模式 - 重启失败: " + ex.Message);
                            _isPlaying = false;
                            try { PlaybackEnded?.Invoke(this, EventArgs.Empty); } catch { }
                        }
                    });
                }
                else
                {
                    _isPlaying = false;
                    try { PlaybackEnded?.Invoke(this, EventArgs.Empty); } catch { }
                }
            }
        }

        #endregion

        #region 更新、性能统计与渲染

        /// <summary>
        /// 更新性能统计（每 2 秒采样一次）
        /// </summary>
        private void UpdatePerformanceStats()
        {
            if (_perfTimer.Elapsed.TotalSeconds >= 2.0)
            {
                FramesPerSecond = _framesDisplayed / 2;
                DecodeFramesPerSecond = _framesDecoded / 2;

                if (FramesPerSecond < TargetFps * 0.5)
                {
                    Logger.Log($"VideoControl: 性能警告 - 显示: {FramesPerSecond}FPS, 解码: {DecodeFramesPerSecond}FPS, 目标: {TargetFps}FPS");
                }

                _framesDisplayed = 0;
                _framesDecoded = 0;
                _perfTimer.Restart();
            }
        }

        /// <summary>
        /// Update()：应在主线程调用（通常在游戏的 Update 循环中）
        /// - 将后台读取任务已准备好的缓冲区上传到 GPU（Texture2D.SetData）
        /// - 负责处理缓冲区就绪标志
        /// </summary>
        public void Update()
        {
            if (_isDisposed || _isPaused) return;

            UpdatePerformanceStats();

            // 确保纹理存在（可能因为创建失败被置为 null）
            if (!_textureCreated && _videoTexture == null)
            {
                CreateTextureImmediately();
                if (_videoTexture == null) return;
            }

            // 查找可用的帧缓冲（优先使用非当前显示缓冲区）
            int bufferToDisplay = -1;
            for (int i = 0; i < _frameBuffers.Length; i++)
            {
                int checkIndex = (_currentDisplayBuffer + 1 + i) % _frameBuffers.Length;
                lock (_bufferLocks[checkIndex])
                {
                    if (_bufferReady[checkIndex])
                    {
                        bufferToDisplay = checkIndex;
                        // 主线程获取数据，标记为已消费
                        _bufferReady[checkIndex] = false;
                        break;
                    }
                }
            }

            if (bufferToDisplay == -1)
            {
                _consecutiveNoFrames++;
                if (_consecutiveNoFrames > MAX_CONSECUTIVE_NO_FRAMES)
                {
                    // 长时间无新帧，周期性记录调试信息（避免频繁日志）
                    if (_consecutiveNoFrames % 30 == 0)
                    {
                        Logger.Log($"VideoControl: 持续无可用帧，计数: {_consecutiveNoFrames}");
                    }
                }
                return;
            }

            // 有新帧可以上传
            _consecutiveNoFrames = 0;
            _currentDisplayBuffer = bufferToDisplay;
            _framesDisplayed++;

            try
            {
                // 将缓冲区数据上传到 GPU（主线程）
                _videoTexture.SetData(_frameBuffers[bufferToDisplay]);
            }
            catch (Exception ex)
            {
                // 上传失败：可能是纹理已处于无效状态（例如 GraphicsDevice 重建）
                Logger.Log($"VideoControl: 上传帧到纹理失败: {ex}");
                _textureCreated = false;
            }
        }

        /// <summary>
        /// Draw()：在 SpriteBatch.Begin/End 之间调用，绘制当前纹理。
        /// - 如果 UseAspectFitFullscreen=true，则按等比方式在 dest 矩形中居中显示。
        /// </summary>
        public void Draw(SpriteBatch sb, Rectangle dest)
        {
            if (sb == null || _videoTexture == null) return;

            Rectangle drawRect = UseAspectFitFullscreen
                ? CalculateAspectFitRect(dest, _videoTexture.Width, _videoTexture.Height)
                : dest;

            sb.Draw(_videoTexture, drawRect, Color.White);
        }

        /// <summary>
        /// 计算等比缩放并居中显示的矩形（Aspect Fit）
        /// </summary>
        private Rectangle CalculateAspectFitRect(Rectangle container, int contentWidth, int contentHeight)
        {
            if (contentWidth == 0 || contentHeight == 0) return container;

            float containerRatio = container.Width / (float)container.Height;
            float contentRatio = contentWidth / (float)contentHeight;

            int targetWidth, targetHeight;
            if (contentRatio > containerRatio)
            {
                targetWidth = container.Width;
                targetHeight = (int)(container.Width / contentRatio);
            }
            else
            {
                targetHeight = container.Height;
                targetWidth = (int)(container.Height * contentRatio);
            }

            int offsetX = container.X + (container.Width - targetWidth) / 2;
            int offsetY = container.Y + (container.Height - targetHeight) / 2;
            return new Rectangle(offsetX, offsetY, targetWidth, targetHeight);
        }

        #endregion

        #region 播放控制：暂停 / 恢复 / 停止 / 叠加暂停处理

        /// <summary>
        /// 暂停播放（重要：后台读取循环将停止读取 stdout，从而让 ffmpeg 管道阻塞，实现真正暂停）
        /// </summary>
        public void Pause()
        {
            if (_isDisposed) return;
            if (_isPaused) return;

            _isPaused = true;
            Logger.Log("VideoControl: 已暂停 (读取循环将停止读取数据)");
        }

        /// <summary>
        /// 恢复播放（清空滞留的缓冲区标志以避免瞬间消费大量旧帧）
        /// </summary>
        public void Resume()
        {
            if (_isDisposed) return;
            if (!_isPaused) return;

            // 清空就绪标志以防止恢复时一次性消费大量滞留帧
            lock (_bufferLocks[0]) { _bufferReady[0] = false; }
            lock (_bufferLocks[1]) { _bufferReady[1] = false; }

            // 将读/显示索引回到安全初始状态（可选）
            _currentReadBuffer = 0;
            _currentDisplayBuffer = 1;

            _isPaused = false;
            Logger.Log("VideoControl: 已恢复播放并清空滞留帧缓存");
        }

        public void Stop()
        {
            if (_isDisposed) return;
            StopFfmpegProcess();
            _isPlaying = false;
            try { PlaybackEnded?.Invoke(this, EventArgs.Empty); } catch { }
            Logger.Log("VideoControl: 已停止播放并触发结束事件");
        }

        public void TogglePlayPause()
        {
            if (_isPaused) Resume();
            else Pause();
        }

        /// <summary>
        /// 当有覆盖层打开/关闭时调用，用于自动暂停/恢复视频播放（例如选项窗口打开时暂停）
        /// </summary>
        public void SetOverlayOpen(bool open)
        {
            if (_isDisposed) return;
            if (open)
            {
                if (!_isPaused)
                {
                    _wasPlayingBeforeOverlay = true;
                    Pause();
                    _pausedByOverlay = true;
                    OverlayPauseChanged?.Invoke(this, true);
                    Logger.Log("VideoControl: 由于叠加层打开而暂停播放");
                }
            }
            else
            {
                if (_pausedByOverlay)
                {
                    if (_wasPlayingBeforeOverlay) Resume();
                    _pausedByOverlay = false;
                    OverlayPauseChanged?.Invoke(this, false);
                    Logger.Log("VideoControl: 叠加层关闭，恢复之前的播放状态");
                }
            }
        }

        #endregion

        #region 释放

        /// <summary>
        /// 释放资源：停止进程、释放纹理、清理缓冲区
        /// </summary>
        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            Logger.Log("VideoControl: 开始释放资源");

            StopFfmpegProcess();

            try { _videoTexture?.Dispose(); } catch { }
            _videoTexture = null;
            _textureCreated = false;

            for (int i = 0; i < _frameBuffers.Length; i++)
            {
                _frameBuffers[i] = null;
            }

            try { _perfTimer.Stop(); } catch { }

            Logger.Log("VideoControl: 资源释放完成");
        }

        #endregion
    }
}
