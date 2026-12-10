using Avalonia;
using Avalonia.Platform;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Mesen.ViewModels;
using Mesen.Config;
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using Mesen.Utilities;
using Mesen.Interop;
using Mesen.Views;
using Avalonia.Layout;
using Mesen.Debugger.Utilities;
using System.Threading;
using Mesen.Debugger.Windows;
using Avalonia.Input.Platform;
using System.Collections.Generic;
using Mesen.Controls;
using Mesen.Localization;
using System.Diagnostics;

namespace Mesen.Windows
{
	public class MainWindow : MesenWindow
	{
		private DispatcherTimer _timerBackgroundFlag = new DispatcherTimer();
		private MainWindowViewModel _model = null!;

		private NotificationListener? _listener = null;
		private ShortcutHandler _shortcutHandler;

		private MouseManager _mouseManager;
		private ContentControl _audioPlayer;
		private MainMenuView _mainMenu;
		private Control _oracleDebugPanel;
		private Control _romOfferBanner;
		private (PixelPoint Position, Size ClientSize, WindowState State)? _liveLoadWindow;
		private CommandLineHelper? _cmdLine;

		private bool _testModeEnabled;
		private bool _needResume = false;
		private bool _needCloseValidation = true;
		private bool _forceShutdown = false;
		private bool _placeDefaultWindowFrame = false;
		private DispatcherTimer? _windowFrameSaveTimer;
		private bool _shutdownStarted = false;
		private bool _shutdownCompleted = false;
		private readonly CancellationTokenSource _shutdownCts = new();
		private Task _initializationTask = Task.CompletedTask;
		private Task _postInitializationTask = Task.CompletedTask;
		private Task _pendingLoadShutdownTask = Task.CompletedTask;
		private Task _postLoadTask = Task.CompletedTask;
		private Task _fullscreenTask = Task.CompletedTask;
		private Task _notificationShutdownTask = Task.CompletedTask;
		private Task _emulatorOperationShutdownTask = Task.CompletedTask;

		private bool _preventFullscreenToggle = false;
		private bool _headlessRequested = false;

		private Panel _rendererPanel;
		private NativeRenderer _renderer;
		private SoftwareRendererView _softwareRenderer;
		private Size _rendererSize;
		private bool _usesSoftwareRenderer;

		private Size _originalSize;
		private PixelPoint _originalPos;
		private WindowState _prevWindowState;

		//Used to suppress key-repeat keyup events on Linux
		private Dictionary<Key, IDisposable> _pendingKeyUpEvents = new();
		private bool _isLinux = false;
		private DateTime _lastOraclePanelRefresh = DateTime.MinValue;
		private bool _oraclePanelRefreshEnabled;

		static MainWindow()
		{
			WindowStateProperty.Changed.AddClassHandler<MainWindow>((x, e) => x.OnWindowStateChanged());
			IsActiveProperty.Changed.AddClassHandler<MainWindow>((x, e) => x.OnActiveChanged());
		}

		public MainWindow()
		{
			_testModeEnabled = System.Diagnostics.Debugger.IsAttached;
			_isLinux = OperatingSystem.IsLinux();
			_usesSoftwareRenderer = ConfigManager.Config.Video.UseSoftwareRenderer || OperatingSystem.IsMacOS();
			_headlessRequested = CommandLineHelper.ShouldHideMainWindow(Program.CommandLineArgs);
			if(_headlessRequested) {
				ShowInTaskbar = false;
				Opacity = 0;
				WindowState = WindowState.Minimized;
			} else if(Environment.GetEnvironmentVariable("MESEN2_TEST_HIDDEN_WINDOW") == "1") {
				//Automated GUI tests (e.g. shutdown tests): keep the normal window
				//lifecycle, but invisible, out of the taskbar, and without
				//taking focus from the user's frontmost app.
				ShowInTaskbar = false;
				ShowActivated = false;
				Opacity = 0;
			}

			_model = new MainWindowViewModel();
			DataContext = _model;
			InitGlobalShortcuts();

			EmuApi.InitDll();

			Directory.CreateDirectory(ConfigManager.HomeFolder);
			Directory.SetCurrentDirectory(ConfigManager.HomeFolder);

			InitializeComponent();

			_shortcutHandler = new ShortcutHandler(this);

			AddHandler(DragDrop.DropEvent, OnDrop);

			//Allows us to catch LeftAlt/RightAlt key presses
			AddHandler(InputElement.KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel, true);
			AddHandler(InputElement.KeyUpEvent, OnPreviewKeyUp, RoutingStrategies.Tunnel, true);

			_rendererPanel = this.GetControl<Panel>("RendererPanel");
			_rendererPanel.LayoutUpdated += RendererPanel_LayoutUpdated;
			_rendererPanel.AddHandler(InputElement.PointerPressedEvent, OnRendererPointerPressed, RoutingStrategies.Tunnel, true);
			AddHandler(InputElement.GotFocusEvent, OnFocusedElementChanged, RoutingStrategies.Bubble, true);
			AddHandler(InputElement.LostFocusEvent, OnFocusedElementChanged, RoutingStrategies.Bubble, true);

			_renderer = this.GetControl<NativeRenderer>("Renderer");
			_softwareRenderer = this.GetControl<SoftwareRendererView>("SoftwareRenderer");
			_audioPlayer = this.GetControl<ContentControl>("AudioPlayer");
			_mainMenu = this.GetControl<MainMenuView>("MainMenu");
			_oracleDebugPanel = this.GetControl<Control>("OracleDebugPanel");
			OracleToolsWindow.FocusStateChanged += OracleToolsWindow_FocusStateChanged;
			_romOfferBanner = this.GetControl<Control>("RomOfferBanner");
			_model.OracleDebugPanel.VisibilityModeChanged += Chrome_VisibilityChanged;
			_model.RomOffer.VisibilityChanged += Chrome_VisibilityChanged;
			_model.RomOffer.LiveLoadStarted += RomOffer_LiveLoadStarted;
			_model.RomOffer.LiveLoadFinished += RomOffer_LiveLoadFinished;
			_mouseManager = new MouseManager(this, _usesSoftwareRenderer ? _softwareRenderer : _renderer, _mainMenu, _usesSoftwareRenderer);
			//Always open as a normal window: the last frame when it fits on a screen (a profile seeded
			//from another display may not), otherwise the default frame once the first game loads
			MainWindowConfig windowConfig = ConfigManager.Config.MainWindow;
			windowConfig.WindowIsMaximized = false;
			_placeDefaultWindowFrame = !SavedWindowFrameFits(windowConfig);
			if(_placeDefaultWindowFrame) {
				windowConfig.WindowSize = new PixelSize(0, 0);
			}
			windowConfig.LoadWindowSettings(this);

			//Remember the frame as soon as it changes, not only on a clean exit (Force Quit, crashes)
			PositionChanged += (s, e) => ScheduleWindowFrameSave();
			this.GetPropertyChangedObservable(ClientSizeProperty).Subscribe(x => ScheduleWindowFrameSave());

			//kill -TERM / Ctrl+C / SIGHUP: close through the normal shutdown path (saves config and SRAM).
			//The runtime default exits mid-frame (exit 143 or a crash in the render thread).
			//A second signal, or a shutdown that takes over 20 s, exits immediately (ShutdownGuard).
			ShutdownGuard.RegisterSignalHandlers(OnStopSignal);

#if DEBUG
			this.AttachDevTools();
#endif
		}

		private static void InitGlobalShortcuts()
		{
			if(Application.Current?.PlatformSettings == null) {
				return;
			}

			PlatformHotkeyConfiguration hotkeyConfig = Application.Current.PlatformSettings.HotkeyConfiguration;
			List <KeyGesture> gestures = hotkeyConfig.OpenContextMenu;
			for(int i = gestures.Count - 1; i >= 0; i--) {
				if(gestures[i].Key == Key.F10 && gestures[i].KeyModifiers == KeyModifiers.Shift) {
					//Disable Shift-F10 shortcut to open context menu - interferes with default shortcut for step back
					gestures.RemoveAt(i);
				}
			}
			hotkeyConfig.Copy.Add(new KeyGesture(Key.Insert, KeyModifiers.Control));
			hotkeyConfig.Paste.Add(new KeyGesture(Key.Insert, KeyModifiers.Shift));
			hotkeyConfig.Cut.Add(new KeyGesture(Key.Delete, KeyModifiers.Shift));
		}

		protected override void ArrangeCore(Rect finalRect)
		{
			//TODOv2 why is this needed to make resizing the window by setting ClientSize work?
			base.ArrangeCore(new Rect(ClientSize));
		}

		protected override void OnClosing(WindowClosingEventArgs e)
		{
			base.OnClosing(e);
			if(_shutdownCompleted) {
				return;
			}

			e.Cancel = true;
			if(_shutdownStarted) {
				return;
			}

			if(_needCloseValidation && !_forceShutdown) {
				ValidateExit();
				return;
			}

			//Close all other windows first
			DebugWindowManager.CloseAllWindows();
			foreach(Window wnd in ApplicationHelper.GetOpenedWindows()) {
				if(wnd != this) {
					wnd.Close();
				}
			}

			if(ApplicationHelper.GetOpenedWindows().Count > 1 && !_forceShutdown) {
				//Another window cancelled its close (e.g unsaved changes prompt)
				return;
			}

			_shutdownStarted = true;
			ShutdownGuard.ArmWatchdog();
			InstanceLog.QuitRequested("main window closing (" + e.CloseReason + ")");
			_shutdownCts.Cancel();
			_emulatorOperationShutdownTask = EmulatorOperationTracker.BeginShutdownAsync();
			_pendingLoadShutdownTask = LoadRomHelper.BeginShutdownAsync();
			_timerBackgroundFlag.Stop();
			_mouseManager.Dispose();
			_notificationShutdownTask = NotificationListener.SuppressAndWaitForCallbacksAsync();
			_ = CompleteShutdownAsync();
		}

		private async Task CompleteShutdownAsync()
		{
			try {
				Stopwatch shutdownTimer = Stopwatch.StartNew();
				bool traceShutdown = false;
				try {
					traceShutdown = ShouldTraceShutdown();
				} catch {
					// Environment access must not prevent terminal cleanup.
				}
				void Trace(string message)
				{
					if(traceShutdown) {
						ShutdownGuard.Trace(message);
						try {
							EmuApi.WriteLogEntry("[Shutdown] " + message);
						} catch {
							// Logging must not prevent terminal cleanup.
						}
					}
				}

				void TraceStep(string label, Action action)
				{
					Stopwatch stepTimer = Stopwatch.StartNew();
					Trace("BEGIN " + label);
					try {
						action();
					} catch(Exception ex) {
						Trace("FAIL  " + label + ": " + ex);
					} finally {
						stepTimer.Stop();
						Trace("END   " + label + " (" + stepTimer.ElapsedMilliseconds + "ms)");
					}
				}

				async Task AwaitStartupStep(string label, Task task)
				{
					Trace("BEGIN " + label);
					try {
						await task;
					} catch(OperationCanceledException) when(_shutdownCts.IsCancellationRequested) {
						Trace(label + " canceled");
					} catch(Exception ex) {
						Trace(label + " failed: " + ex);
					} finally {
						Trace("END   " + label);
					}
				}

				Trace("Main window shutdown started");
				await AwaitStartupStep("initialization task", _initializationTask);
				await AwaitStartupStep("post-initialization task", _postInitializationTask);
				await AwaitStartupStep("pending ROM loads", _pendingLoadShutdownTask);
				await AwaitStartupStep("post-load task", _postLoadTask);
				await AwaitStartupStep("fullscreen task", _fullscreenTask);
				await AwaitStartupStep("notification callbacks", _notificationShutdownTask);
				await AwaitStartupStep("emulator operations", _emulatorOperationShutdownTask);

				TraceStep("WatchHudService.Shutdown", () => WatchHudService.Shutdown());
				TraceStep("DebugApi.ReleaseDebugger", () => DebugApi.ReleaseDebugger());
				TraceStep("SingleInstance unsubscribe", () => SingleInstance.Instance.ArgumentsReceived -= Instance_ArgumentsReceived);
				TraceStep("_listener.Dispose", () => _listener?.Dispose());
				//Persist settings before native teardown, so a stuck or crashing
				//core (or the shutdown watchdog) cannot lose them.
				TraceStep("SaveWindowSettings", () => ConfigManager.Config.MainWindow.SaveWindowSettings(this));
				TraceStep("Config.Save", () => ConfigManager.Config.Save());
				//Release() stops the socket server, then performs the same Stop()
				//(notification, recent game save, battery save) EmuApi.Stop() did.
				//Calling Stop() separately first destroyed the console while
				//socket clients could still run commands against it.
				TraceStep("EmuApi.Release", () => EmuApi.Release());
				shutdownTimer.Stop();
				Trace("Main window shutdown finished in " + shutdownTimer.ElapsedMilliseconds + "ms");
			} finally {
				_shutdownCompleted = true;
				Close();
			}
		}

		private static bool ShouldTraceShutdown()
		{
			return ShutdownGuard.TraceEnabled;
		}

		private static double GetPositionScale(double deviceScale)
		{
			//Screen areas and window positions are device pixels on Windows/Linux but points on macOS
			return OperatingSystem.IsMacOS() ? 1.0 : deviceScale;
		}

		private bool SavedWindowFrameFits(MainWindowConfig config)
		{
			if(config.WindowSize.Width <= 0 || config.WindowSize.Height <= 0) {
				return false;
			}

			foreach(Screen screen in Screens.All) {
				//WindowSize is the client size in DIPs; leave room for the title bar
				PixelSize size = PixelSize.FromSize(new Size(config.WindowSize.Width, config.WindowSize.Height + 30), GetPositionScale(screen.Scaling));
				PixelRect frame = new PixelRect(config.WindowLocation, size);
				PixelRect visible = screen.WorkingArea.Intersect(frame);
				if(size.Width <= screen.WorkingArea.Width && size.Height <= screen.WorkingArea.Height && visible.Width * visible.Height >= frame.Width * frame.Height * 0.9) {
					return true;
				}
			}
			return false;
		}

		private void PlaceDefaultWindowFrame()
		{
			//Largest integer scale whose window uses at most 60% of the usable height and width,
			//centered horizontally with a third of the spare height above it
			//(1512x982 display: 2x = 512x525, scawful's pick)
			Screen? screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
			if(screen == null || WindowState != WindowState.Normal || IsShutdownPending) {
				return;
			}

			double layoutScale = LayoutHelper.GetLayoutScale(this);
			double positionScale = GetPositionScale(layoutScale);
			PixelRect area = screen.WorkingArea;
			Size areaSize = area.Size.ToSize(positionScale);
			FrameInfo baseSize = EmuApi.GetBaseScreenSize();
			double pictureHeight = baseSize.Height > 0 ? baseSize.Height : 224;
			double pictureWidth = Math.Round(pictureHeight * EmuApi.GetAspectRatio());
			Size frame = FrameSize ?? ClientSize;
			double chromeHeight = frame.Height - _rendererPanel.Bounds.Height;
			double chromeWidth = frame.Width - _rendererPanel.Bounds.Width;

			int scale = 1;
			for(int i = 2; i <= 8; i++) {
				if(pictureHeight * i + chromeHeight <= areaSize.Height * 0.6 && pictureWidth * i + chromeWidth <= areaSize.Width * 0.6) {
					scale = i;
				}
			}

			//SetScale counts physical pixels per game pixel
			SetScale(scale * layoutScale);
			double frameWidth = (pictureWidth * scale + chromeWidth) * positionScale;
			double frameHeight = (pictureHeight * scale + chromeHeight) * positionScale;
			Position = new PixelPoint(
				area.X + (int)Math.Max(0, (area.Width - frameWidth) / 2),
				area.Y + (int)Math.Max(0, (area.Height - frameHeight) / 3)
			);
			InstanceLog.Write($"window placed at the default frame: scale {scale}, {Math.Round(frameWidth / positionScale)}x{Math.Round(frameHeight / positionScale)} in {area}");
		}

		private void ScheduleWindowFrameSave()
		{
			if(_shutdownStarted) {
				return;
			}
			if(_windowFrameSaveTimer == null) {
				_windowFrameSaveTimer = new DispatcherTimer() { Interval = TimeSpan.FromSeconds(1) };
				_windowFrameSaveTimer.Tick += (s, e) => {
					_windowFrameSaveTimer.Stop();
					if(!_shutdownStarted && IsVisible && WindowState == WindowState.Normal) {
						ConfigManager.Config.MainWindow.SaveWindowSettings(this);
						ConfigManager.Config.Save();
					}
				};
			}
			_windowFrameSaveTimer.Stop();
			_windowFrameSaveTimer.Start();
		}

		/// <summary>
		/// Shutdown requested by the OS (termination signal, invoked on the signal
		/// thread): skip the exit confirmation and don't let another window's close
		/// prompt cancel it.  ShutdownGuard handles a second signal.
		/// </summary>
		private void OnStopSignal(PosixSignal signal)
		{
			InstanceLog.QuitRequested($"received {signal}: closing the main window (send it again to force)");
			Dispatcher.UIThread.Post(() => {
				_forceShutdown = true;
				_needCloseValidation = false;
				if(!_shutdownStarted) {
					Close();
				}
			});
		}

		private async void ValidateExit()
		{
			if(!ConfigManager.Config.Preferences.ConfirmExitResetPower || await MesenMsgBox.Show(null, "ConfirmExit", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) {
				_needCloseValidation = false;
				Close();
			}
		}

		protected override void OnClosed(EventArgs e)
		{
			OracleToolsWindow.FocusStateChanged -= OracleToolsWindow_FocusStateChanged;
			base.OnClosed(e);
			_mouseManager.Dispose();
		}

		private void OnDrop(object? sender, DragEventArgs e)
		{
			string? filename = e.Data.GetFiles()?.FirstOrDefault()?.Path.LocalPath;
			if(filename != null) {
				if(File.Exists(filename)) {
					LoadRomHelper.LoadFile(filename);
					Activate();
				} else {
					DisplayMessageHelper.DisplayMessage("Error", ResourceHelper.GetMessage("FileNotFound", filename));
				}
			}
		}

		protected override void OnOpened(EventArgs e)
		{
			base.OnOpened(e);

			if(Design.IsDesignMode) {
				return;
			}

			ConfigManager.Config.InitializeFontDefaults();
			ConfigManager.Config.Preferences.ApplyFontOptions();
			ConfigManager.Config.Debug.Fonts.ApplyConfig();

			_timerBackgroundFlag.Interval = TimeSpan.FromMilliseconds(200);
			_timerBackgroundFlag.Tick += timerUpdateBackgroundFlag;
			_timerBackgroundFlag.Start();

			CancellationToken shutdownToken = _shutdownCts.Token;
			_initializationTask = Task.Run(async () => {
				shutdownToken.ThrowIfCancellationRequested();
				CommandLineHelper cmdLine = new CommandLineHelper(Program.CommandLineArgs, true);
				_cmdLine = cmdLine;
				_headlessRequested = cmdLine.HeadlessRequested;
				shutdownToken.ThrowIfCancellationRequested();

				EmuApi.InitializeEmu(
					ConfigManager.HomeFolder,
					TryGetPlatformHandle()?.Handle ?? IntPtr.Zero,
					_renderer.Handle,
					_usesSoftwareRenderer,
					cmdLine.NoAudio,
					cmdLine.NoVideo,
					cmdLine.NoInput
				);
				shutdownToken.ThrowIfCancellationRequested();
				_oraclePanelRefreshEnabled = true;

				ConfigManager.Config.RemoveObsoleteConfig();

				//InitializeDefaults must be after InitializeEmu, otherwise keybindings will be empty
				ConfigManager.Config.InitializeDefaults();
				ConfigManager.Config.UpgradeConfig();
				shutdownToken.ThrowIfCancellationRequested();

				_listener = new NotificationListener();
				_listener.OnNotification += OnNotification;

				_model.Init(this);
				shutdownToken.ThrowIfCancellationRequested();

				ConfigManager.Config.ApplyConfig();
				shutdownToken.ThrowIfCancellationRequested();

				if(ConfigManager.Config.Preferences.OverrideGameFolder && Directory.Exists(ConfigManager.Config.Preferences.GameFolder)) {
					EmuApi.AddKnownGameFolder(ConfigManager.Config.Preferences.GameFolder);
				}
				foreach(RecentItem recentItem in ConfigManager.Config.RecentFiles.Items) {
					EmuApi.AddKnownGameFolder(recentItem.RomFile.Folder);
				}

				ConfigManager.Config.Preferences.UpdateFileAssociations();
				SingleInstance.Instance.ArgumentsReceived += Instance_ArgumentsReceived;
				shutdownToken.ThrowIfCancellationRequested();

				await Dispatcher.UIThread.InvokeAsync(() => {
					if(shutdownToken.IsCancellationRequested) {
						return;
					}

					cmdLine.LoadFiles();
					_postInitializationTask = cmdLine.OnAfterInit(this, shutdownToken);
					ApplyHeadlessMode();

					if(ConfigManager.Config.Preferences.AutomaticallyCheckForUpdates) {
						_model.MainMenu.CheckForUpdate(this, true);
					}
				});
			}, shutdownToken);
		}

		private void Instance_ArgumentsReceived(object? sender, ArgumentsReceivedEventArgs e)
		{
			if(_shutdownStarted || _shutdownCts.IsCancellationRequested) {
				return;
			}

			Dispatcher.UIThread.Post(() => {
				if(_shutdownStarted || _shutdownCts.IsCancellationRequested) {
					return;
				}

				CommandLineHelper cmdLine = new(e.Args, false);
				ConfigManager.Config.ApplyConfig();
				cmdLine.LoadFiles();
			});
		}

		private void OnNotification(NotificationEventArgs e)
		{
			if(IsShutdownPending) {
				return;
			}

			DebugWindowManager.ProcessNotification(e);

			switch(e.NotificationType) {
				case ConsoleNotificationType.GameLoaded:
					CheatCodes.ApplyCheats();
					RomInfo romInfo = EmuApi.GetRomInfo();
					InstanceLog.Write("game loaded: " + romInfo.RomPath);
					string buildLabel = BuildLabelHelper.Find(romInfo.RomPath);
					PostUnlessShuttingDown(() => _model.BuildLabel = buildLabel);
					if(_placeDefaultWindowFrame) {
						_placeDefaultWindowFrame = false;
						PostUnlessShuttingDown(() => DispatcherTimer.RunOnce(PlaceDefaultWindowFrame, TimeSpan.FromMilliseconds(200)));
					}

					PostUnlessShuttingDown(() => {
						bool wasAudioFile = _model.AudioPlayer != null;
						_model.RomInfo = romInfo;
						bool isAudioFile = _model.AudioPlayer != null;
						if(wasAudioFile != isAudioFile) {
							//Force window size update when switching between an audio file and a regular rom
							PostUnlessShuttingDown(() => {
								ProcessResolutionChange();
							});
						}
					});

					GameConfig.LoadGameConfig(romInfo).ApplyConfig();

					GameLoadedEventParams evtParams = new();
					if(e.Parameter != IntPtr.Zero) {
						evtParams = Marshal.PtrToStructure<GameLoadedEventParams>(e.Parameter);
					}
					if(!evtParams.IsPowerCycle) {
						PostUnlessShuttingDown(() => {
							_model.RecentGames.Visible = false;

							DispatcherTimer.RunOnce(() => {
								if(IsShutdownPending) {
									return;
								}

								if(_cmdLine != null) {
									_postLoadTask = _cmdLine.ProcessPostLoadCommandSwitches(this, _shutdownCts.Token);
									_cmdLine = null;
								}

								if(WindowState == WindowState.FullScreen || WindowState == WindowState.Maximized) {
									//Force resize of renderer when loading a game while in fullscreen
									//Prevents some issues when fullscreen was turned on before loading a game, etc.
									_rendererSize = new Size();
									ResizeRenderer();
								}
							}, TimeSpan.FromMilliseconds(50));
						});
					}

					PostUnlessShuttingDown(() => {
						ApplicationHelper.GetExistingWindow<HdPackBuilderWindow>()?.Close();
					});
					break;

				case ConsoleNotificationType.DebuggerResumed:
				case ConsoleNotificationType.GameResumed:
					PostUnlessShuttingDown(() => {
						_model.RecentGames.Visible = false;
					});
					break;

				case ConsoleNotificationType.RequestConfigChange:
					PostUnlessShuttingDown(() => {
						UpdateInputConfiguration();
					});
					break;

				case ConsoleNotificationType.EmulationStopped:
					PostUnlessShuttingDown(() => {
						_model.RomInfo = new RomInfo();
						_model.RecentGames.Init(GameScreenMode.RecentGames);
					});
					break;

				case ConsoleNotificationType.ResolutionChanged:
					PostUnlessShuttingDown(() => {
						ProcessResolutionChange();
					});
					break;

				case ConsoleNotificationType.ExecuteShortcut:
					if(e.Parameter == IntPtr.Zero) {
						break;
					}
					ExecuteShortcutParams p = Marshal.PtrToStructure<ExecuteShortcutParams>(e.Parameter);
					PostUnlessShuttingDown(() => {
						_shortcutHandler.ExecuteShortcut(p.Shortcut);
					});
					break;

				case ConsoleNotificationType.MissingFirmware:
					if(e.Parameter == IntPtr.Zero) {
						break;
					}
					MissingFirmwareMessage msg = Marshal.PtrToStructure<MissingFirmwareMessage>(e.Parameter);
					TaskCompletionSource tcs = new TaskCompletionSource();
					Dispatcher.UIThread.Post(async () => {
						try {
							if(!IsShutdownPending) {
								await FirmwareHelper.RequestFirmwareFile(msg);
							}
						} finally {
							tcs.TrySetResult();
						}
					});
					tcs.Task.Wait();
					break;

				case ConsoleNotificationType.BeforeGameLoad:
					PostUnlessShuttingDown(() => {
						ApplicationHelper.GetExistingWindow<HdPackBuilderWindow>()?.Close();
					});
					break;

				case ConsoleNotificationType.RomOfferChanged:
					string romOffer = EmuApi.GetRomOffer();
					PostUnlessShuttingDown(() => _model.RomOffer.Update(romOffer));
					break;

				case ConsoleNotificationType.RefreshSoftwareRenderer:
					if(e.Parameter == IntPtr.Zero) {
						break;
					}
					SoftwareRendererFrame frame = Marshal.PtrToStructure<SoftwareRendererFrame>(e.Parameter);
					_softwareRenderer.UpdateSoftwareRenderer(frame);
					break;
			}
		}

		private bool IsShutdownPending => _shutdownStarted || _shutdownCts.IsCancellationRequested;

		private void PostUnlessShuttingDown(Action action)
		{
			Dispatcher.UIThread.Post(() => {
				if(!IsShutdownPending) {
					action();
				}
			});
		}

		private static void UpdateInputConfiguration()
		{
			//Used to update input devices when the core requests changes (NES-only for now)
			ConfigManager.Config.Nes.UpdateInputFromCoreConfig();
		}

		private void ApplyHeadlessMode()
		{
			if(!_headlessRequested) {
				return;
			}

			ShowInTaskbar = false;
			Opacity = 0;
			if(WindowState != WindowState.Minimized) {
				WindowState = WindowState.Minimized;
			}
			Hide();
		}

		private void InitializeComponent()
		{
			AvaloniaXamlLoader.Load(this);
		}

		private void ProcessResolutionChange()
		{
			double dpiScale = LayoutHelper.GetLayoutScale(this);
			FrameInfo baseScreenSize = EmuApi.GetBaseScreenSize();
			if(WindowState == WindowState.Normal) {
				double xScale = ClientSize.Width * dpiScale / baseScreenSize.Width;
				double yScale = ClientSize.Height * dpiScale / baseScreenSize.Height;
				SetScale(Math.Min(Math.Round(xScale), Math.Round(yScale)));
			} else if(WindowState == WindowState.Maximized || WindowState == WindowState.FullScreen) {
				if(_rendererSize == default) {
					ResizeRenderer();
				} else {
					double xScale = _rendererSize.Width * dpiScale / baseScreenSize.Width;
					double yScale = _rendererSize.Height * dpiScale / baseScreenSize.Height;
					SetScale(Math.Min(Math.Round(xScale, 2), Math.Round(yScale, 2)));
				}
			}
		}

		public void SetScale(double scale)
		{
			//TODOv2 - Calling this twice seems to fix what might be an issue in Avalonia?
			//On the first call, when DPI > 100%, sometimes _rendererPanel's bounds are incorrect
			InternalSetScale(scale);
			InternalSetScale(scale);
		}

		private void InternalSetScale(double scale)
		{
			double dpiScale = LayoutHelper.GetLayoutScale(this);
			scale /= dpiScale;

			FrameInfo screenSize = EmuApi.GetBaseScreenSize();
			if(WindowState == WindowState.Normal) {
				_rendererSize = new Size();

				double aspectRatio = EmuApi.GetAspectRatio();

				//When menu is set to auto-hide, don't count its height when calculating the window's final size
				double menuHeight = ConfigManager.Config.Preferences.AutoHideMenu ? 0 : _mainMenu.Bounds.Height;
				double oraclePanelHeight = _oracleDebugPanel.IsVisible ? _oracleDebugPanel.Bounds.Height : 0;
				double romOfferHeight = _romOfferBanner.IsVisible ? _romOfferBanner.Bounds.Height : 0;

				double width = Math.Max(MinWidth, Math.Round(screenSize.Height * aspectRatio) * scale);
				double height = Math.Max(MinHeight, screenSize.Height * scale);
				ClientSize = new Size(width, height + menuHeight + _audioPlayer.Bounds.Height + oraclePanelHeight + romOfferHeight);
				ResizeRenderer();
			} else if(WindowState == WindowState.Maximized || WindowState == WindowState.FullScreen) {
				_rendererSize = new Size(Math.Floor(screenSize.Width * scale), Math.Floor(screenSize.Height * scale));
				ResizeRenderer();
			}
		}

		private void RomOffer_LiveLoadStarted(object? sender, EventArgs e)
		{
			_liveLoadWindow = (Position, ClientSize, WindowState);
		}

		private void RomOffer_LiveLoadFinished(object? sender, RomOfferLoadResult result)
		{
			if(!result.Ok) {
				_liveLoadWindow = null;
				return;
			}

			ConfigManager.Config.RecentFiles.AddRecentFile(result.Path, null);
			ConfigManager.Config.Save();
			if(string.IsNullOrWhiteSpace(_model.BuildLabel)) {
				//No manifest or version in the file name: the offer's label names the build
				_model.BuildLabel = result.Label;
			}

			//Put the player's window and input settings back the way they were before the swap
			ConfigManager.Config.ApplyConfig();
			if(_liveLoadWindow is { } saved) {
				_liveLoadWindow = null;
				if(WindowState != saved.State) {
					WindowState = saved.State;
				}
				if(saved.State == WindowState.Normal) {
					Position = saved.Position;
					ClientSize = saved.ClientSize;
				}
			}
		}

		private void Chrome_VisibilityChanged(object? sender, EventArgs e)
		{
			if(WindowState != WindowState.Normal) {
				ResizeRenderer();
				return;
			}

			//Keep the game at its current scale: grow or shrink the window around the
			//status strip instead of squeezing the renderer.
			double dpiScale = LayoutHelper.GetLayoutScale(this);
			FrameInfo baseScreenSize = EmuApi.GetBaseScreenSize();
			if(baseScreenSize.Height == 0 || _rendererPanel.Bounds.Height <= 0) {
				return;
			}
			double scale = Math.Round(_rendererPanel.Bounds.Height * dpiScale / baseScreenSize.Height, 2);
			Dispatcher.UIThread.Post(() => SetScale(scale), DispatcherPriority.Background);
		}

		private void ResizeRenderer()
		{
			_rendererPanel.InvalidateMeasure();
			_rendererPanel.InvalidateArrange();
		}

		private void RendererPanel_LayoutUpdated(object? sender, EventArgs e)
		{
			double aspectRatio = EmuApi.GetAspectRatio();

			Size finalSize = _rendererSize == default ? _rendererPanel.Bounds.Size : _rendererSize;
			double height = finalSize.Height;
			double width = finalSize.Height * aspectRatio;
			if(width > finalSize.Width) {
				width = finalSize.Width;
				height = width / aspectRatio;
			}

			if(ConfigManager.Config.Video.FullscreenForceIntegerScale && VisualRoot is Window wnd && (wnd.WindowState == WindowState.FullScreen || wnd.WindowState == WindowState.Maximized)) {
				FrameInfo baseSize = EmuApi.GetBaseScreenSize();
				double scale = height * LayoutHelper.GetLayoutScale(this) / baseSize.Height;
				if(scale != Math.Floor(scale)) {
					height = baseSize.Height * Math.Max(1, Math.Floor(scale / LayoutHelper.GetLayoutScale(this)));
					width = height * aspectRatio;
				}
			}

			uint realWidth = (uint)Math.Round(width * LayoutHelper.GetLayoutScale(this));
			uint realHeight = (uint)Math.Round(height * LayoutHelper.GetLayoutScale(this));
			EmuApi.SetRendererSize(realWidth, realHeight);
			_model.RendererSize = new Size(realWidth, realHeight);

			_renderer.Width = width;
			_renderer.Height = height;
			_model.SoftwareRenderer.Width = width;
			_model.SoftwareRenderer.Height = height;
		}

		private void OnWindowStateChanged()
		{
			_rendererSize = new Size();
			ResizeRenderer();
		}

		public Task ToggleFullscreen()
		{
			if(_shutdownStarted || _shutdownCts.IsCancellationRequested || _preventFullscreenToggle) {
				return Task.CompletedTask;
			}

			_preventFullscreenToggle = true;
			if(WindowState == WindowState.FullScreen) {
				_fullscreenTask = Task.Run(() => {
					if(ConfigManager.Config.Video.UseExclusiveFullscreen) {
						EmuApi.SetExclusiveFullscreenMode(false, _renderer.Handle);
					}

					Dispatcher.UIThread.Post(() => {
						WindowState = _prevWindowState;
						if(_prevWindowState == WindowState.Normal) {
							ClientSize = _originalSize;
							Position = _originalPos;
						}
						_preventFullscreenToggle = false;
					});
				});
				return _fullscreenTask;
			} else {
				_originalSize = ClientSize;
				_originalPos = Position;
				_prevWindowState = WindowState;

				if(ConfigManager.Config.Video.UseExclusiveFullscreen) {
					if(!EmuApi.IsRunning()) {
						//Prevent entering fullscreen mode until a game is loaded
						_preventFullscreenToggle = false;
						return Task.CompletedTask;
					}

					WindowState = WindowState.FullScreen;

					_fullscreenTask = Task.Run(() => {
						EmuApi.SetExclusiveFullscreenMode(true, TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
						_preventFullscreenToggle = false;
					});
					return _fullscreenTask;
				} else {
					WindowState = WindowState.FullScreen;
					_preventFullscreenToggle = false;
				}
			}

			return Task.CompletedTask;
		}

		protected override void OnLostFocus(RoutedEventArgs e)
		{
			base.OnLostFocus(e);
			if(WindowState == WindowState.FullScreen && ConfigManager.Config.Video.UseExclusiveFullscreen) {
				ToggleFullscreen();
			}
		}

		private bool ProcessTestModeShortcuts(Key key)
		{
			if(key == Key.F1) {
				if(TestApi.RomTestRecording()) {
					TestApi.RomTestStop();
				} else {
					RomTestHelper.RecordTest();
				}
				return true;
			} else if(key == Key.F2) {
				RomTestHelper.RunTest();
				return true;
			} else if(key == Key.F3) {
				RomTestHelper.RunAllTests();
				return true;
			} else if(key == Key.F7) {
				RomTestHelper.RunGbMicroTests();
				return true;
			} else if(key == Key.F8) {
				RomTestHelper.RunGambatteTests();
				return true;
			} else if(key == Key.F6) {
				//For testing purposes (to test for memory leaks)
				Task.Run(() => {
					for(int i = 0; i < 50; i++) {
						GC.Collect();
						GC.WaitForPendingFinalizers();
						Thread.Sleep(10);
					}
				});
				return true;
			}
			return false;
		}

		private static bool IsModifierKey(Key key)
		{
			return key == Key.LeftShift || key == Key.LeftCtrl || key == Key.LeftAlt || key == Key.RightShift || key == Key.RightCtrl || key == Key.RightAlt;
		}

		private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
		{
			if(_testModeEnabled && e.KeyModifiers == KeyModifiers.Alt && ProcessTestModeShortcuts(e.Key)) {
				return;
			}

			if(ProcessOracleDebugPanelShortcuts(e)) {
				return;
			}

			if(IsTextInputFocused()) {
				return;
			}

			if(OperatingSystem.IsMacOS()) {
				//Keyhandler handles key internally on macOS
				return;
			}

			if(e.Key != Key.None) {
				if(_isLinux && _pendingKeyUpEvents.TryGetValue(e.Key, out IDisposable? cancelTimer)) {
					//Cancel any pending key up event
					cancelTimer.Dispose();
					_pendingKeyUpEvents.Remove(e.Key);
				}

				InputApi.SetKeyState((UInt16)e.Key, true);
			}

			if(e.Key == Key.Tab || e.Key == Key.F10) {
				//Prevent menu/window from handling these keys to avoid issue with custom shortcuts
				e.Handled = true;
			}
		}

		private bool ProcessOracleDebugPanelShortcuts(KeyEventArgs e)
		{
			bool toggleExpanded = e.Key == Key.O;
			bool toggleVisibility = e.Key == Key.H;
			if(!toggleExpanded && !toggleVisibility) {
				return false;
			}

			KeyModifiers expectedModifiers = OperatingSystem.IsMacOS()
				? KeyModifiers.Meta | KeyModifiers.Shift
				: KeyModifiers.Control | KeyModifiers.Shift;
			if(e.KeyModifiers != expectedModifiers) {
				return false;
			}

			bool textInputFocused = IsTextInputFocused();
			_model.OracleDebugPanel.IsTextInputFocused = textInputFocused;
			if(textInputFocused) {
				return false;
			}

			if(toggleVisibility) {
				_model.OracleDebugPanel.ToggleHiddenCollapsed();
				e.Handled = true;
				return true;
			}

			if(toggleExpanded) {
				OracleToolsWindow.Toggle(this);
				e.Handled = true;
				return true;
			}

			return false;
		}

		private bool IsTextInputFocused()
		{
			IInputElement? focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
			return focused is TextBox;
		}

		private void OnPreviewKeyUp(object? sender, KeyEventArgs e)
		{
			if(OperatingSystem.IsMacOS()) {
				//Keyhandler handles key internally on macOS
				return;
			}

			if(e.Key != Key.None) {
				if(_isLinux) {
					//Process keyup events after 1ms on Linux to prevent key repeat from triggering key up/down repeatedly
					IDisposable cancelTimer = DispatcherTimer.RunOnce(() => InputApi.SetKeyState((UInt16)e.Key, false), TimeSpan.FromMilliseconds(1), DispatcherPriority.MaxValue);
					_pendingKeyUpEvents[e.Key] = cancelTimer;
				} else {
					InputApi.SetKeyState((UInt16)e.Key, false);
				}
			}
		}

		private void OnActiveChanged()
		{
			UpdateBackgroundFlag();
			InputApi.ResetKeyState();
		}

		private void OnFocusedElementChanged(object? sender, RoutedEventArgs e)
		{
			bool wasTextInputFocused = _model.OracleDebugPanel.IsTextInputFocused;
			UpdateBackgroundFlag();
			if(wasTextInputFocused != _model.OracleDebugPanel.IsTextInputFocused) {
				InputApi.ResetKeyState();
			}
		}

		private void OracleToolsWindow_FocusStateChanged(object? sender, EventArgs e)
		{
			//Tools window focus decides InBackground/TextInputFocused; never touch the core once shutdown began.
			Dispatcher.UIThread.Post(() => {
				if(!IsShutdownPending) {
					UpdateBackgroundFlag();
				}
			});
		}

		private void UpdateBackgroundFlag()
		{
			//A focused text box (e.g. in the Oracle Tools window) sets TextInputFocused so key
			//presses reach the text box instead of the game without triggering background audio reduction.
			//The Oracle Tools window counts as foreground: using it should not duck or mute the game.
			bool toolsActive = OracleToolsWindow.IsActiveToolsWindow;
			bool textInputFocused = (IsActive && IsTextInputFocused()) || OracleToolsWindow.IsTextInputFocused;
			_model.OracleDebugPanel.IsTextInputFocused = textInputFocused;
			ConfigApi.SetEmulationFlag(EmulationFlags.InBackground, !IsActive && !toolsActive);
			ConfigApi.SetEmulationFlag(EmulationFlags.TextInputFocused, textInputFocused);
		}

		private void OnRendererPointerPressed(object? sender, PointerPressedEventArgs e)
		{
			if(IsTextInputFocused()) {
				FocusManager?.ClearFocus();
			}
		}

		private void timerUpdateBackgroundFlag(object? sender, EventArgs e)
		{
			Window? activeWindow = ApplicationHelper.GetActiveWindow();

			PreferencesConfig cfg = ConfigManager.Config.Preferences;

			bool needPause = activeWindow == null && cfg.PauseWhenInBackground;
			if(activeWindow != null) {
				bool isConfigWindow = (activeWindow != this) && !DebugWindowManager.IsDebugWindow(activeWindow) && activeWindow is not OracleToolsWindow;
				needPause |= cfg.PauseWhenInMenusAndConfig && !isConfigWindow && _mainMenu.MainMenu.IsOpen; //in main menu
				needPause |= cfg.PauseWhenInMenusAndConfig && isConfigWindow; //in a window that's neither the main window nor a debug tool
			}

			if(needPause) {
				if(!EmuApi.IsPaused()) {
					_needResume = true;

					DebuggerWindow? wnd = DebugWindowManager.GetDebugWindow<DebuggerWindow>(x => x.CpuType == _model.RomInfo.ConsoleType.GetMainCpuType());
					if(wnd != null) {
						//If the debugger window for the main cpu is opened, suppress the "bring to front on break" behavior
						wnd.SuppressBringToFront();
					}

					EmuApi.Pause();
				}
			} else if(_needResume) {
				//Don't resume if the load/save state dialog is opened
				if(!_model.RecentGames.Visible) {
					EmuApi.Resume();
					_needResume = false;
				}
			}

			if(_oraclePanelRefreshEnabled && (DateTime.UtcNow - _lastOraclePanelRefresh) >= TimeSpan.FromSeconds(1)) {
				_model.OracleDebugPanel.RequestRefresh();
				_lastOraclePanelRefresh = DateTime.UtcNow;
			}
		}
	}
}
