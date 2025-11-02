using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClientCore;
using ClientCore.Enums;
using ClientGUI;
using DTAClient.Domain;
using DTAClient.Domain.Multiplayer.CnCNet;
using DTAClient.DXGUI.Multiplayer;
using DTAClient.DXGUI.Multiplayer.CnCNet;
using DTAClient.DXGUI.Multiplayer.GameLobby;
using DTAClient.Online;
using ClientCore.Extensions;

using ClientUpdater;

using DTAClient.Domain.Multiplayer;
using DTAClient.DXGUI.Campaign;

using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Media;
using Rampastring.Tools;
using Rampastring.XNAUI;
using Rampastring.XNAUI.XNAControls;
using Microsoft.Xna.Framework.Graphics;
using DTAClient.DXGUI.Expand;

namespace DTAClient.DXGUI.Generic
{
    /// <summary>
    /// 主菜单（修正版）
    /// - 已用中文注释
    /// - 已实现 ISwitchable 所需方法
    /// - 增加子窗口打开时暂停主菜单音乐/视频并用序号记录的机制
    /// - 消除了重复方法定义与歧义引用
    /// </summary>
    class MainMenu : XNAWindow, ISwitchable
    {
        #region 字段 / 成员变量

        private const float MEDIA_PLAYER_VOLUME_FADE_STEP = 0.01f;
        private const float MEDIA_PLAYER_VOLUME_EXIT_FADE_STEP = 0.025f;

        private VideoControl _bgVideoControl;
        private SpriteBatch _bgSpriteBatch;
        private bool _bgVideoFailed = false;
        private bool _bgVideoInitialized = false;
        private bool _bgVideoPreviewAvailable = false;

        private XNALabel lblCnCNetPlayerCount;
        private XNALinkLabel lblUpdateStatus;
        private XNALinkLabel lblVersion;

        private CnCNetLobby cncnetLobby;
        private SkirmishLobby skirmishLobby;
        private LANLobby lanLobby;
        private CnCNetManager connectionManager;
        private OptionsWindow optionsWindow;
        private DiscordHandler discordHandler;
        private TopBar topBar;
        private CnCNetGameLoadingLobby cnCNetGameLoadingLobby;
        private CnCNetGameLobby cnCNetGameLobby;
        private PrivateMessagingPanel privateMessagingPanel;
        private PrivateMessagingWindow privateMessagingWindow;
        private GameInProgressWindow gameInProgressWindow;
        private MapLoader mapLoader;
        private CampaignSelector campaignSelector;
        private GameLoadingWindow gameLoadingWindow;
        private StatisticsWindow statisticsWindow;
        private UpdateQueryWindow updateQueryWindow;
        private ManualUpdateQueryWindow manualUpdateQueryWindow;
        private UpdateWindow updateWindow;
        private ExtrasWindow extrasWindow;

        private XNAMessageBox firstRunMessageBox;

        private bool _updateInProgress;
        private bool UpdateInProgress
        {
            get { return _updateInProgress; }
            set
            {
                _updateInProgress = value;
                topBar.SetSwitchButtonsClickable(!_updateInProgress);
                topBar.SetOptionsButtonClickable(!_updateInProgress);
                SetButtonHotkeys(!_updateInProgress);
            }
        }

        private bool customComponentDialogQueued = false;

        private DateTime lastUpdateCheckTime;

        private Song themeSong;

        private static readonly object locker = new object();

        private bool isMusicFading = false;

        private readonly bool isMediaPlayerAvailable;

        private CancellationTokenSource cncnetPlayerCountCancellationSource;

        // 按钮
        private XNAClientButton btnNewCampaign;
        private XNAClientButton btnLoadGame;
        private XNAClientButton btnSkirmish;
        private XNAClientButton btnCnCNet;
        private XNAClientButton btnLan;
        private XNAClientButton btnOptions;
        private XNAClientButton btnMapEditor;
        private XNAClientButton btnStatistics;
        private XNAClientButton btnCredits;
        private XNAClientButton btnExtras;

        #endregion

        #region 新增：Overlay Pause Stack（子窗口暂停堆栈）

        /// <summary>
        /// 记录打开的 overlay 窗口标识（按打开顺序追加）
        /// 当从 0 -> 1 时触发真正的 Pause（暂停音乐、视频叠加）
        /// 当回到 0 时触发恢复
        /// 设计权衡：ResumeFromOverlay 会移除匹配条目（非严格 LIFO），以容错窗口以非 LIFO 顺序关闭的可能性。
        /// 如需严格 LIFO 恢复，可改为只移除最后一个元素。
        /// </summary>
        private readonly List<string> _overlayPauseList = new List<string>();
        private bool _wasMusicPlayingBeforeOverlay = false;

        #endregion

        #region 构造函数

        public MainMenu(
            WindowManager windowManager,
            SkirmishLobby skirmishLobby,
            LANLobby lanLobby,
            TopBar topBar,
            OptionsWindow optionsWindow,
            CnCNetLobby cncnetLobby,
            CnCNetManager connectionManager,
            DiscordHandler discordHandler,
            CnCNetGameLoadingLobby cnCNetGameLoadingLobby,
            CnCNetGameLobby cnCNetGameLobby,
            PrivateMessagingPanel privateMessagingPanel,
            PrivateMessagingWindow privateMessagingWindow,
            GameInProgressWindow gameInProgressWindow,
            MapLoader mapLoader,
            CampaignSelector campaignSelector,
            GameLoadingWindow gameLoadingWindow,
            StatisticsWindow statisticsWindow,
            UpdateQueryWindow updateQueryWindow,
            ManualUpdateQueryWindow manualUpdateQueryWindow,
            UpdateWindow updateWindow,
            ExtrasWindow extrasWindow
        ) : base(windowManager)
        {
            this.lanLobby = lanLobby;
            this.topBar = topBar;
            this.connectionManager = connectionManager;
            this.optionsWindow = optionsWindow;
            this.cncnetLobby = cncnetLobby;
            this.discordHandler = discordHandler;
            this.skirmishLobby = skirmishLobby;
            this.cnCNetGameLoadingLobby = cnCNetGameLoadingLobby;
            this.cnCNetGameLobby = cnCNetGameLobby;
            this.privateMessagingPanel = privateMessagingPanel;
            this.privateMessagingWindow = privateMessagingWindow;
            this.gameInProgressWindow = gameInProgressWindow;
            this.mapLoader = mapLoader;
            this.campaignSelector = campaignSelector;
            this.gameLoadingWindow = gameLoadingWindow;
            this.statisticsWindow = statisticsWindow;
            this.updateQueryWindow = updateQueryWindow;
            this.manualUpdateQueryWindow = manualUpdateQueryWindow;
            this.updateWindow = updateWindow;
            this.extrasWindow = extrasWindow;

            this.cncnetLobby.UpdateCheck += CncnetLobby_UpdateCheck;

            // 检测 MediaPlayer 是否可用（平台/运行时可能不支持）
            isMediaPlayerAvailable = IsMediaPlayerAvailable();
        }

        #endregion

        #region Initialize（初始化，保留并优化）

        public override void Initialize()
        {
            topBar.SetSecondarySwitch(cncnetLobby);
            GameProcessLogic.GameProcessExited += SharedUILogic_GameProcessExited;

            Name = nameof(MainMenu);

            BackgroundTexture = AssetLoader.LoadTexture("MainMenu/mainmenubg.png");
            ClientRectangle = new Rectangle(0, 0, BackgroundTexture.Width, BackgroundTexture.Height);

            InitializeBackgroundVideo();

            WindowManager.CenterControlOnScreen(this);

            // --- 按钮初始化（尽量保持与原 ini/外部配置兼容） ---
            btnNewCampaign = new XNAClientButton(WindowManager) { Name = nameof(btnNewCampaign) };
            btnNewCampaign.IdleTexture = AssetLoader.LoadTexture("MainMenu/campaign.png");
            btnNewCampaign.HoverTexture = AssetLoader.LoadTexture("MainMenu/campaign_c.png");
            btnNewCampaign.HoverSoundEffect = new EnhancedSoundEffect("MainMenu/button.wav");
            btnNewCampaign.LeftClick += BtnNewCampaign_LeftClick;

            btnLoadGame = new XNAClientButton(WindowManager) { Name = nameof(btnLoadGame) };
            btnLoadGame.IdleTexture = AssetLoader.LoadTexture("MainMenu/loadmission.png");
            btnLoadGame.HoverTexture = AssetLoader.LoadTexture("MainMenu/loadmission_c.png");
            btnLoadGame.HoverSoundEffect = new EnhancedSoundEffect("MainMenu/button.wav");
            btnLoadGame.LeftClick += BtnLoadGame_LeftClick;

            btnSkirmish = new XNAClientButton(WindowManager) { Name = nameof(btnSkirmish) };
            btnSkirmish.IdleTexture = AssetLoader.LoadTexture("MainMenu/skirmish.png");
            btnSkirmish.HoverTexture = AssetLoader.LoadTexture("MainMenu/skirmish_c.png");
            btnSkirmish.HoverSoundEffect = new EnhancedSoundEffect("MainMenu/button.wav");
            btnSkirmish.LeftClick += BtnSkirmish_LeftClick;

            btnCnCNet = new XNAClientButton(WindowManager) { Name = nameof(btnCnCNet) };
            btnCnCNet.IdleTexture = AssetLoader.LoadTexture("MainMenu/cncnet.png");
            btnCnCNet.HoverTexture = AssetLoader.LoadTexture("MainMenu/cncnet_c.png");
            btnCnCNet.HoverSoundEffect = new EnhancedSoundEffect("MainMenu/button.wav");
            btnCnCNet.LeftClick += BtnCnCNet_LeftClick;

            btnLan = new XNAClientButton(WindowManager) { Name = nameof(btnLan) };
            btnLan.IdleTexture = AssetLoader.LoadTexture("MainMenu/lan.png");
            btnLan.HoverTexture = AssetLoader.LoadTexture("MainMenu/lan_c.png");
            btnLan.HoverSoundEffect = new EnhancedSoundEffect("MainMenu/button.wav");
            btnLan.LeftClick += BtnLan_LeftClick;

            btnOptions = new XNAClientButton(WindowManager) { Name = nameof(btnOptions) };
            btnOptions.IdleTexture = AssetLoader.LoadTexture("MainMenu/options.png");
            btnOptions.HoverTexture = AssetLoader.LoadTexture("MainMenu/options_c.png");
            btnOptions.HoverSoundEffect = new EnhancedSoundEffect("MainMenu/button.wav");
            btnOptions.LeftClick += BtnOptions_LeftClick;

            btnMapEditor = new XNAClientButton(WindowManager) { Name = nameof(btnMapEditor) };
            btnMapEditor.IdleTexture = AssetLoader.LoadTexture("MainMenu/mapeditor.png");
            btnMapEditor.HoverTexture = AssetLoader.LoadTexture("MainMenu/mapeditor_c.png");
            btnMapEditor.HoverSoundEffect = new EnhancedSoundEffect("MainMenu/button.wav");
            btnMapEditor.LeftClick += BtnMapEditor_LeftClick;

            btnStatistics = new XNAClientButton(WindowManager) { Name = nameof(btnStatistics) };
            btnStatistics.IdleTexture = AssetLoader.LoadTexture("MainMenu/statistics.png");
            btnStatistics.HoverTexture = AssetLoader.LoadTexture("MainMenu/statistics_c.png");
            btnStatistics.HoverSoundEffect = new EnhancedSoundEffect("MainMenu/button.wav");
            btnStatistics.LeftClick += BtnStatistics_LeftClick;

            btnCredits = new XNAClientButton(WindowManager) { Name = nameof(btnCredits) };
            btnCredits.IdleTexture = AssetLoader.LoadTexture("MainMenu/credits.png");
            btnCredits.HoverTexture = AssetLoader.LoadTexture("MainMenu/credits_c.png");
            btnCredits.HoverSoundEffect = new EnhancedSoundEffect("MainMenu/button.wav");
            btnCredits.LeftClick += BtnCredits_LeftClick;

            btnExtras = new XNAClientButton(WindowManager) { Name = nameof(btnExtras) };
            btnExtras.IdleTexture = AssetLoader.LoadTexture("MainMenu/extras.png");
            btnExtras.HoverTexture = AssetLoader.LoadTexture("MainMenu/extras_c.png");
            btnExtras.HoverSoundEffect = new EnhancedSoundEffect("MainMenu/button.wav");
            btnExtras.LeftClick += BtnExtras_LeftClick;

            var btnExit = new XNAClientButton(WindowManager);
            btnExit.Name = nameof(btnExit);
            btnExit.IdleTexture = AssetLoader.LoadTexture("MainMenu/exitgame.png");
            btnExit.HoverTexture = AssetLoader.LoadTexture("MainMenu/exitgame_c.png");
            btnExit.HoverSoundEffect = new EnhancedSoundEffect("MainMenu/button.wav");
            btnExit.LeftClick += BtnExit_LeftClick;

            XNALabel lblCnCNetStatus = new XNALabel(WindowManager);
            lblCnCNetStatus.Text = "DTA players on CnCNet:".L10N("Client:Main:CnCNetOnlinePlayersCountText");
            lblCnCNetStatus.ClientRectangle = new Rectangle(12, 9, 0, 0);

            lblCnCNetPlayerCount = new XNALabel(WindowManager) { Name = nameof(lblCnCNetPlayerCount), Text = "-" };

            lblVersion = new XNALinkLabel(WindowManager);
            lblVersion.LeftClick += LblVersion_LeftClick;

            lblUpdateStatus = new XNALinkLabel(WindowManager);
            lblUpdateStatus.LeftClick += LblUpdateStatus_LeftClick;
            lblUpdateStatus.ClientRectangle = new Rectangle(0, 0, UIDesignConstants.BUTTON_WIDTH_160, 20);

            AddChild(btnNewCampaign);
            AddChild(btnLoadGame);
            AddChild(btnSkirmish);
            AddChild(btnCnCNet);
            AddChild(btnLan);
            AddChild(btnOptions);
            AddChild(btnMapEditor);
            AddChild(btnStatistics);
            AddChild(btnCredits);
            AddChild(btnExtras);
            AddChild(btnExit);
            AddChild(lblCnCNetStatus);
            AddChild(lblCnCNetPlayerCount);

            if (!ClientConfiguration.Instance.ModMode)
            {
                AddChild(lblVersion);
                AddChild(lblUpdateStatus);

                Updater.FileIdentifiersUpdated += Updater_FileIdentifiersUpdated;
                Updater.OnCustomComponentsOutdated += Updater_OnCustomComponentsOutdated;
            }

            base.Initialize(); // Read control attributes from INI

            lblVersion.Text = Updater.GameVersion;

            updateQueryWindow.UpdateDeclined += UpdateQueryWindow_UpdateDeclined;
            updateQueryWindow.UpdateAccepted += UpdateQueryWindow_UpdateAccepted;
            manualUpdateQueryWindow.Closed += ManualUpdateQueryWindow_Closed;

            updateWindow.UpdateCompleted += UpdateWindow_UpdateCompleted;
            updateWindow.UpdateCancelled += UpdateWindow_UpdateCancelled;
            updateWindow.UpdateFailed += UpdateWindow_UpdateFailed;

            ClientRectangle = new Rectangle((WindowManager.RenderResolutionX - Width) / 2,
                (WindowManager.RenderResolutionY - Height) / 2,
                Width, Height);

            CnCNetPlayerCountTask.CnCNetGameCountUpdated += CnCNetInfoController_CnCNetGameCountUpdated;
            cncnetPlayerCountCancellationSource = new CancellationTokenSource();
            CnCNetPlayerCountTask.InitializeService(cncnetPlayerCountCancellationSource);

            WindowManager.GameClosing += WindowManager_GameClosing;

            skirmishLobby.Exited += SkirmishLobby_Exited;
            lanLobby.Exited += LanLobby_Exited;
            optionsWindow.EnabledChanged += OptionsWindow_EnabledChanged;

            optionsWindow.OnForceUpdate += (s, e) => ForceUpdate();

            GameProcessLogic.GameProcessStarted += SharedUILogic_GameProcessStarted;
            GameProcessLogic.GameProcessStarting += SharedUILogic_GameProcessStarting;

            UserINISettings.Instance.SettingsSaved += SettingsSaved;

            Updater.Restart += Updater_Restart;

            SetButtonHotkeys(true);
        }

        #endregion

        #region 背景视频初始化（与 LoadingScreen / VideoControl 风格统一）

        private void InitializeBackgroundVideo()
        {
            try
            {
                bool enableVideo = VideoConfigHelper.GetBool("MainMenu", "Enabled", false);
                string folderName = VideoConfigHelper.GetString("MainMenu", "VideoFolder", "MainMenu");
                string mediaFolder = VideoConfigHelper.ResolveMediaFolder(folderName);

                if (!enableVideo)
                {
                    Logger.Log("MainMenu: 视频背景已禁用，使用静态图片。");
                    BackgroundTexture = AssetLoader.LoadTexture("MainMenu/mainmenubg.png");
                    _bgVideoFailed = true;
                    return;
                }

                string[] videoFiles = Directory.Exists(mediaFolder)
                    ? Directory.GetFiles(mediaFolder, "*.mp4")
                    : Array.Empty<string>();

                if (videoFiles.Length == 0)
                {
                    Logger.Log($"MainMenu: 未找到视频文件于 {mediaFolder}，使用静态背景。");
                    BackgroundTexture = AssetLoader.LoadTexture("MainMenu/mainmenubg.png");
                    _bgVideoFailed = true;
                    return;
                }
                
                string selectedVideo = videoFiles[0]; 

                _bgSpriteBatch = new SpriteBatch(WindowManager.GraphicsDevice);

                var loopModeStr = VideoConfigHelper.GetString("MainMenu", "LoopMode", "Loop");
                int loopCount = VideoConfigHelper.GetInt("MainMenu", "LoopCount", 0);
                int width = VideoConfigHelper.GetInt("MainMenu", "TargetWidth", 1280);
                int height = VideoConfigHelper.GetInt("MainMenu", "TargetHeight", 800);
                int fps = VideoConfigHelper.GetInt("MainMenu", "TargetFps", 15);
                bool aspect = VideoConfigHelper.GetBool("MainMenu", "UseAspectFitFullscreen", true);

                _bgVideoControl = new VideoControl(WindowManager.GraphicsDevice, selectedVideo)
                {
                    PlaybackLoopMode = Enum.TryParse(loopModeStr, true, out VideoControl.LoopMode mode)
                        ? mode : VideoControl.LoopMode.Loop,
                    LoopCountValue = loopCount,
                    TargetFps = fps,
                    TargetWidth = width,
                    TargetHeight = height,
                    UseAspectFitFullscreen = aspect
                };

                Task.Run(() =>
                {
                    try
                    {
                        _bgVideoControl.LoadFirstFrame();
                        _bgVideoPreviewAvailable = _bgVideoControl.VideoTexture != null;
                        Logger.Log(_bgVideoPreviewAvailable
                            ? $"MainMenu: 背景视频 {Path.GetFileName(selectedVideo)} 预览就绪"
                            : "MainMenu: 视频预览不可用，使用静态背景");
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"MainMenu: 初始化背景视频首帧预览失败: {ex}");
                        _bgVideoFailed = true;
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.Log($"MainMenu: 创建背景视频控制器失败: {ex}");
                _bgVideoFailed = true;
            }
        }

        #endregion

        #region Hotkeys

        private void SetButtonHotkeys(bool enableHotkeys)
        {
            if (!Initialized)
                return;

            if (enableHotkeys)
            {
                btnNewCampaign.HotKey = Keys.C;
                btnLoadGame.HotKey = Keys.L;
                btnSkirmish.HotKey = Keys.S;
                btnCnCNet.HotKey = Keys.M;
                btnLan.HotKey = Keys.N;
                btnOptions.HotKey = Keys.O;
                btnMapEditor.HotKey = Keys.E;
                btnStatistics.HotKey = Keys.T;
                btnCredits.HotKey = Keys.R;
                btnExtras.HotKey = Keys.X;
            }
            else
            {
                btnNewCampaign.HotKey = Keys.None;
                btnLoadGame.HotKey = Keys.None;
                btnSkirmish.HotKey = Keys.None;
                btnCnCNet.HotKey = Keys.None;
                btnLan.HotKey = Keys.None;
                btnOptions.HotKey = Keys.None;
                btnMapEditor.HotKey = Keys.None;
                btnStatistics.HotKey = Keys.None;
                btnCredits.HotKey = Keys.None;
                btnExtras.HotKey = Keys.None;
            }
        }

        #endregion

        #region Options 窗口事件（保留原逻辑并兼容 overlay pause）

        private void OptionsWindow_EnabledChanged(object sender, EventArgs e)
        {
            // 若 Options 窗口打开 -> 暂停视频；关闭 -> 恢复
            try
            {
                if (_bgVideoInitialized)
                {
                    _bgVideoControl?.SetOverlayOpen(optionsWindow.Enabled);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"MainMenu: 设置视频叠加层状态失败: {ex.Message}");
            }

            if (!optionsWindow.Enabled)
            {
                if (customComponentDialogQueued)
                    Updater_OnCustomComponentsOutdated();
            }
        }

        #endregion

        #region PostInit 与统一注册（RegisterOverlayAwareControl）

        public void PostInit()
        {
            foreach (XNAControl control in new XNAControl[]
            {
                statisticsWindow,
                skirmishLobby,
                cnCNetGameLoadingLobby,
                cnCNetGameLobby,
                cncnetLobby,
                lanLobby,
                campaignSelector,
                gameLoadingWindow,
                updateQueryWindow,
                manualUpdateQueryWindow,
                updateWindow,
                extrasWindow,
            })
                DarkeningPanel.AddAndInitializeWithControl(WindowManager, control);

            optionsWindow.SetTopBar(topBar);
            DarkeningPanel.AddAndInitializeWithControl(WindowManager, optionsWindow);
            WindowManager.AddAndInitializeControl(privateMessagingPanel);
            privateMessagingPanel.AddChild(privateMessagingWindow);
            topBar.SetTertiarySwitch(privateMessagingWindow);
            topBar.SetOptionsWindow(optionsWindow);
            WindowManager.AddAndInitializeControl(gameInProgressWindow);

            foreach (XNAControl control in new XNAControl[]
            {
                skirmishLobby,
                cnCNetGameLoadingLobby,
                cnCNetGameLobby,
                cncnetLobby,
                lanLobby,
                privateMessagingWindow,
                optionsWindow,
                campaignSelector,
                gameLoadingWindow,
                statisticsWindow,
                updateQueryWindow,
                manualUpdateQueryWindow,
                updateWindow,
                extrasWindow,
            })
                control.Disable();

            WindowManager.AddAndInitializeControl(topBar);
            topBar.AddPrimarySwitchable(this);

            RevertSwitchMainMenuMusicFormat();

            LoadThemeSong();

            PlayMusic();

            if (!ClientConfiguration.Instance.ModMode)
            {
                if (Updater.UpdateMirrors.Count < 1)
                {
                    lblUpdateStatus.Text = "No update download mirrors available.".L10N("Client:Main:NoUpdateMirrorsAvailable");
                    lblUpdateStatus.DrawUnderline = false;
                }
                else if (UserINISettings.Instance.CheckForUpdates)
                {
                    CheckForUpdates();
                }
                else
                {
                    lblUpdateStatus.Text = "Click to check for updates.".L10N("Client:Main:ClickToCheckUpdate");
                }
            }

            CheckRequiredFiles();
            CheckForbiddenFiles();
            CheckIfFirstRun();

            MainClientConstants.DisplayErrorAction = (title, error, exit) =>
            {
                new XNAMessageBox(WindowManager, title, error, XNAMessageBoxButtons.OK)
                {
                    OKClickedAction = _ =>
                    {
                        if (exit)
                            Environment.Exit(1);
                    },

                }.Show();
            };

            try
            {
                if (!_bgVideoFailed && !_bgVideoInitialized && _bgVideoControl != null)
                {
                    Logger.Log("MainMenu: PostInit - 启动背景视频完整播放");
                    _bgVideoControl.InitializeAndPlay();
                    _bgVideoInitialized = true;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"MainMenu: 启动背景视频失败: {ex.Message}");
                _bgVideoFailed = true;
            }

            // 统一注册 overlay-aware 控件（当 Enabled 改变时自动 Pause/Resume）
            RegisterOverlayAwareControl(optionsWindow);
            RegisterOverlayAwareControl(gameLoadingWindow);
            RegisterOverlayAwareControl(campaignSelector);
            RegisterOverlayAwareControl(skirmishLobby);
            RegisterOverlayAwareControl(cncnetLobby);
            RegisterOverlayAwareControl(lanLobby);
            RegisterOverlayAwareControl(privateMessagingWindow);
            RegisterOverlayAwareControl(updateQueryWindow);
            RegisterOverlayAwareControl(manualUpdateQueryWindow);
            RegisterOverlayAwareControl(updateWindow);
            RegisterOverlayAwareControl(extrasWindow);
            RegisterOverlayAwareControl(statisticsWindow);
        }

        private void RegisterOverlayAwareControl(XNAControl control)
        {
            if (control == null) return;

            // 订阅一次 EnabledChanged（若你会多次调用该方法，请自行保证去重）
            control.EnabledChanged += (s, e) =>
            {
                try
                {
                    bool en = control.Enabled;
                    string id = string.IsNullOrEmpty(control.Name) ? control.GetType().Name : control.Name;

                    if (en)
                    {
                        int idx = PauseForOverlay(id);
                        Logger.Log($"MainMenu: 窗口 {id} 打开，暂停主菜单（序号 {idx}）");
                    }
                    else
                    {
                        int idx = ResumeFromOverlay(id);
                        Logger.Log($"MainMenu: 窗口 {id} 关闭，已移除序号（移除索引: {idx}），剩余: {_overlayPauseList.Count}");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"MainMenu: 处理控件 EnabledChanged 时发生异常: {ex.Message}");
                }
            };
        }

        #endregion

        #region Pause / Resume Overlay （核心）

        private int PauseForOverlay(string name)
        {
            lock (locker)
            {
                if (string.IsNullOrEmpty(name))
                    name = Guid.NewGuid().ToString();

                _overlayPauseList.Add(name);

                if (_overlayPauseList.Count == 1)
                {
                    try
                    {
                        if (_bgVideoInitialized && _bgVideoControl != null)
                        {
                            _bgVideoControl.SetOverlayOpen(true);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"MainMenu: PauseForOverlay - 设置视频叠加失败: {ex.Message}");
                    }

                    try
                    {
                        if (isMediaPlayerAvailable)
                        {
                            _wasMusicPlayingBeforeOverlay = (MediaPlayer.State == MediaState.Playing);
                            if (_wasMusicPlayingBeforeOverlay)
                            {
                                MediaPlayer.Pause();
                                Logger.Log("MainMenu: PauseForOverlay - 暂停主菜单音乐");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"MainMenu: PauseForOverlay - 暂停音乐失败: {ex.Message}");
                    }
                }

                return _overlayPauseList.Count;
            }
        }

        private int ResumeFromOverlay(string name)
        {
            lock (locker)
            {
                if (string.IsNullOrEmpty(name))
                {
                    if (_overlayPauseList.Count > 0)
                    {
                        var last = _overlayPauseList[_overlayPauseList.Count - 1];
                        _overlayPauseList.RemoveAt(_overlayPauseList.Count - 1);
                        if (_overlayPauseList.Count == 0)
                            ResumeOverlayEffects();
                        return _overlayPauseList.Count + 1;
                    }
                    return -1;
                }

                int foundIndex = _overlayPauseList.FindLastIndex(x => x == name);
                if (foundIndex >= 0)
                {
                    int removedSeq = foundIndex + 1;
                    _overlayPauseList.RemoveAt(foundIndex);

                    if (_overlayPauseList.Count == 0)
                        ResumeOverlayEffects();

                    return removedSeq;
                }

                if (_overlayPauseList.Count > 0)
                {
                    _overlayPauseList.RemoveAt(_overlayPauseList.Count - 1);
                    if (_overlayPauseList.Count == 0)
                        ResumeOverlayEffects();
                    return _overlayPauseList.Count + 1;
                }

                return -1;
            }
        }

        private void ResumeOverlayEffects()
        {
            try
            {
                if (_bgVideoInitialized && _bgVideoControl != null)
                {
                    _bgVideoControl.SetOverlayOpen(false);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"MainMenu: ResumeOverlayEffects - 恢复视频叠加失败: {ex.Message}");
            }

            try
            {
                if (isMediaPlayerAvailable && _wasMusicPlayingBeforeOverlay)
                {
                    PlayMusic();
                    Logger.Log("MainMenu: ResumeOverlayEffects - 恢复主菜单音乐播放");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"MainMenu: ResumeOverlayEffects - 恢复音乐失败: {ex.Message}");
            }
        }

        #endregion

        #region 其它功能（更新、检测、事件处理等，保留原逻辑并添加中文日志）

        private void SettingsSaved(object sender, EventArgs e)
        {
            if (isMediaPlayerAvailable)
            {
                if (MediaPlayer.State == MediaState.Playing)
                {
                    if (!UserINISettings.Instance.PlayMainMenuMusic)
                        isMusicFading = true;
                }
                else if (topBar.GetTopMostPrimarySwitchable() == this &&
                    topBar.LastSwitchType == SwitchType.PRIMARY)
                {
                    PlayMusic();
                }
            }

            if (!connectionManager.IsConnected)
                ProgramConstants.PLAYERNAME = UserINISettings.Instance.PlayerName;

            if (UserINISettings.Instance.DiscordIntegration && !ClientConfiguration.Instance.DiscordIntegrationGloballyDisabled)
                discordHandler.Connect();
            else
                discordHandler.Disconnect();
        }

        private void CheckRequiredFiles()
        {
            List<string> absentFiles = ClientConfiguration.Instance.RequiredFiles.ToList()
                .FindAll(f => !string.IsNullOrWhiteSpace(f) && !SafePath.GetFile(ProgramConstants.GamePath, f).Exists);

            if (absentFiles.Count > 0)
            {
                string description = string.Empty;
                if (ClientConfiguration.Instance.ClientGameType == ClientType.Ares)
                {
                    description = ("You are missing Yuri's Revenge files that are required\n" +
                        "to play this mod! Yuri's Revenge mods are not standalone,\n" +
                        "so you need a copy of following Yuri's Revenge (v.1.001)\n" +
                        "files placed in the mod folder to play the mod:").L10N("Client:Main:MissingFilesText1Ares");
                }
                else
                {
                    description = "The following required files are missing:".L10N("Client:Main:MissingFilesText1NonAres");
                }

                description += Environment.NewLine + Environment.NewLine +
                    String.Join(Environment.NewLine, absentFiles) +
                    Environment.NewLine + Environment.NewLine +
                    "You won't be able to play without those files.".L10N("Client:Main:MissingFilesText2");

                XNAMessageBox.Show(WindowManager, "Missing Files".L10N("Client:Main:MissingFilesTitle"), description);
            }
        }

        private void CheckForbiddenFiles()
        {
            List<string> presentFiles = ClientConfiguration.Instance.ForbiddenFiles.ToList()
                .FindAll(f => !string.IsNullOrWhiteSpace(f) && SafePath.GetFile(ProgramConstants.GamePath, f).Exists);

            if (presentFiles.Count > 0)
            {
                string description;
                if (ClientConfiguration.Instance.ClientGameType == ClientType.TS)
                {
                    description = ("You have installed the mod on top of a Tiberian Sun\n" +
                    "copy! This mod is standalone, therefore you have to\n" +
                    "install it in an empty folder. Otherwise the mod won't\n" +
                    "function correctly.\n\n" +
                    "Please reinstall the mod into an empty folder to play.").L10N("Client:Main:InterferingFilesDetectedTextTS");
                }
                else
                {
                    description = "The following interfering files are present:".L10N("Client:Main:InterferingFilesDetectedTextNonTS1") +
                    Environment.NewLine + Environment.NewLine +
                    String.Join(Environment.NewLine, presentFiles) +
                    Environment.NewLine + Environment.NewLine +
                    "The mod won't work correctly without those files removed.".L10N("Client:Main:InterferingFilesDetectedTextNonTS2");
                }

                XNAMessageBox.Show(WindowManager, "Interfering Files Detected".L10N("Client:Main:InterferingFilesDetectedTitle"), description);
            }
        }

        private void CheckIfFirstRun()
        {
            if (UserINISettings.Instance.IsFirstRun)
            {
                UserINISettings.Instance.IsFirstRun.Value = false;
                UserINISettings.Instance.SaveSettings();

                firstRunMessageBox = XNAMessageBox.ShowYesNoDialog(WindowManager,
                    "Initial Installation".L10N("Client:Main:InitialInstallationTitle"),
                    string.Format(("You have just installed {0}.\n" +
                        "It's highly recommended that you configure your settings before playing.\n" +
                        "Do you want to configure them now?").L10N("Client:Main:InitialInstallationText"),
                    ClientConfiguration.Instance.LocalGame));
                firstRunMessageBox.YesClickedAction = FirstRunMessageBox_YesClicked;
                firstRunMessageBox.NoClickedAction = FirstRunMessageBox_NoClicked;
            }

            optionsWindow.PostInit();
        }

        private void FirstRunMessageBox_NoClicked(XNAMessageBox messageBox)
        {
            if (customComponentDialogQueued)
                Updater_OnCustomComponentsOutdated();
        }

        private void FirstRunMessageBox_YesClicked(XNAMessageBox messageBox) => optionsWindow.Open();

        private void SharedUILogic_GameProcessStarted() => MusicOff();

        private void WindowManager_GameClosing(object sender, EventArgs e) => Clean();

        private void SkirmishLobby_Exited(object sender, EventArgs e)
        {
            if (UserINISettings.Instance.StopMusicOnMenu)
                PlayMusic();
        }

        private void LanLobby_Exited(object sender, EventArgs e)
        {
            topBar.SetLanMode(false);

            if (UserINISettings.Instance.AutomaticCnCNetLogin)
                connection_manager_connect_safe();

            if (UserINISettings.Instance.StopMusicOnMenu)
                PlayMusic();
        }

        private void connection_manager_connect_safe()
        {
            try
            {
                connectionManager.Connect();
            }
            catch (Exception ex)
            {
                Logger.Log($"MainMenu: LAN 重新连接时出错: {ex.Message}");
            }
        }

        private void CnCNetInfoController_CnCNetGameCountUpdated(object sender, PlayerCountEventArgs e)
        {
            lock (locker)
            {
                if (e.PlayerCount == -1)
                    lblCnCNetPlayerCount.Text = "N/A".L10N("Client:Main:N/A");
                else
                    lblCnCNetPlayerCount.Text = e.PlayerCount.ToString();
            }
        }

        private void Clean()
        {
            Updater.FileIdentifiersUpdated -= Updater_FileIdentifiersUpdated;

            if (cncnetPlayerCountCancellationSource != null)
                cncnetPlayerCountCancellationSource.Cancel();

            topBar.Clean();

            if (UpdateInProgress)
                Updater.StopUpdate();

            if (connectionManager.IsConnected)
                connectionManager.Disconnect();

            try
            {
                if (_bgVideoControl != null)
                {
                    Logger.Log("MainMenu: 开始释放背景视频资源");
                    _bgVideoControl.Stop();
                    _bgVideoControl.Dispose();
                    Logger.Log("MainMenu: 背景视频资源释放完成");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"MainMenu: 释放视频资源时出错: {ex.Message}");
            }
            _bgVideoControl = null;
            _bgVideoInitialized = false;

            try
            {
                _bgSpriteBatch?.Dispose();
            }
            catch { }
            _bgSpriteBatch = null;
        }

        #endregion

        #region 更新 / Updater 相关（保留原逻辑）

        private void UpdateWindow_UpdateFailed(object sender, UpdateFailureEventArgs e)
        {
            updateWindow.Disable();
            lblUpdateStatus.Text = "Updating failed! Click to retry.".L10N("Client:Main:UpdateFailedClickToRetry");
            lblUpdateStatus.DrawUnderline = true;
            lblUpdateStatus.Enabled = true;
            UpdateInProgress = false;

            XNAMessageBox msgBox = new XNAMessageBox(WindowManager, "Update failed".L10N("Client:Main:UpdateFailedTitle"),
                string.Format(("An error occured while updating. Returned error was: {0}\n\nIf you are connected to the Internet and your firewall isn't blocking\n{1}, and the issue is reproducible, contact us at\n{2} for support.").L10N("Client:Main:UpdateFailedText"),
                e.Reason, Path.GetFileName(ProgramConstants.StartupExecutable), MainClientConstants.SUPPORT_URL_SHORT), XNAMessageBoxButtons.OK);
            msgBox.OKClickedAction = (XNAMessageBox messageBox) =>
            {
                // 保持原逻辑
            };
            msgBox.Show();
        }

        private void UpdateWindow_UpdateCancelled(object sender, EventArgs e)
        {
            updateWindow.Disable();
            lblUpdateStatus.Text = "The update was cancelled. Click to retry.".L10N("Client:Main:UpdateCancelledClickToRetry");
            lblUpdateStatus.DrawUnderline = true;
            lblUpdateStatus.Enabled = true;
            UpdateInProgress = false;
        }

        private void UpdateWindow_UpdateCompleted(object sender, EventArgs e)
        {
            updateWindow.Disable();
            lblUpdateStatus.Text = string.Format("{0} was succesfully updated to v.{1}".L10N("Client:Main:UpdateSuccess"),
                MainClientConstants.GAME_NAME_SHORT, Updater.GameVersion);
            lblVersion.Text = Updater.GameVersion;
            UpdateInProgress = false;
            lblUpdateStatus.Enabled = true;
            lblUpdateStatus.DrawUnderline = false;
        }

        private void LblUpdateStatus_LeftClick(object sender, EventArgs e)
        {
            Logger.Log(Updater.VersionState.ToString());

            if (Updater.VersionState == VersionState.OUTDATED ||
                Updater.VersionState == VersionState.MISMATCHED ||
                Updater.VersionState == VersionState.UNKNOWN ||
                Updater.VersionState == VersionState.UPTODATE)
            {
                CheckForUpdates();
            }
        }

        private void LblVersion_LeftClick(object sender, EventArgs e)
        {
            ProcessLauncher.StartShellProcess(ClientConfiguration.Instance.ChangelogURL);
        }

        private void ForceUpdate()
        {
            UpdateInProgress = true;
            optionsWindow.Disable();
            updateWindow.ForceUpdate();
            updateWindow.Enable();
            lblUpdateStatus.Text = "Force updating...".L10N("Client:Main:ForceUpdating");
        }

        private void CheckForUpdates()
        {
            if (Updater.UpdateMirrors.Count < 1)
                return;

            Updater.CheckForUpdates();
            lblUpdateStatus.Enabled = false;
            lblUpdateStatus.Text = "Checking for updates..."
                .L10N("Client:Main:CheckingForUpdates");
            lastUpdateCheckTime = DateTime.Now;
        }

        private void Updater_FileIdentifiersUpdated()
            => WindowManager.AddCallback(new Action(HandleFileIdentifierUpdate), null);

        private void HandleFileIdentifierUpdate()
        {
            if (UpdateInProgress)
            {
                return;
            }

            if (Updater.VersionState == VersionState.UPTODATE)
            {
                lblUpdateStatus.Text = string.Format("{0} is up to date.".L10N("Client:Main:GameUpToDate"), MainClientConstants.GAME_NAME_SHORT);
                lblUpdateStatus.Enabled = true;
                lblUpdateStatus.DrawUnderline = false;
            }
            else if (Updater.VersionState == VersionState.OUTDATED && Updater.ManualUpdateRequired)
            {
                lblUpdateStatus.Text = "An update is available. Manual download & installation required.".L10N("Client:Main:UpdateAvailableManualDownloadRequired");
                lblUpdateStatus.Enabled = true;
                lblUpdateStatus.DrawUnderline = false;
                manualUpdateQueryWindow.SetInfo(Updater.ServerGameVersion, Updater.ManualDownloadURL);

                if (!string.IsNullOrEmpty(Updater.ManualDownloadURL))
                    manualUpdateQueryWindow.Enable();
            }
            else if (Updater.VersionState == VersionState.OUTDATED)
            {
                lblUpdateStatus.Text = "An update is available.".L10N("Client:Main:UpdateAvailable");
                updateQueryWindow.SetInfo(Updater.ServerGameVersion, Updater.UpdateSizeInKb);
                updateQueryWindow.Enable();
            }
            else if (Updater.VersionState == VersionState.UNKNOWN)
            {
                lblUpdateStatus.Text = "Checking for updates failed! Click to retry.".L10N("Client:Main:CheckUpdateFailedClickToRetry");
                lblUpdateStatus.Enabled = true;
                lblUpdateStatus.DrawUnderline = true;
            }
        }

        private void Updater_OnCustomComponentsOutdated()
        {
            if (updateQueryWindow.Visible)
                return;

            if (UpdateInProgress)
                return;

            if ((firstRunMessageBox != null && firstRunMessageBox.Visible) || optionsWindow.Enabled)
            {
                customComponentDialogQueued = true;
                return;
            }

            customComponentDialogQueued = false;

            XNAMessageBox ccMsgBox = XNAMessageBox.ShowYesNoDialog(WindowManager,
                "Custom Component Updates Available".L10N("Client:Main:CustomUpdateAvailableTitle"),
                ("Updates for custom components are available. Do you want to open\nthe Options menu where you can update the custom components?").L10N("Client:Main:CustomUpdateAvailableText"));
            ccMsgBox.YesClickedAction = CCMsgBox_YesClicked;
        }

        private void CCMsgBox_YesClicked(XNAMessageBox messageBox)
        {
            optionsWindow.Open();
            optionsWindow.SwitchToCustomComponentsPanel();
        }

        private void UpdateQueryWindow_UpdateDeclined(object sender, EventArgs e)
        {
            updateQueryWindow.Disable();
            lblUpdateStatus.Text = "An update is available, click to install.".L10N("Client:Main:UpdateAvailableClickToInstall");
            lblUpdateStatus.Enabled = true;
            lblUpdateStatus.DrawUnderline = true;
        }

        private void UpdateQueryWindow_UpdateAccepted(object sender, EventArgs e)
        {
            updateQueryWindow.Disable();
            updateWindow.SetData(Updater.ServerGameVersion);
            updateWindow.Enable();
            lblUpdateStatus.Text = "Updating...".L10N("Client:Main:Updating");
            UpdateInProgress = true;
            Updater.StartUpdate();
        }

        private void ManualUpdateQueryWindow_Closed(object sender, EventArgs e)
            => updateQueryWindow.Enable();

        #endregion

        #region 按钮事件（保持原行为）

        private void BtnOptions_LeftClick(object sender, EventArgs e)
            => optionsWindow.Open();

        private void BtnNewCampaign_LeftClick(object sender, EventArgs e)
            => campaignSelector.Enable();

        private void BtnLoadGame_LeftClick(object sender, EventArgs e)
            => gameLoadingWindow.Enable();

        private void BtnLan_LeftClick(object sender, EventArgs e)
        {
            lanLobby.Open();

            if (UserINISettings.Instance.StopMusicOnMenu)
                MusicOff();

            if (connectionManager.IsConnected)
                connectionManager.Disconnect();

            topBar.SetLanMode(true);
        }

        private void BtnCnCNet_LeftClick(object sender, EventArgs e) => topBar.SwitchToSecondary();

        private void BtnSkirmish_LeftClick(object sender, EventArgs e)
        {
            skirmishLobby.Open();

            if (UserINISettings.Instance.StopMusicOnMenu)
                MusicOff();
        }

        private void BtnMapEditor_LeftClick(object sender, EventArgs e) => LaunchMapEditor();

        private void BtnStatistics_LeftClick(object sender, EventArgs e) =>
            statisticsWindow.Enable();

        private void BtnCredits_LeftClick(object sender, EventArgs e)
        {
            ProcessLauncher.StartShellProcess(ClientConfiguration.Instance.CreditsURL);
        }

        private void BtnExtras_LeftClick(object sender, EventArgs e) =>
            extrasWindow.Enable();

        private void BtnExit_LeftClick(object sender, EventArgs e)
        {
#if WINFORMS
            WindowManager.HideWindow();
#endif
            FadeMusicExit();
        }

        #endregion

        #region 游戏进程事件与恢复音乐逻辑

        private void SharedUILogic_GameProcessExited()
            => AddCallback(new Action(HandleGameProcessExited), null);

        private void HandleGameProcessExited()
        {
            gameLoadingWindow.ListSaves();
            gameLoadingWindow.Disable();
            gameInProgressWindow.Disable();

            if (!UserINISettings.Instance.StopMusicOnMenu ||
                (topBar.Enabled && topBar.LastSwitchType == SwitchType.PRIMARY &&
                topBar.GetTopMostPrimarySwitchable() == this))
                PlayMusic();
        }

        private void CncnetLobby_UpdateCheck(object sender, EventArgs e)
        {
            CheckForUpdates();
            topBar.SwitchToPrimary();
        }

        public override void Update(GameTime gameTime)
        {
            if (isMusicFading)
                FadeMusic(gameTime);

            base.Update(gameTime);

            try
            {
                if (_bgVideoInitialized && _bgVideoControl != null)
                    _bgVideoControl.Update();
            }
            catch (Exception ex)
            {
                Logger.Log($"MainMenu: 更新背景视频时出错: {ex.Message}");
                _bgVideoInitialized = false;
            }
        }

        public override void Draw(GameTime gameTime)
        {
            try
            {
                if ((_bgVideoInitialized || _bgVideoPreviewAvailable) &&
                    _bgVideoControl != null && _bgVideoControl.VideoTexture != null)
                {
                    if (_bgSpriteBatch == null)
                        _bgSpriteBatch = new SpriteBatch(WindowManager.GraphicsDevice);

                    _bgSpriteBatch.Begin(SpriteSortMode.Immediate, BlendState.Opaque);
                    _bgVideoControl.Draw(_bgSpriteBatch, ClientRectangle);
                    _bgSpriteBatch.End();

                    var prevBg = BackgroundTexture;
                    BackgroundTexture = null;
                    base.Draw(gameTime);
                    BackgroundTexture = prevBg;
                    return;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"MainMenu: 绘制背景视频时出错: {ex.Message}");
                _bgVideoInitialized = false;
                _bgVideoPreviewAvailable = false;
            }

            base.Draw(gameTime);
        }

        #endregion

        #region 音乐 / 淡出 / 退出

        private void LoadThemeSong()
        {
#if XNA
            themeSong = AssetLoader.LoadSong(ClientConfiguration.Instance.MainMenuMusicName);
#else
#if GL
            string songExtension = "ogg";
#elif DX
            string songExtension = "wma";
#endif

            FileInfo mainMenuMusicFile = SafePath.GetFile(ProgramConstants.GamePath, ProgramConstants.BASE_RESOURCE_PATH,
                FormattableString.Invariant($"{ClientConfiguration.Instance.MainMenuMusicName}.{songExtension}"));

            if (!mainMenuMusicFile.Exists)
                return;

            try
            {
                themeSong = Song.FromUri(ClientConfiguration.Instance.MainMenuMusicName, new Uri(mainMenuMusicFile.FullName));
            }
            catch (Exception ex)
            {
                Logger.Log($"Error loading the theme song. Fallback to the legacy method. Exception: {ex}");
                themeSong = AssetLoader.LoadSong(ClientConfiguration.Instance.MainMenuMusicName);
            }
#endif
        }

        private void RevertSwitchMainMenuMusicFormat()
        {
            FileInfo wmaBackupMainMenuMusicFile = SafePath.GetFile(ProgramConstants.GamePath, ProgramConstants.BASE_RESOURCE_PATH,
                FormattableString.Invariant($"{ClientConfiguration.Instance.MainMenuMusicName}.bak"));

            if (wmaBackupMainMenuMusicFile.Exists)
            {
                FileInfo wmaMainMenuMusicFile = SafePath.GetFile(ProgramConstants.GamePath, ProgramConstants.BASE_RESOURCE_PATH,
                FormattableString.Invariant($"{ClientConfiguration.Instance.MainMenuMusicName}.wma"));

                if (wmaMainMenuMusicFile.Exists)
                    wmaMainMenuMusicFile.Delete();

                wmaBackupMainMenuMusicFile.MoveTo(wmaMainMenuMusicFile.FullName);
            }
        }

        private void PlayMusic()
        {
            if (!isMediaPlayerAvailable)
                return;

            try
            {
                if (themeSong != null && UserINISettings.Instance.PlayMainMenuMusic)
                {
                    isMusicFading = false;
                    MediaPlayer.IsRepeating = true;
                    MediaPlayer.Volume = (float)UserINISettings.Instance.ClientVolume;

                    MediaPlayer.Play(themeSong);

                    try
                    {
                        if (_bgVideoInitialized)
                        {
                            _bgVideoControl?.SetOverlayOpen(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"MainMenu: 恢复背景视频时出错: {ex.Message}");
                    }

                    Logger.Log("MainMenu: 播放主菜单音乐");
                }
            }
            catch (Exception ex)
            {
                Logger.Log("MainMenu: 播放主菜单音乐失败! " + ex.ToString());
            }
        }

        private void FadeMusic(GameTime gameTime)
        {
            if (!isMediaPlayerAvailable || !isMusicFading || themeSong == null)
                return;

            try
            {
                float step = SoundPlayer.Volume * (float)gameTime.ElapsedGameTime.TotalSeconds;

                if (MediaPlayer.Volume > step)
                    MediaPlayer.Volume -= step;
                else
                {
                    MediaPlayer.Stop();
                    isMusicFading = false;
                }
            }
            catch (Exception ex)
            {
                Logger.Log("MainMenu: Fading music failed! Message: " + ex.ToString());
            }
        }

        private void FadeMusicExit()
        {
            if (!isMediaPlayerAvailable || themeSong == null)
            {
                ExitClient();
                return;
            }

            try
            {
                float step = MEDIA_PLAYER_VOLUME_EXIT_FADE_STEP * (float)UserINISettings.Instance.ClientVolume;

                if (MediaPlayer.Volume > step)
                {
                    MediaPlayer.Volume -= step;
                    AddCallback(new Action(FadeMusicExit), null);
                }
                else
                {
                    MediaPlayer.Stop();
                    ExitClient();
                }
            }
            catch (Exception ex)
            {
                Logger.Log("MainMenu: Fading music on exit failed! Message: " + ex.ToString());
            }
        }

        private void ExitClient()
        {
            Logger.Log("MainMenu: Exiting.");
            WindowManager.CloseGame();
            themeSong?.Dispose();
#if !XNA
            Thread.Sleep(1000);
            Environment.Exit(0);
#endif
        }

        private void SharedUILogic_GameProcessStarting()
        {
            UserINISettings.Instance.ReloadSettings();

            try
            {
                optionsWindow.RefreshSettings();
            }
            catch (Exception ex)
            {
                Logger.Log("MainMenu: Refreshing settings failed! Exception message: " + ex.ToString());
            }
        }

        #endregion

        #region 辅助方法：IsMediaPlayerAvailable / MusicOff / LaunchMapEditor

        /// <summary>
        /// 检查 MediaPlayer 是否可用（防止某些平台/配置抛出异常）
        /// </summary>
        /// <returns></returns>
        private bool IsMediaPlayerAvailable()
        {
            try
            {
                // 读取 MediaPlayer.State 以确定是否可用（受 try/catch 保护）
                MediaState state = MediaPlayer.State;
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log("Error encountered when checking media player availability. Error message: " + ex.ToString());
                return false;
            }
        }

        /// <summary>
        /// 关闭主菜单音乐（安全包装）
        /// </summary>
        private void MusicOff()
        {
            try
            {
                if (isMediaPlayerAvailable)
                {
                    MediaPlayer.Stop();
                }
            }
            catch (Exception ex)
            {
                Logger.Log("关闭音乐失败! 信息: " + ex.ToString());
            }
        }

        /// <summary>
        /// 启动地图编辑器（根据 ClientConfiguration 的设置）
        /// </summary>
        private void LaunchMapEditor()
        {
            try
            {
                OSVersion osVersion = ClientConfiguration.Instance.GetOperatingSystemVersion();
                using var mapEditorProcess = new Process();

                if (osVersion != OSVersion.UNIX)
                    mapEditorProcess.StartInfo.FileName = SafePath.GetFile(ProgramConstants.GamePath, ClientConfiguration.Instance.MapEditorExePath).FullName;
                else
                    mapEditorProcess.StartInfo.FileName = SafePath.GetFile(ProgramConstants.GamePath, ClientConfiguration.Instance.UnixMapEditorExePath).FullName;

                mapEditorProcess.StartInfo.UseShellExecute = false;
                mapEditorProcess.Start();
            }
            catch (Exception ex)
            {
                Logger.Log($"启动地图编辑器失败: {ex.Message}");
            }
        }

        #endregion

        #region 其它辅助事件与回调

        private void Updater_Restart(object sender, EventArgs e) =>
            WindowManager.AddCallback(new Action(ExitClient), null);

        #endregion

        #region ISwitchable 接口实现（必须实现）

        /// <summary>
        /// 返回显示在 topbar 上的名字（本例使用本地化）
        /// </summary>
        /// <returns></returns>
        public string GetSwitchName() => "Main Menu".L10N("Client:Main:MainMenu");

        /// <summary>
        /// 当主菜单被切换为可见/激活时调用（由 TopBar / WindowManager 触发）
        /// 在这里恢复音乐、尝试启动背景视频等
        /// </summary>
        public void SwitchOn()
        {
            // 启动完整播放（仅在主菜单真正显示时执行）
            try
            {
                if (!_bgVideoInitialized && !_bgVideoFailed && _bgVideoControl != null)
                {
                    _bgVideoControl.InitializeAndPlay();
                    _bgVideoInitialized = true;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"MainMenu: SwitchOn - 启动背景视频失败: {ex.Message}");
            }

            // 若没有“overlay”阻止（堆栈为空），恢复音乐
            if (_overlayPauseList.Count == 0)
            {
                if (UserINISettings.Instance.PlayMainMenuMusic)
                    PlayMusic();
            }
        }

        /// <summary>
        /// 当主菜单被切换为不可见/失活时调用（例如切换到二级面板）
        /// 在这里可以按需暂停音乐
        /// </summary>
        public void SwitchOff()
        {
            if (UserINISettings.Instance.StopMusicOnMenu)
                MusicOff();
        }

        #endregion

    }
}
