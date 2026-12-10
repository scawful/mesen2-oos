using Avalonia.Threading;
using Mesen.Config;
using Mesen.Interop;
using Mesen.Utilities;
using ReactiveUI;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Mesen.ViewModels
{
	public enum OracleToolPage
	{
		Overview,
		Travel,
		Items,
		Progress,
		Capture,
		Macros,
		Log
	}

	public class OracleMacroButtonViewModel
	{
		public string Id { get; init; } = string.Empty;
		public string Label { get; init; } = string.Empty;
		public string Shortcut { get; init; } = string.Empty;
		public bool IsPrimary { get; init; }
		public bool HasShortcut => !string.IsNullOrWhiteSpace(Shortcut);
		public string DisplayLabel {
			get {
				string baseLabel = IsPrimary ? "★ " + Label : Label;
				return string.IsNullOrWhiteSpace(Shortcut) ? baseLabel : $"{baseLabel} ({Shortcut})";
			}
		}
	}

	public class OracleHeartViewModel
	{
		public const double HeartWidth = 14;
		public double FillWidth { get; init; }
	}

	public class OraclePipViewModel
	{
		public string Label { get; init; } = string.Empty;
		public string Tooltip { get; init; } = string.Empty;
		public string Kind { get; init; } = "crystal";
		public bool IsLit { get; init; }
		public bool IsGreen => Kind == "pendant-green";
		public bool IsBlue => Kind == "pendant-blue";
		public bool IsRed => Kind == "pendant-red";
	}

	public class OracleLogEntryViewModel
	{
		public string Time { get; init; } = string.Empty;
		public string Source { get; init; } = string.Empty;
		public string Message { get; init; } = string.Empty;
		public bool Success { get; init; }
		public string Badge => Success ? "OK" : "ERR";
	}

	public class OracleWarpTargetViewModel
	{
		public OracleWarpTarget Target { get; init; } = new();
		public string DisplayLabel => Target.Kind == OracleWarpKind.Entrance
			? $"{Target.Label} · entrance ${Target.Value:X2}"
			: $"{Target.Label} · fall";
	}

	public class OraclePresetOptionViewModel
	{
		public string Id { get; init; } = string.Empty;
		public string Label { get; init; } = string.Empty;
		public string Description { get; init; } = string.Empty;
	}

	public class OracleFlagOptionViewModel
	{
		public string Key { get; init; } = string.Empty;
		public string Label { get; init; } = string.Empty;
	}

	/// <summary>
	/// Shared model for the Oracle status strip (top of the game window) and the
	/// standalone Oracle Tools window. Owned by MainWindowViewModel so form fields,
	/// selections, and the session log survive closing the window.
	/// All actions run in-process through <see cref="OracleDebugActions"/>.
	/// </summary>
	public class OracleDebugPanelViewModel : ViewModelBase
	{
		private const int MaxSessionEntries = 200;

		private OracleDebugPanelVisibility _visibilityMode;
		private bool _isTextInputFocused;
		private bool _refreshInFlight;
		private bool _pendingForcedRefresh;
		private bool _wasRunning;
		private bool _commandInFlight;
		private bool _canFallToRoom;
		private bool _hasMacroError;
		private OracleToolPage _selectedToolPage = OracleToolPage.Overview;
		private bool _isToolsWindowOpen;
		private int _lastHeartsKey = -1;
		private int _lastCrystals = -1;
		private int _lastPendants = -1;
		private bool _hasRuntime;
		private bool _isRunning;
		private bool _isPaused;
		private string _emulationState = "Stopped";
		private string _frameNumberText = "—";
		private string _areaName = "No game running";
		private string _areaDetail = "Load the Oracle ROM to see live state.";
		private string _roomName = "—";
		private string _roomDetail = "";
		private string _modeName = "—";
		private string _modeDetail = "";
		private string _linkForm = "—";
		private string _linkPosition = "—";
		private string _heartsText = "—";
		private int _magic;
		private string _magicText = "—";
		private string _rupeesText = "—";
		private string _gameStateText = "—";
		private string _crystalCountText = "0 / 7";
		private string _pendantCountText = "0 / 3";
		private readonly List<string> _sessionEntries = new();
		private readonly Dictionary<string, List<MacroStep>> _macroStepsById = new(StringComparer.OrdinalIgnoreCase);

		private string _locationText = "No game";
		private string _linkText = "";
		private string _healthText = "";
		private string _formText = "";
		private string _frameText = "";
		private string _modeText = "-";
		private string _whereText = "-";
		private string _linkDetailText = "-";
		private string _statsText = "-";
		private string _storyText = "-";
		private string _romText = "-";
		private string _buildFlagsText = "-";
		private string _buildFlagsDetail = "";
		private string? _buildFlagsRomPath;
		private string _pauseButtonText = "Pause";
		private string _statusLine = "";
		private string _sessionLog = "";
		private string _lastCaptureText = "";
		private string _captureLabel = "";
		private string _captureTags = "";
		private string _captureNotes = "";
		private string _warpEntranceHex = "";
		private string _fallRoomHex = "";
		private string _spawnSpriteHex = "";
		private string _frameAdvanceCount = "1";
		private string _macroProfilePath = "";
		private string _macroStatus = "No macro profile loaded.";
		private OracleWarpTargetViewModel? _selectedWarpTarget;
		private OraclePresetOptionViewModel? _selectedPreset;
		private OracleFlagOptionViewModel? _selectedFlag;
		private string _playCatalogStatus = "Shared checkpoints not loaded.";
		private string _playNote = "";
		private OraclePlayCatalog.Jump? _selectedPlayJump;

		public event EventHandler? VisibilityModeChanged;

		public OracleDebugPanelViewModel()
		{
			_visibilityMode = ConfigManager.Config.Oracle.DebugPanelVisibility;
			//Expanded used to dock a tools pane beside the game; tools now live in their own window.
			if(!Enum.IsDefined(_visibilityMode) || _visibilityMode == OracleDebugPanelVisibility.Expanded) {
				_visibilityMode = OracleDebugPanelVisibility.Collapsed;
			}
			Hearts = new ObservableCollection<OracleHeartViewModel>();
			Crystals = new ObservableCollection<OraclePipViewModel>();
			Pendants = new ObservableCollection<OraclePipViewModel>();
			LogEntries = new ObservableCollection<OracleLogEntryViewModel>();
			RebuildPips(0, 0);

			WarpTargets = new ObservableCollection<OracleWarpTargetViewModel>(
				OracleDebugActions.WarpTargets.Select(t => new OracleWarpTargetViewModel() { Target = t })
			);
			_selectedWarpTarget = WarpTargets.FirstOrDefault();

			Presets = new ObservableCollection<OraclePresetOptionViewModel>();
			ReloadPresets();

			FlagOptions = new ObservableCollection<OracleFlagOptionViewModel>(
				OracleDebugActions.GetFlags().Select(f => new OracleFlagOptionViewModel() { Key = f.Key, Label = f.Description })
			);
			_selectedFlag = FlagOptions.FirstOrDefault();

			Cheats = new OracleCheatsViewModel(RunActionAsync);

			MacroButtons = new ObservableCollection<OracleMacroButtonViewModel>();
			MacroProfilePath = ExpandHome(ConfigManager.Config.Oracle.DebugPanelMacroProfilePath);
			PlayJumps = new ObservableCollection<OraclePlayCatalog.Jump>();
			ReloadPlayCatalog();
			if(!string.IsNullOrWhiteSpace(MacroProfilePath)) {
				_ = ReloadMacrosAsync();
			}
		}

		public OracleDebugPanelVisibility VisibilityMode {
			get => _visibilityMode;
			private set {
				if(_visibilityMode == value) {
					return;
				}
				this.RaiseAndSetIfChanged(ref _visibilityMode, value);
				this.RaisePropertyChanged(nameof(IsStripVisible));
				this.RaisePropertyChanged(nameof(IsHidden));
				this.RaisePropertyChanged(nameof(IsCollapsed));
				ConfigManager.Config.Oracle.DebugPanelVisibility = value;
				VisibilityModeChanged?.Invoke(this, EventArgs.Empty);
			}
		}

		public bool IsTextInputFocused {
			get => _isTextInputFocused;
			set => this.RaiseAndSetIfChanged(ref _isTextInputFocused, value);
		}

		public bool IsHidden => VisibilityMode == OracleDebugPanelVisibility.Hidden;
		public bool IsCollapsed => VisibilityMode == OracleDebugPanelVisibility.Collapsed;
		public bool IsStripVisible => !IsHidden;
		public string ToolsButtonText => IsToolsWindowOpen ? "Close tools" : "Tools";
		public string ToggleShortcutText => OperatingSystem.IsMacOS() ? "⌘⇧O" : "Ctrl+Shift+O";

		/// <summary>True while the Oracle Tools window is open. Set by the window itself.</summary>
		public bool IsToolsWindowOpen {
			get => _isToolsWindowOpen;
			set {
				if(_isToolsWindowOpen == value) {
					return;
				}
				this.RaiseAndSetIfChanged(ref _isToolsWindowOpen, value);
				this.RaisePropertyChanged(nameof(ToolsButtonText));
				UpdateCheatGates();
				if(value) {
					RequestRefresh(true);
				}
			}
		}

		/// <summary>Index into <see cref="OracleToolPage"/> for the window's nav rail.</summary>
		public int SelectedToolPageIndex {
			get => (int)SelectedToolPage;
			set => SelectedToolPage = (OracleToolPage)value;
		}

		public OracleToolPage SelectedToolPage {
			get => _selectedToolPage;
			set {
				if(!Enum.IsDefined(value) || _selectedToolPage == value) {
					return;
				}
				this.RaiseAndSetIfChanged(ref _selectedToolPage, value);
				this.RaisePropertyChanged(nameof(SelectedToolPageIndex));
				this.RaisePropertyChanged(nameof(IsOverviewPage));
				this.RaisePropertyChanged(nameof(IsTravelPage));
				this.RaisePropertyChanged(nameof(IsItemsPage));
				this.RaisePropertyChanged(nameof(IsProgressPage));
				this.RaisePropertyChanged(nameof(IsCapturePage));
				this.RaisePropertyChanged(nameof(IsMacrosPage));
				this.RaisePropertyChanged(nameof(IsLogPage));
				UpdateCheatGates();
			}
		}

		private void UpdateCheatGates()
		{
			// These gates also refresh the values when a page becomes visible.
			Cheats.IsItemsOpen = IsToolsWindowOpen && IsItemsPage;
			Cheats.IsFlagsOpen = IsToolsWindowOpen && IsProgressPage;
		}

		public bool IsOverviewPage => SelectedToolPage == OracleToolPage.Overview;
		public bool IsTravelPage => SelectedToolPage == OracleToolPage.Travel;
		public bool IsItemsPage => SelectedToolPage == OracleToolPage.Items;
		public bool IsProgressPage => SelectedToolPage == OracleToolPage.Progress;
		public bool IsCapturePage => SelectedToolPage == OracleToolPage.Capture;
		public bool IsMacrosPage => SelectedToolPage == OracleToolPage.Macros;
		public bool IsLogPage => SelectedToolPage == OracleToolPage.Log;

		public bool IsCommandInFlight {
			get => _commandInFlight;
			private set => this.RaiseAndSetIfChanged(ref _commandInFlight, value);
		}

		// Status strip
		public string LocationText { get => _locationText; private set => this.RaiseAndSetIfChanged(ref _locationText, value); }
		public string LinkText { get => _linkText; private set => this.RaiseAndSetIfChanged(ref _linkText, value); }
		public string HealthText { get => _healthText; private set => this.RaiseAndSetIfChanged(ref _healthText, value); }
		public string FormText { get => _formText; private set => this.RaiseAndSetIfChanged(ref _formText, value); }
		public string FrameText { get => _frameText; private set => this.RaiseAndSetIfChanged(ref _frameText, value); }
		public string StatusLine { get => _statusLine; private set => this.RaiseAndSetIfChanged(ref _statusLine, value); }

		// Tools pane: state
		public string ModeText { get => _modeText; private set => this.RaiseAndSetIfChanged(ref _modeText, value); }
		public string WhereText { get => _whereText; private set => this.RaiseAndSetIfChanged(ref _whereText, value); }
		public string LinkDetailText { get => _linkDetailText; private set => this.RaiseAndSetIfChanged(ref _linkDetailText, value); }
		public string StatsText { get => _statsText; private set => this.RaiseAndSetIfChanged(ref _statsText, value); }
		public string StoryText { get => _storyText; private set => this.RaiseAndSetIfChanged(ref _storyText, value); }
		public string RomText { get => _romText; private set => this.RaiseAndSetIfChanged(ref _romText, value); }
		public string BuildFlagsText { get => _buildFlagsText; private set => this.RaiseAndSetIfChanged(ref _buildFlagsText, value); }
		public string BuildFlagsDetail { get => _buildFlagsDetail; private set => this.RaiseAndSetIfChanged(ref _buildFlagsDetail, value); }
		public string PauseButtonText { get => _pauseButtonText; private set => this.RaiseAndSetIfChanged(ref _pauseButtonText, value); }

		// Tools window: overview dashboard
		public ObservableCollection<OracleHeartViewModel> Hearts { get; }
		public ObservableCollection<OraclePipViewModel> Crystals { get; }
		public ObservableCollection<OraclePipViewModel> Pendants { get; }
		public bool HasRuntime { get => _hasRuntime; private set { this.RaiseAndSetIfChanged(ref _hasRuntime, value); this.RaisePropertyChanged(nameof(HasNoRuntime)); } }
		public bool HasNoRuntime => !HasRuntime;
		public bool IsRunning { get => _isRunning; private set => this.RaiseAndSetIfChanged(ref _isRunning, value); }
		public bool IsPaused { get => _isPaused; private set => this.RaiseAndSetIfChanged(ref _isPaused, value); }
		public string EmulationState { get => _emulationState; private set => this.RaiseAndSetIfChanged(ref _emulationState, value); }
		public string FrameNumberText { get => _frameNumberText; private set => this.RaiseAndSetIfChanged(ref _frameNumberText, value); }
		public string AreaName { get => _areaName; private set => this.RaiseAndSetIfChanged(ref _areaName, value); }
		public string AreaDetail { get => _areaDetail; private set => this.RaiseAndSetIfChanged(ref _areaDetail, value); }
		public string RoomName { get => _roomName; private set => this.RaiseAndSetIfChanged(ref _roomName, value); }
		public string RoomDetail { get => _roomDetail; private set => this.RaiseAndSetIfChanged(ref _roomDetail, value); }
		public string ModeName { get => _modeName; private set => this.RaiseAndSetIfChanged(ref _modeName, value); }
		public string ModeDetail { get => _modeDetail; private set => this.RaiseAndSetIfChanged(ref _modeDetail, value); }
		public string LinkForm { get => _linkForm; private set => this.RaiseAndSetIfChanged(ref _linkForm, value); }
		public string LinkPosition { get => _linkPosition; private set => this.RaiseAndSetIfChanged(ref _linkPosition, value); }
		public string HeartsText { get => _heartsText; private set => this.RaiseAndSetIfChanged(ref _heartsText, value); }
		public int Magic { get => _magic; private set => this.RaiseAndSetIfChanged(ref _magic, value); }
		public string MagicText { get => _magicText; private set => this.RaiseAndSetIfChanged(ref _magicText, value); }
		public string RupeesText { get => _rupeesText; private set => this.RaiseAndSetIfChanged(ref _rupeesText, value); }
		public string GameStateText { get => _gameStateText; private set => this.RaiseAndSetIfChanged(ref _gameStateText, value); }
		public string CrystalCountText { get => _crystalCountText; private set => this.RaiseAndSetIfChanged(ref _crystalCountText, value); }
		public string PendantCountText { get => _pendantCountText; private set => this.RaiseAndSetIfChanged(ref _pendantCountText, value); }

		// Tools pane: warp
		public ObservableCollection<OracleWarpTargetViewModel> WarpTargets { get; }
		public OracleWarpTargetViewModel? SelectedWarpTarget { get => _selectedWarpTarget; set => this.RaiseAndSetIfChanged(ref _selectedWarpTarget, value); }
		public string WarpEntranceHex { get => _warpEntranceHex; set => this.RaiseAndSetIfChanged(ref _warpEntranceHex, value); }
		public string FallRoomHex { get => _fallRoomHex; set => this.RaiseAndSetIfChanged(ref _fallRoomHex, value); }
		public bool CanFallToRoom { get => _canFallToRoom; private set => this.RaiseAndSetIfChanged(ref _canFallToRoom, value); }
		public string SpawnSpriteHex { get => _spawnSpriteHex; set => this.RaiseAndSetIfChanged(ref _spawnSpriteHex, value); }

		// Tools pane: cheats & warps (warp search, checkpoints, items, flags)
		public OracleCheatsViewModel Cheats { get; }

		// Tools pane: capture
		public string CaptureLabel { get => _captureLabel; set => this.RaiseAndSetIfChanged(ref _captureLabel, value); }
		public string CaptureTags { get => _captureTags; set => this.RaiseAndSetIfChanged(ref _captureTags, value); }
		public string CaptureNotes { get => _captureNotes; set => this.RaiseAndSetIfChanged(ref _captureNotes, value); }
		public string LastCaptureText { get => _lastCaptureText; private set => this.RaiseAndSetIfChanged(ref _lastCaptureText, value); }

		// Tools pane: progress
		public ObservableCollection<OraclePresetOptionViewModel> Presets { get; }
		public OraclePresetOptionViewModel? SelectedPreset { get => _selectedPreset; set => this.RaiseAndSetIfChanged(ref _selectedPreset, value); }
		public ObservableCollection<OracleFlagOptionViewModel> FlagOptions { get; }
		public OracleFlagOptionViewModel? SelectedFlag { get => _selectedFlag; set => this.RaiseAndSetIfChanged(ref _selectedFlag, value); }

		// Tools pane: frames
		public string FrameAdvanceCount { get => _frameAdvanceCount; set => this.RaiseAndSetIfChanged(ref _frameAdvanceCount, value); }

		// Tools pane: macros + log
		public ObservableCollection<OracleMacroButtonViewModel> MacroButtons { get; }
		public bool HasMacros => MacroButtons.Count > 0;
		public bool HasNoMacros => MacroButtons.Count == 0;
		public ObservableCollection<OracleLogEntryViewModel> LogEntries { get; }
		public bool HasLogEntries => LogEntries.Count > 0;
		public string MacroStatus { get => _macroStatus; private set => this.RaiseAndSetIfChanged(ref _macroStatus, value); }
		public bool HasMacroError { get => _hasMacroError; private set => this.RaiseAndSetIfChanged(ref _hasMacroError, value); }
		public string SessionLog { get => _sessionLog; private set => this.RaiseAndSetIfChanged(ref _sessionLog, value); }

		public string MacroProfilePath {
			get => _macroProfilePath;
			set {
				this.RaiseAndSetIfChanged(ref _macroProfilePath, value);
				ConfigManager.Config.Oracle.DebugPanelMacroProfilePath = value?.Trim() ?? "";
			}
		}

		public ObservableCollection<OraclePlayCatalog.Jump> PlayJumps { get; }

		public string PlayCatalogStatus {
			get => _playCatalogStatus;
			private set => this.RaiseAndSetIfChanged(ref _playCatalogStatus, value);
		}

		public string PlayNote {
			get => _playNote;
			set => this.RaiseAndSetIfChanged(ref _playNote, value);
		}

		public OraclePlayCatalog.Jump? SelectedPlayJump {
			get => _selectedPlayJump;
			set => this.RaiseAndSetIfChanged(ref _selectedPlayJump, value);
		}

		public void ReloadPlayCatalog()
		{
			PlayJumps.Clear();
			string directory = OraclePlayCatalog.ResolveDebugDataDirectory();
			OraclePlayCatalog.Catalog catalog = OraclePlayCatalog.LoadFromDirectory(directory);
			if(!string.IsNullOrWhiteSpace(catalog.Error)) {
				PlayCatalogStatus = catalog.Error;
			} else {
				foreach(OraclePlayCatalog.Jump jump in catalog.Checkpoints) PlayJumps.Add(jump);
				foreach(OraclePlayCatalog.Jump jump in catalog.Entrances) PlayJumps.Add(jump);
				foreach(OraclePlayCatalog.Jump jump in catalog.Areas) PlayJumps.Add(jump);
				PlayCatalogStatus = directory + ": " + catalog.Checkpoints.Count + " checkpoints, "
					+ catalog.Entrances.Count + " entrances, " + catalog.Areas.Count + " areas";
			}
			try {
				string? project = AgentLauncher.ResolveProjectRoot();
				foreach(PlayJump state in PlaySession.LoadJumps(project)) {
					if(state.Kind != "savestate" || string.IsNullOrWhiteSpace(state.SourceId)) continue;
					string? full = PlaySession.ResolveStateFile(project, state);
					PlayJumps.Add(new OraclePlayCatalog.Jump {
						Kind = "savestate",
						Id = state.SourceId,
						Label = string.IsNullOrWhiteSpace(state.Label) ? state.SourceId : state.Label,
						Path = full ?? "",
						Method = string.IsNullOrWhiteSpace(full) ? "unsupported" : "savestate",
						Reason = string.IsNullOrWhiteSpace(full) ? "Savestate path is missing." : ""
					});
				}
			} catch {
				// The shared savestate library is optional. Checkpoint jumps still work.
			}
		}

		public async Task<string> ExecutePlayJumpAsync()
		{
			OraclePlayCatalog.Jump? jump = SelectedPlayJump;
			string result;
			if(jump != null && !jump.Unsupported && jump.Kind is "checkpoint" or "warp-entrance" or "warp-area") {
				// One engine for story jumps (docs/oracle_shared_conventions.md §3.3): OracleCheats primes
				// the world, waits for the load to settle and verifies, which OraclePlayJump does not.
				OracleActionResult r = await Task.Run(() => jump.Kind switch {
					"checkpoint" => OracleCheats.ApplyCheckpoint(jump.Id),
					"warp-entrance" => OracleCheats.WarpToEntrance(OracleCheats.ParseHex(jump.Id)),
					_ => OracleCheats.WarpToArea(OracleCheats.ParseHex(jump.Id))
				});
				result = (r.Success ? "Jumped: " : "Jump failed: ") + r.Message;
			} else {
				result = OraclePlayJump.Execute(jump!);
			}
			StatusLine = result;
			AppendLog("play-jump", result.StartsWith("Jump") || result.StartsWith("Loaded"), result);
			return result;
		}

		public string SavePlayFeedback(string decision)
		{
			try {
				OraclePlayCatalog.Jump? jump = SelectedPlayJump;
				PlayJump? target = null;
				if(jump != null && !string.IsNullOrWhiteSpace(jump.Kind)) {
					target = new PlayJump {
						Kind = jump.Kind,
						SourceId = jump.Id,
						Label = jump.Label,
						StatePath = jump.Kind == "savestate" ? jump.Path : ""
					};
				}
				string category = decision == "needs_changes" ? "bug" : "review";
				string boards = PlaySession.ReviewBoardsDirectory(AgentLauncher.ResolveProjectRoot());
				PlaySession.AppendFeedback(boards, decision, category, PlayNote.Trim(), PlaySession.SourceDesktop, target);
				PlayNote = "";
				StatusLine = "Saved in-play feedback to " + Path.Combine(boards, "in-play", "feedback-in-play.json");
				AppendLog("play-feedback", true, StatusLine);
				return StatusLine;
			} catch(Exception ex) {
				StatusLine = ex.Message;
				AppendLog("play-feedback", false, ex.Message);
				return ex.Message;
			}
		}
		public void ToggleHiddenCollapsed()
		{
			VisibilityMode = IsHidden ? OracleDebugPanelVisibility.Collapsed : OracleDebugPanelVisibility.Hidden;
			if(!IsHidden) {
				RequestRefresh(true);
			}
		}

		public void RequestRefresh(bool force = false)
		{
			if(!Dispatcher.UIThread.CheckAccess()) {
				Dispatcher.UIThread.Post(() => RequestRefresh(force));
				return;
			}

			// With the strip hidden and the tools window closed nothing shows state, so stay idle.
			// Visible refreshes run off the UI thread without attaching the debugger.
			if(!IsRefreshWanted) {
				return;
			}
			if(_refreshInFlight) {
				if(force) {
					_pendingForcedRefresh = true;
				}
				return;
			}
			_ = RefreshAsync();
		}

		public Task ExecuteWarpAsync()
		{
			if(SelectedWarpTarget == null) {
				StatusLine = "Pick a warp target.";
				return Task.CompletedTask;
			}
			OracleWarpTarget target = SelectedWarpTarget.Target;
			return RunActionAsync("warp", () => OracleDebugActions.Warp(target));
		}

		public Task ExecuteWarpEntranceAsync()
		{
			if(!TryParseHex(WarpEntranceHex, out int entrance)) {
				StatusLine = "Enter an entrance ID in hex, e.g. 76.";
				return Task.CompletedTask;
			}
			return RunActionAsync("warp", () => OracleDebugActions.WarpToEntrance(entrance));
		}

		public Task ExecuteFallToRoomAsync()
		{
			if(!TryParseHex(FallRoomHex, out int room)) {
				StatusLine = "Enter a room ID in hex, e.g. 77.";
				return Task.CompletedTask;
			}
			return RunActionAsync("fall", () => OracleDebugActions.FallToRoom(room));
		}

		public Task ExecuteSpawnSpriteAsync()
		{
			if(!TryParseHex(SpawnSpriteHex, out int sprite)) {
				StatusLine = "Enter a sprite ID in hex, e.g. C3.";
				return Task.CompletedTask;
			}
			return RunActionAsync("spawn", () => OracleDebugActions.SpawnSprite(sprite));
		}

		public async Task ExecuteCaptureStateAsync()
		{
			string label = CaptureLabel.Trim();
			List<string> tags = CaptureTags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
			string notes = CaptureNotes;
			bool ok = await RunActionAsync("capture", () => OracleDebugActions.CaptureState(label, tags, notes));
			LastCaptureText = StatusLine;
			if(ok) {
				CaptureLabel = "";
				CaptureNotes = "";
			}
		}

		public Task ExecuteApplyPresetAsync()
		{
			if(SelectedPreset == null) {
				StatusLine = "Pick a profile.";
				return Task.CompletedTask;
			}
			string id = SelectedPreset.Id;
			return RunActionAsync("profile", () => OracleDebugActions.ApplySaveProfile(id));
		}

		public Task ExecuteSetFlagAsync(bool on)
		{
			if(SelectedFlag == null) {
				StatusLine = "Pick a flag.";
				return Task.CompletedTask;
			}
			string key = SelectedFlag.Key;
			return RunActionAsync("flag", () => OracleDebugActions.SetFlag(key, on ? 1 : 0));
		}

		public Task ExecuteSyncSramAsync()
		{
			return RunActionAsync("sram", OracleDebugActions.SyncSram);
		}

		public Task ExecuteFrameAdvanceAsync()
		{
			if(!int.TryParse(FrameAdvanceCount.Trim(), out int frames)) {
				StatusLine = "Frame count must be a number.";
				return Task.CompletedTask;
			}
			return RunActionAsync("frames", () => OracleDebugActions.StepFrames(frames));
		}

		public void TogglePause()
		{
			if(!EmuApi.IsRunning()) {
				return;
			}
			if(EmuApi.IsPaused()) {
				EmuApi.Resume();
			} else {
				EmuApi.Pause();
			}
			RequestRefresh(true);
		}

		public void ClearSessionLog()
		{
			_sessionEntries.Clear();
			LogEntries.Clear();
			this.RaisePropertyChanged(nameof(HasLogEntries));
			SessionLog = string.Empty;
		}

		public string GetSessionLogText()
		{
			return SessionLog;
		}

		public Task ReloadMacrosAsync()
		{
			try {
				MacroButtons.Clear();
				_macroStepsById.Clear();
				HasMacroError = false;

				string path = ExpandHome(MacroProfilePath);
				if(string.IsNullOrWhiteSpace(path)) {
					MacroStatus = "No macro profile configured.";
				} else if(!File.Exists(path)) {
					HasMacroError = true;
					MacroStatus = "Macro profile not found: " + path;
					AppendLog("macro", false, MacroStatus);
				} else {
					ParseAndValidateMacroProfile(File.ReadAllText(path));
					MacroStatus = $"Loaded {MacroButtons.Count} macro{(MacroButtons.Count == 1 ? "" : "s")}.";
					AppendLog("macro", true, MacroStatus);
				}
			} catch(Exception ex) {
				MacroButtons.Clear();
				_macroStepsById.Clear();
				HasMacroError = true;
				MacroStatus = "Macro profile invalid: " + ex.Message;
				AppendLog("macro", false, MacroStatus);
			}
			this.RaisePropertyChanged(nameof(HasMacros));
			this.RaisePropertyChanged(nameof(HasNoMacros));
			return Task.CompletedTask;
		}

		public async Task RunMacroAsync(string macroId)
		{
			if(string.IsNullOrWhiteSpace(macroId) || !_macroStepsById.TryGetValue(macroId, out List<MacroStep>? steps)) {
				StatusLine = "Macro not found.";
				return;
			}

			AppendLog("macro", true, $"start {macroId}");
			for(int i = 0; i < steps.Count; i++) {
				MacroStep step = steps[i];
				bool ok = await RunActionAsync($"{macroId} {i + 1}/{steps.Count} {step.Action}", () => ExecuteMacroStep(step));
				if(!ok) {
					StatusLine = $"Macro '{macroId}' stopped at step {i + 1}: {StatusLine}";
					return;
				}
			}
			StatusLine = $"Macro '{macroId}' done ({steps.Count} step{(steps.Count == 1 ? "" : "s")}).";
		}

		private void ReloadPresets()
		{
			Presets.Clear();
			foreach(OracleSaveProfile profile in OracleDebugActions.GetSaveProfiles()) {
				Presets.Add(new OraclePresetOptionViewModel() { Id = profile.Id, Label = profile.Label, Description = profile.Description });
			}
			SelectedPreset = Presets.FirstOrDefault();
		}

		private async Task RefreshAsync()
		{
			_refreshInFlight = true;
			try {
				do {
					_pendingForcedRefresh = false;
					if(!IsRefreshWanted) {
						break;
					}

					string? cachedFlagsPath = _wasRunning ? _buildFlagsRomPath : null;
					PanelRefreshSnapshot snapshot = await Task.Run(() => ReadRefreshSnapshot(cachedFlagsPath));
					ApplyRefreshSnapshot(snapshot);
				} while(_pendingForcedRefresh && IsRefreshWanted);
			} catch(Exception ex) {
				LocationText = "Refresh failed";
				StatusLine = ex.Message;
			} finally {
				_refreshInFlight = false;
			}
		}

		private bool IsRefreshWanted => !IsHidden || IsToolsWindowOpen;

		private static PanelRefreshSnapshot ReadRefreshSnapshot(string? cachedFlagsPath)
		{
			bool isRunning = EmuApi.IsRunning();
			RomInfo rom = EmuApi.GetRomInfo();
			string romPath = rom.RomPath ?? "";
			string romName = rom.GetRomName();

			bool updateBuildFlags = false;
			string buildFlagsText = "-";
			string buildFlagsDetail = "";
			if(!string.Equals(romPath, cachedFlagsPath, StringComparison.Ordinal)) {
				updateBuildFlags = true;
				(buildFlagsText, buildFlagsDetail) = OracleDebugActions.DescribeBuildFlags(romPath);
			}

			if(!isRunning) {
				return new PanelRefreshSnapshot(false, romPath, romName, updateBuildFlags, buildFlagsText, buildFlagsDetail, false, "", 0, null);
			}

			bool isPaused = EmuApi.IsPaused();
			TimingInfo timing = EmuApi.GetTimingInfo(rom.ConsoleType.GetMainCpuType());
			string frameText = $"F {timing.FrameCount:N0}{(isPaused ? " ‖" : "")}";
			OraclePanelRuntimeSummary? summary = OraclePanelBridge.ReadRuntimeSummary();
			return new PanelRefreshSnapshot(true, romPath, romName, updateBuildFlags, buildFlagsText, buildFlagsDetail, isPaused, frameText, timing.FrameCount, summary);
		}

		private void ApplyRefreshSnapshot(PanelRefreshSnapshot snapshot)
		{
			_wasRunning = snapshot.IsRunning;
			RomText = string.IsNullOrWhiteSpace(snapshot.RomName) ? "-" : snapshot.RomName;
			if(snapshot.UpdateBuildFlags) {
				_buildFlagsRomPath = snapshot.RomPath;
				BuildFlagsText = snapshot.BuildFlagsText;
				BuildFlagsDetail = snapshot.BuildFlagsDetail;
			}

			UpdateDashboard(snapshot);
			if(!snapshot.IsRunning) {
				_buildFlagsRomPath = null;
				LocationText = "No game";
				LinkText = HealthText = FormText = FrameText = "";
				ModeText = WhereText = LinkDetailText = StatsText = StoryText = "-";
				CanFallToRoom = false;
				PauseButtonText = "Pause";
				return;
			}

			FrameText = snapshot.FrameText;
			PauseButtonText = snapshot.IsPaused ? "Resume" : "Pause";

			OraclePanelRuntimeSummary? s = snapshot.Summary;
			if(s == null) {
				LocationText = "State unavailable";
				return;
			}

			string arrow = s.LinkDirection switch { "Up" => "↑", "Down" => "↓", "Left" => "←", "Right" => "→", _ => "?" };
			LocationText = s.Indoors ? $"Room ${s.DungeonRoom:X3}" : $"OW ${s.AreaId:X2} {s.AreaName}";
			LinkText = $"{s.LinkX},{s.LinkY} {arrow}";
			HealthText = $"♥ {s.Health / 8.0:0.#}/{s.MaxHealth / 8.0:0.#}";
			FormText = s.LinkFormName;

			ModeText = $"{s.ModeName} · sub ${s.Submode:X2}";
			WhereText = s.Indoors
				? $"Room ${s.DungeonRoom:X3} (layout ${s.RoomLayout:X2})"
				: $"{s.AreaName} (area ${s.AreaId:X2})";
			LinkDetailText = $"{s.LinkX},{s.LinkY} {arrow} · state ${s.LinkState:X2} · {s.LinkFormName}";
			StatsText = $"HP {s.Health}/{s.MaxHealth} · MP {s.Magic} · Rupees {s.Rupees}";
			StoryText = $"GS {s.GameState} · Crys ${s.Crystals:X2} · Pend ${s.Pendants:X2}";
			CanFallToRoom = s.Indoors;
			if(IsToolsWindowOpen) {
				Cheats.RefreshValues();
			}
		}

		/// <summary>Structured state for the Overview dashboard (hearts, pips, cards).</summary>
		private void UpdateDashboard(PanelRefreshSnapshot snapshot)
		{
			IsRunning = snapshot.IsRunning && !snapshot.IsPaused;
			IsPaused = snapshot.IsRunning && snapshot.IsPaused;
			EmulationState = !snapshot.IsRunning ? "Stopped" : snapshot.IsPaused ? "Paused" : "Running";
			FrameNumberText = snapshot.IsRunning ? snapshot.FrameCount.ToString("N0") : "—";

			OraclePanelRuntimeSummary? s = snapshot.IsRunning ? snapshot.Summary : null;
			HasRuntime = s != null;
			if(s == null) {
				AreaName = snapshot.IsRunning ? "State unavailable" : "No game running";
				AreaDetail = snapshot.IsRunning ? "The Oracle runtime summary could not be read." : "Load the Oracle ROM to see live state.";
				RoomName = ModeName = LinkForm = LinkPosition = HeartsText = MagicText = RupeesText = GameStateText = "—";
				RoomDetail = ModeDetail = "";
				Magic = 0;
				UpdateHearts(0, 0);
				RebuildPips(0, 0);
				return;
			}

			string arrow = s.LinkDirection switch { "Up" => "↑", "Down" => "↓", "Left" => "←", "Right" => "→", _ => "?" };
			AreaName = s.Indoors ? s.RoomName : s.AreaName;
			AreaDetail = s.Indoors
				? $"Room ${s.DungeonRoom:X3} · layout ${s.RoomLayout:X2} · indoors"
				: $"Area ${s.AreaId:X2} · {s.MapName} · outdoors";
			RoomName = s.Indoors ? s.MapName : s.RoomName;
			RoomDetail = s.Indoors ? $"Area ${s.AreaId:X2} {s.AreaName}" : $"Room {s.RoomLabel}";
			ModeName = s.ModeName;
			ModeDetail = $"Submode ${s.Submode:X2} · Link state ${s.LinkState:X2}";
			LinkForm = s.LinkFormName;
			LinkPosition = $"{s.LinkX},{s.LinkY} {arrow}";
			HeartsText = $"{Math.Floor(s.Health / 4.0) / 2.0:0.#} / {s.MaxHealth / 8}";
			Magic = Math.Clamp(s.Magic, 0, 128);
			MagicText = $"{s.Magic} / 128";
			RupeesText = s.Rupees.ToString("N0");
			GameStateText = s.GameState.ToString();
			UpdateHearts(s.Health, s.MaxHealth);
			RebuildPips(s.Crystals, s.Pendants);
		}

		private void UpdateHearts(int health, int maxHealth)
		{
			int containers = Math.Clamp(maxHealth / 8, 0, 20);
			int key = containers * 1024 + Math.Clamp(health, 0, 255);
			if(key == _lastHeartsKey) {
				return;
			}
			_lastHeartsKey = key;
			Hearts.Clear();
			for(int i = 0; i < containers; i++) {
				double fill = Math.Clamp((health - i * 8) / 8.0, 0, 1);
				fill = Math.Floor(fill * 2) / 2; //Half hearts, like the game HUD
				Hearts.Add(new OracleHeartViewModel { FillWidth = OracleHeartViewModel.HeartWidth * fill });
			}
		}

		//Oracle keeps vanilla's crystal bit layout: D1 = $02 ... D6 = $01.
		private static readonly (string Label, int Mask)[] CrystalBits = {
			("1", 0x02), ("2", 0x10), ("3", 0x40), ("4", 0x20), ("5", 0x04), ("6", 0x01), ("7", 0x08)
		};

		private static readonly (int Mask, string Kind)[] PendantBits = {
			(0x04, "pendant-green"), (0x02, "pendant-blue"), (0x01, "pendant-red")
		};

		private void RebuildPips(int crystals, int pendants)
		{
			if(crystals == _lastCrystals && pendants == _lastPendants) {
				return;
			}
			_lastCrystals = crystals;
			_lastPendants = pendants;

			Crystals.Clear();
			int crystalCount = 0;
			foreach((string label, int mask) in CrystalBits) {
				bool lit = (crystals & mask) != 0;
				crystalCount += lit ? 1 : 0;
				Crystals.Add(new OraclePipViewModel { Label = label, IsLit = lit, Kind = "crystal", Tooltip = $"Dungeon {label} crystal (bit ${mask:X2})" });
			}
			Pendants.Clear();
			int pendantCount = 0;
			foreach((int mask, string kind) in PendantBits) {
				bool lit = (pendants & mask) != 0;
				pendantCount += lit ? 1 : 0;
				Pendants.Add(new OraclePipViewModel { IsLit = lit, Kind = kind, Tooltip = $"Pendant bit ${mask:X2}" });
			}
			CrystalCountText = $"{crystalCount} / 7";
			PendantCountText = $"{pendantCount} / 3";
		}

		private sealed record PanelRefreshSnapshot(
			bool IsRunning,
			string RomPath,
			string RomName,
			bool UpdateBuildFlags,
			string BuildFlagsText,
			string BuildFlagsDetail,
			bool IsPaused,
			string FrameText,
			uint FrameCount,
			OraclePanelRuntimeSummary? Summary
		);

		private async Task<bool> RunActionAsync(string source, Func<OracleActionResult> action)
		{
			if(IsCommandInFlight) {
				StatusLine = "Another action is still running.";
				return false;
			}

			IsCommandInFlight = true;
			try {
				OracleActionResult result = await Task.Run(action);
				StatusLine = result.Message;
				AppendLog(source, result.Success, result.Message);
				return result.Success;
			} catch(Exception ex) {
				StatusLine = $"{source} failed: {ex.Message}";
				AppendLog(source, false, ex.Message);
				return false;
			} finally {
				IsCommandInFlight = false;
				RequestRefresh(true);
			}
		}

		private static OracleActionResult ExecuteMacroStep(MacroStep step)
		{
			string Arg(string name, string fallback = "")
			{
				return step.Args != null && step.Args.TryGetValue(name, out string? value) ? value : fallback;
			}

			switch(step.Action) {
				case "apply_profile":
					return OracleDebugActions.ApplySaveProfile(Arg("profile"));
				case "setflag":
					return TryParseFlagValue(Arg("value"), out int flagValue)
						? OracleDebugActions.SetFlag(Arg("flag"), flagValue)
						: OracleActionResult.Fail($"Invalid flag value '{Arg("value")}'.");
				case "sync_sram":
					return OracleDebugActions.SyncSram();
				case "frame":
					return int.TryParse(Arg("frames", "1"), out int frames)
						? OracleDebugActions.StepFrames(frames)
						: OracleActionResult.Fail($"Invalid frame count '{Arg("frames")}'.");
				case "warp":
					return TryParseHex(Arg("entrance"), out int entrance)
						? OracleDebugActions.WarpToEntrance(entrance)
						: OracleActionResult.Fail($"Invalid entrance '{Arg("entrance")}'.");
				case "fall":
					return TryParseHex(Arg("room"), out int room)
						? OracleDebugActions.FallToRoom(room)
						: OracleActionResult.Fail($"Invalid room '{Arg("room")}'.");
				case "checkpoint":
					return OracleCheats.ApplyCheckpoint(Arg("id"));
				case "write":
					return TryParseHex(Arg("addr"), out int writeAddr) && TryParseFlagValue(Arg("value"), out int writeValue)
						? OracleDebugActions.WriteMemory((uint)writeAddr, writeValue)
						: OracleActionResult.Fail($"Invalid write '{Arg("addr")}' = '{Arg("value")}'.");
				case "spawn": {
					if(!TryParseHex(Arg("sprite"), out int sprite)) {
						return OracleActionResult.Fail($"Invalid sprite '{Arg("sprite")}'.");
					}
					string sx = Arg("x"), sy = Arg("y");
					if(sx.Length == 0 && sy.Length == 0) {
						return OracleDebugActions.SpawnSprite(sprite);
					}
					return TryParseHex(sx, out int x) && TryParseHex(sy, out int y)
						? OracleDebugActions.SpawnSprite(sprite, x, y)
						: OracleActionResult.Fail($"Invalid room point '{sx}', '{sy}'.");
				}
				default:
					return OracleActionResult.Fail($"Unsupported action '{step.Action}'.");
			}
		}

		private void AppendLog(string source, bool success, string details)
		{
			string sanitized = (details ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
			if(sanitized.Length > 220) {
				sanitized = sanitized.Substring(0, 220) + "...";
			}
			DateTime now = DateTime.Now;
			_sessionEntries.Add($"[{now:HH:mm:ss}] {(success ? "OK " : "ERR")} {source}: {sanitized}");
			if(_sessionEntries.Count > MaxSessionEntries) {
				_sessionEntries.RemoveRange(0, _sessionEntries.Count - MaxSessionEntries);
			}
			LogEntries.Insert(0, new OracleLogEntryViewModel {
				Time = now.ToString("HH:mm:ss"),
				Source = source,
				Message = sanitized,
				Success = success
			});
			while(LogEntries.Count > MaxSessionEntries) {
				LogEntries.RemoveAt(LogEntries.Count - 1);
			}
			this.RaisePropertyChanged(nameof(HasLogEntries));
			SessionLog = string.Join(Environment.NewLine, _sessionEntries);
		}

		private static bool TryParseHex(string? text, out int value)
		{
			string trimmed = (text ?? "").Trim().TrimStart('$');
			if(trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
				trimmed = trimmed.Substring(2);
			}
			return int.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
		}

		private static bool TryParseFlagValue(string text, out int value)
		{
			switch(text.Trim().ToLowerInvariant()) {
				case "true": case "yes": case "on": value = 1; return true;
				case "false": case "no": case "off": value = 0; return true;
			}
			if(text.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase) || text.Trim().StartsWith("$")) {
				return TryParseHex(text, out value);
			}
			return int.TryParse(text.Trim(), out value);
		}

		private void ParseAndValidateMacroProfile(string json)
		{
			using JsonDocument doc = JsonDocument.Parse(json);
			JsonElement root = doc.RootElement;
			if(root.ValueKind != JsonValueKind.Object) {
				throw new InvalidDataException("Root must be an object.");
			}

			HashSet<string> rootAllowed = new(StringComparer.Ordinal) { "macros", "version", "name" };
			foreach(JsonProperty property in root.EnumerateObject()) {
				if(!rootAllowed.Contains(property.Name)) {
					throw new InvalidDataException($"Unexpected root key '{property.Name}'.");
				}
			}

			if(!root.TryGetProperty("macros", out JsonElement macrosElement) || macrosElement.ValueKind != JsonValueKind.Array) {
				throw new InvalidDataException("Missing required 'macros' array.");
			}

			foreach(JsonElement macroElement in macrosElement.EnumerateArray()) {
				ParsedMacro macro = ParseMacro(macroElement);
				MacroButtons.Add(new OracleMacroButtonViewModel {
					Id = macro.Id,
					Label = macro.Label,
					Shortcut = macro.Shortcut,
					IsPrimary = macro.Primary
				});
				_macroStepsById[macro.Id] = macro.Steps;
			}
		}

		private static ParsedMacro ParseMacro(JsonElement macroElement)
		{
			if(macroElement.ValueKind != JsonValueKind.Object) {
				throw new InvalidDataException("Each macro must be an object.");
			}

			HashSet<string> allowed = new(StringComparer.Ordinal) { "id", "label", "shortcut", "primary", "steps" };
			foreach(JsonProperty property in macroElement.EnumerateObject()) {
				if(!allowed.Contains(property.Name)) {
					throw new InvalidDataException($"Unexpected macro key '{property.Name}'.");
				}
			}

			string id = GetRequiredString(macroElement, "id");
			string label = GetRequiredString(macroElement, "label");
			string shortcut = GetOptionalString(macroElement, "shortcut");
			bool primary = GetOptionalBool(macroElement, "primary");

			if(!macroElement.TryGetProperty("steps", out JsonElement stepsElement) || stepsElement.ValueKind != JsonValueKind.Array) {
				throw new InvalidDataException($"Macro '{id}' requires a 'steps' array.");
			}
			List<MacroStep> steps = new();
			foreach(JsonElement stepElement in stepsElement.EnumerateArray()) {
				steps.Add(ParseStep(id, stepElement));
			}
			if(steps.Count == 0) {
				throw new InvalidDataException($"Macro '{id}' has no steps.");
			}

			return new ParsedMacro(id, label, shortcut, primary, steps);
		}

		private static MacroStep ParseStep(string macroId, JsonElement stepElement)
		{
			if(stepElement.ValueKind != JsonValueKind.Object) {
				throw new InvalidDataException($"Macro '{macroId}' has a non-object step.");
			}

			HashSet<string> allowed = new(StringComparer.Ordinal) { "action", "args" };
			foreach(JsonProperty property in stepElement.EnumerateObject()) {
				if(!allowed.Contains(property.Name)) {
					throw new InvalidDataException($"Macro '{macroId}' has unexpected step key '{property.Name}'.");
				}
			}

			string action = GetRequiredString(stepElement, "action");
			if(action == "fly") {
				throw new InvalidDataException($"Macro '{macroId}' uses 'fly', which was removed. Use 'warp' with an 'entrance' arg.");
			}
			if(!AllowedMacroActions.Contains(action)) {
				throw new InvalidDataException($"Macro '{macroId}' uses unsupported action '{action}'.");
			}

			Dictionary<string, string>? args = null;
			if(stepElement.TryGetProperty("args", out JsonElement argsElement)) {
				if(argsElement.ValueKind != JsonValueKind.Object) {
					throw new InvalidDataException($"Macro '{macroId}' step '{action}' has invalid 'args' value.");
				}
				args = new Dictionary<string, string>(StringComparer.Ordinal);
				foreach(JsonProperty property in argsElement.EnumerateObject()) {
					if(property.Value.ValueKind != JsonValueKind.String) {
						throw new InvalidDataException($"Macro '{macroId}' step '{action}' arg '{property.Name}' must be a string.");
					}
					args[property.Name] = property.Value.GetString() ?? string.Empty;
				}
			}

			return new MacroStep(action, args);
		}

		private static string GetRequiredString(JsonElement element, string property)
		{
			if(!element.TryGetProperty(property, out JsonElement value) || value.ValueKind != JsonValueKind.String) {
				throw new InvalidDataException($"Missing required string '{property}'.");
			}
			string result = value.GetString() ?? string.Empty;
			if(string.IsNullOrWhiteSpace(result)) {
				throw new InvalidDataException($"Property '{property}' cannot be empty.");
			}
			return result.Trim();
		}

		private static string GetOptionalString(JsonElement element, string property)
		{
			if(!element.TryGetProperty(property, out JsonElement value)) {
				return string.Empty;
			}
			if(value.ValueKind != JsonValueKind.String) {
				throw new InvalidDataException($"Property '{property}' must be a string.");
			}
			return value.GetString()?.Trim() ?? string.Empty;
		}

		private static bool GetOptionalBool(JsonElement element, string property)
		{
			if(!element.TryGetProperty(property, out JsonElement value)) {
				return false;
			}
			if(value.ValueKind != JsonValueKind.True && value.ValueKind != JsonValueKind.False) {
				throw new InvalidDataException($"Property '{property}' must be a boolean.");
			}
			return value.GetBoolean();
		}

		private static string ExpandHome(string? path)
		{
			if(string.IsNullOrWhiteSpace(path)) {
				return string.Empty;
			}
			string trimmed = path.Trim();
			if(trimmed.StartsWith("~", StringComparison.Ordinal)) {
				string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
				return Path.Combine(home, trimmed.TrimStart('~').TrimStart(Path.DirectorySeparatorChar));
			}
			return trimmed;
		}

		private static readonly HashSet<string> AllowedMacroActions = new(StringComparer.Ordinal) {
			"apply_profile",
			"setflag",
			"sync_sram",
			"frame",
			"warp",
			"fall",
			"checkpoint",
			"write",
			"spawn"
		};

		private sealed record class MacroStep(string Action, IReadOnlyDictionary<string, string>? Args);
		private sealed record class ParsedMacro(string Id, string Label, string Shortcut, bool Primary, List<MacroStep> Steps);
	}
}
