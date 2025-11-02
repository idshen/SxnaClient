using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ClientCore;
using ClientCore.Extensions;
using ClientGUI;
using ClientUpdater;
using DTAClient.Domain.Multiplayer;
using DTAClient.Domain.Multiplayer.CnCNet;
using DTAClient.Online;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Rampastring.Tools;
using Rampastring.XNAUI;
using DTAClient.DXGUI.Expand;

namespace DTAClient.DXGUI.Generic
{
    /// <summary>
    /// 游戏加载屏幕  
    /// - 负责初始化更新器、加载地图  
    /// - 播放加载视频（失败时退回静态背景）  
    /// - 所有准备完成后进入主菜单
    /// </summary>
    public class LoadingScreen : XNAWindow
    {
        private readonly WindowManager _windowManager;
        private readonly CnCNetManager cncnetManager;
        private readonly IServiceProvider serviceProvider;
        private readonly MapLoader mapLoader;
        private readonly Random random;

        private static readonly object locker = new object();

        private bool visibleSpriteCursor;
        private bool _videoFinished;
        private bool _finishedCalled;

        private Task updaterInitTask;
        private Task mapLoadTask;

        private List<string> randomTextures;
        private VideoControl _videoControl;
        private SpriteBatch spriteBatch;

        // 添加最小显示时间字段
        private DateTime _loadStartTime;
        private readonly TimeSpan _minimumDisplayTime = TimeSpan.FromSeconds(2);
        private bool _minDisplayTimeReached = false;

        public LoadingScreen(
            CnCNetManager cncnetManager,
            WindowManager windowManager,
            IServiceProvider serviceProvider,
            MapLoader mapLoader,
            Random random
        ) : base(windowManager)
        {
            this.cncnetManager = cncnetManager;
            this._windowManager = windowManager;
            this.serviceProvider = serviceProvider;
            this.mapLoader = mapLoader;
            this.random = random;
        }

        public override void Initialize()
        {
            ClientRectangle = new Rectangle(0, 0, 800, 600);
            Name = "LoadingScreen";

            base.Initialize();
            CenterOnParent();

            spriteBatch = new SpriteBatch(_windowManager.GraphicsDevice);

            // 记录加载开始时间
            _loadStartTime = DateTime.Now;

            // 启动最小显示时间检查
            Task.Run(async () =>
            {
                await Task.Delay(_minimumDisplayTime);
                _minDisplayTimeReached = true;
                Logger.Log("LoadingScreen: 最小显示时间已到达");
            });

            // 初始化更新器（非 Mod 模式下）
            if (!ClientConfiguration.Instance.ModMode)
                updaterInitTask = Task.Run(InitUpdater);

            // 异步加载地图
            mapLoadTask = mapLoader.LoadMapsAsync();

            // 隐藏系统光标
            if (Cursor.Visible)
            {
                Cursor.Visible = false;
                visibleSpriteCursor = true;
            }

            InitLoadingMedia();
        }

        private void InitLoadingMedia()
        {
            try
            {
                // 获取配置
                bool enableVideo = VideoConfigHelper.GetBool("LoadingScreen", "Enabled", false);
                string folderName = VideoConfigHelper.GetString("LoadingScreen", "VideoFolder", "loading");
                string mediaFolder = VideoConfigHelper.ResolveMediaFolder(folderName);

                // 列出所有媒体文件
                var videoFiles = Directory.Exists(mediaFolder)
                    ? Directory.GetFiles(mediaFolder, "loading_*.mp4")
                    : Array.Empty<string>();

                var imageFiles = Directory.Exists(mediaFolder)
                    ? Directory.GetFiles(mediaFolder, "loading_*.png")
                        .Concat(Directory.GetFiles(mediaFolder, "loading_*.jpg"))
                        .ToArray()
                    : Array.Empty<string>();

                if (enableVideo && videoFiles.Length > 0)
                {
                    // 随机选取视频
                    string selectedVideo = videoFiles[random.Next(videoFiles.Length)];
                    var loopModeStr = VideoConfigHelper.GetString("LoadingScreen", "LoopMode", "Once");
                    int loopCount = VideoConfigHelper.GetInt("LoadingScreen", "LoopCount", 1);
                    int width = VideoConfigHelper.GetInt("LoadingScreen", "TargetWidth", 1280);
                    int height = VideoConfigHelper.GetInt("LoadingScreen", "TargetHeight", 800);
                    int fps = VideoConfigHelper.GetInt("LoadingScreen", "TargetFps", 30);
                    bool aspect = VideoConfigHelper.GetBool("LoadingScreen", "UseAspectFitFullscreen", true);

                    _videoControl = new VideoControl(_windowManager.GraphicsDevice, selectedVideo)
                    {
                        PlaybackLoopMode = Enum.TryParse(loopModeStr, true, out VideoControl.LoopMode mode)
                            ? mode : VideoControl.LoopMode.Once,
                        LoopCountValue = loopCount,
                        TargetFps = fps,
                        TargetWidth = width,
                        TargetHeight = height,
                        UseAspectFitFullscreen = aspect
                    };

                    _videoControl.PlaybackEnded += (s, e) => MarkVideoFinished();

                    Task.Run(() =>
                    {
                        try
                        {
                            _videoControl.InitializeAndPlay();
                            Task.Delay(500).Wait();
                        }
                        catch (Exception ex)
                        {
                            Logger.Log($"LoadingScreen: 视频初始化失败: {ex.Message}");
                            MarkVideoFinished();
                        }
                    });
                }
                else if (imageFiles.Length > 0)
                {
                    // 随机选取静态图
                    string selectedImage = imageFiles[random.Next(imageFiles.Length)];
                    BackgroundTexture = AssetLoader.LoadTexture(selectedImage);
                    Logger.Log($"LoadingScreen: 使用静态图 {Path.GetFileName(selectedImage)}");
                    _videoFinished = true; // 不使用视频，直接视为完成
                }
                else
                {
                    Logger.Log("LoadingScreen: 未找到加载素材，将使用默认背景。");
                    _videoFinished = true;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"LoadingScreen: 初始化媒体失败: {ex.Message}");
                _videoFinished = true;
            }
        }

        private void InitUpdater()
        {
            Updater.OnLocalFileVersionsChecked += LogGameClientVersion;
            Updater.CheckLocalFileVersions();
        }

        private void LogGameClientVersion()
        {
            Logger.Log($"游戏客户端版本: {ClientConfiguration.Instance.LocalGame} {Updater.GameVersion}");
            Updater.OnLocalFileVersionsChecked -= LogGameClientVersion;
        }

        private void MarkVideoFinished()
        {
            lock (locker)
            {
                if (!_videoFinished)
                {
                    _videoFinished = true;
                    // Logger.Log("LoadingScreen: 视频播放标记完成"); // ✅可删：调试期使用
                }
            }
        }

        private void EnsureFinishOnce()
        {
            if (_finishedCalled) return;
            _finishedCalled = true;
            Finish();
        }

        private async void ReleaseVideoSafelyAsync()
        {
            await Task.Delay(1000);
            try
            {
                _videoControl?.Stop();
                _videoControl?.Dispose();
                _videoControl = null;
            }
            catch (Exception ex)
            {
                Logger.Log($"LoadingScreen: 释放视频资源时出错: {ex.Message}");
            }
        }

        private void Finish()
        {
            ProgramConstants.GAME_VERSION = ClientConfiguration.Instance.ModMode
                ? "N/A" : Updater.GameVersion;

            ReleaseVideoSafelyAsync();

            var mainMenu = serviceProvider.GetService<MainMenu>();
            WindowManager.AddAndInitializeControl(mainMenu);
            mainMenu.PostInit();

            if (UserINISettings.Instance.AutomaticCnCNetLogin &&
                NameValidator.IsNameValid(ProgramConstants.PLAYERNAME) == null)
            {
                cncnetManager.Connect();
            }

            if (!UserINISettings.Instance.PrivacyPolicyAccepted)
            {
                WindowManager.AddAndInitializeControl(new PrivacyNotification(WindowManager));
            }

            WindowManager.RemoveControl(this);

            Cursor.Visible = visibleSpriteCursor;

            Logger.Log("LoadingScreen: 加载完成，进入主菜单"); // ✅保留：关键状态节点
        }

        protected override void GetINIAttributes(IniFile iniFile)
        {
            base.GetINIAttributes(iniFile);

            randomTextures = iniFile
                .GetStringListValue(Name, "RandomBackgroundTextures", string.Empty)
                .ToList();

            if (randomTextures.Count > 0)
            {
                BackgroundTexture = AssetLoader.LoadTexture(
                    randomTextures[random.Next(randomTextures.Count)]);
            }
        }

        public override void Update(GameTime gameTime)
        {
            base.Update(gameTime);

            try
            {
                _videoControl?.Update();
            }
            catch
            {
                MarkVideoFinished(); // ✅ 不记录重复错误日志
            }

            bool updaterReady = updaterInitTask == null || updaterInitTask.IsCompleted;
            bool mapsReady = mapLoadTask != null && mapLoadTask.IsCompleted;

            // Logger.Log($"LoadingScreen: 等待视频完成 - 更新器: {updaterReady}, 地图: {mapsReady}, 视频: {_videoFinished}, 最小时间: {_minDisplayTimeReached}");
            // ✅可删：调试阶段临时日志

            // 修改条件：增加最小显示时间检查
            if (updaterReady && mapsReady && _videoFinished && _minDisplayTimeReached)
            {
                Logger.Log("LoadingScreen: 所有条件完成，进入主菜单"); // ✅保留
                EnsureFinishOnce();
            }
        }

        public override void Draw(GameTime gameTime)
        {
            try
            {
                if (_videoControl != null && _videoControl.VideoTexture != null && !_videoFinished)
                {
                    // 绘制视频
                    Texture2D videoTexture = _videoControl.VideoTexture;
                    DrawScaledTexture(videoTexture);
                }
                else if (BackgroundTexture != null)
                {
                    // 绘制静态图片，使用同样的等比例缩放居中逻辑
                    DrawScaledTexture(BackgroundTexture);
                }
                else
                {
                    base.Draw(gameTime);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"LoadingScreen: 绘制时出错: {ex.Message}"); // ✅保留：关键异常
                base.Draw(gameTime); // 出错时回退到默认绘制
            }
        }

        /// <summary>
        /// 等比例缩放并居中绘制纹理
        /// </summary>
        /// <param name="texture">要绘制的纹理</param>
        private void DrawScaledTexture(Texture2D texture)
        {
            int texWidth = texture.Width;
            int texHeight = texture.Height;
            int screenWidth = ClientRectangle.Width;
            int screenHeight = ClientRectangle.Height;

            // 计算等比例缩放的尺寸
            float scale = Math.Min((float)screenWidth / texWidth, (float)screenHeight / texHeight);
            int newWidth = (int)(texWidth * scale);
            int newHeight = (int)(texHeight * scale);
            
            // 计算居中位置
            int posX = (screenWidth - newWidth) / 2;
            int posY = (screenHeight - newHeight) / 2;
            
            var destRect = new Rectangle(posX, posY, newWidth, newHeight);

            spriteBatch.Begin(SpriteSortMode.Immediate, BlendState.Opaque);
            spriteBatch.Draw(texture, destRect, Color.White);
            spriteBatch.End();
        }
    }
}