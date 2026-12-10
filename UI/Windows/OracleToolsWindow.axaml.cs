using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Mesen.Utilities;
using Mesen.ViewModels;
using System;
using System.IO;
using System.Linq;

namespace Mesen.Windows
{
	/// <summary>
	/// Standalone Oracle Tools window: travel, items, progress, capture, macros, and log,
	/// plus an overview dashboard. Replaces the tools pane that used to be docked beside
	/// the game. The view model is owned by MainWindowViewModel, so state survives closing
	/// and reopening the window.
	/// </summary>
	public class OracleToolsWindow : MesenWindow
	{
		private OracleDebugPanelViewModel? ViewModel => DataContext as OracleDebugPanelViewModel;

		/// <summary>Raised when this window gains or loses focus, or its focused element changes.</summary>
		public static event EventHandler? FocusStateChanged;

		[Obsolete("For designer only")]
		public OracleToolsWindow() : this(new OracleDebugPanelViewModel()) { }

		public OracleToolsWindow(OracleDebugPanelViewModel model)
		{
			InitializeComponent();
			DataContext = model;
			model.IsToolsWindowOpen = true;
			AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel, true);
			Activated += (s, e) => FocusStateChanged?.Invoke(this, EventArgs.Empty);
			Deactivated += (s, e) => FocusStateChanged?.Invoke(this, EventArgs.Empty);
			AddHandler(GotFocusEvent, (s, e) => FocusStateChanged?.Invoke(this, EventArgs.Empty), RoutingStrategies.Bubble, true);
			AddHandler(LostFocusEvent, (s, e) => FocusStateChanged?.Invoke(this, EventArgs.Empty), RoutingStrategies.Bubble, true);
		}

		private void InitializeComponent()
		{
			AvaloniaXamlLoader.Load(this);
		}

		/// <summary>True when the open tools window is the active window.</summary>
		public static bool IsActiveToolsWindow => FindOpen()?.IsActive == true;

		/// <summary>True when the user is typing in a text box in the active tools window.</summary>
		public static bool IsTextInputFocused {
			get {
				OracleToolsWindow? wnd = FindOpen();
				return wnd != null && wnd.IsActive && wnd.FocusManager?.GetFocusedElement() is TextBox;
			}
		}

		/// <summary>Opens the tools window beside <paramref name="owner"/>, or closes it if already open.</summary>
		public static void Toggle(Window owner)
		{
			OracleToolsWindow? existing = FindOpen();
			if(existing != null) {
				existing.Close();
				return;
			}
			Open(owner);
		}

		public static void Open(Window owner)
		{
			OracleToolsWindow? existing = FindOpen();
			if(existing != null) {
				existing.Activate();
				return;
			}

			OracleToolsWindow wnd = new OracleToolsWindow(MainWindowViewModel.Instance.OracleDebugPanel);
			wnd.WindowStartupLocation = WindowStartupLocation.Manual;
			//Same as WindowExtensions.CenterWindow: position once opened, since a Position set
			//before Show is not applied reliably on macOS / mixed-DPI setups.
			EventHandler? onOpened = null;
			onOpened = (s, e) => {
				wnd.Opened -= onOpened;
				wnd.Position = GetDockedPosition(owner, wnd);
			};
			wnd.Opened += onOpened;
			wnd.Show();
		}

		private static OracleToolsWindow? FindOpen()
		{
			if(Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
				return desktop.Windows.OfType<OracleToolsWindow>().FirstOrDefault();
			}
			return null;
		}

		/// <summary>
		/// Right of the game window when it fits, else left of it. On a screen too narrow for
		/// either, use the side with more room and clamp to the screen so it covers as little
		/// of the game as possible.
		/// </summary>
		private static PixelPoint GetDockedPosition(Window owner, Window wnd)
		{
			//Everything in screen coordinates: PointToScreen and Screen bounds share one space.
			//Convert the tools window's DIP size with Screen.Scaling, not RenderScaling: on macOS
			//screen coordinates are points (Scaling 1) while RenderScaling is the backing scale (2).
			Screen? screen = owner.Screens.ScreenFromVisual(owner);
			double scale = screen?.Scaling ?? owner.RenderScaling;
			int width = (int)Math.Round((wnd.FrameSize?.Width ?? wnd.Width) * scale);
			int height = (int)Math.Round((wnd.FrameSize?.Height ?? wnd.Height) * scale);
			int gap = (int)Math.Round(12 * scale);

			PixelPoint ownerTopLeft = owner.PointToScreen(new Point(0, 0));
			PixelPoint ownerTopRight = owner.PointToScreen(new Point(owner.Bounds.Width, 0));
			int top = owner.Position.Y; //frame top, so the title bars line up

			if(screen == null) {
				return new PixelPoint(ownerTopRight.X + gap, top);
			}

			PixelRect work = screen.WorkingArea;
			int y = Math.Clamp(top, work.Y, Math.Max(work.Y, work.Bottom - height));
			if(ownerTopRight.X + gap + width <= work.Right) {
				return new PixelPoint(ownerTopRight.X + gap, y);
			}
			if(ownerTopLeft.X - gap - width >= work.X) {
				return new PixelPoint(ownerTopLeft.X - gap - width, y);
			}

			//Too narrow for either side: hug the edge with more room, covering as little of the game as possible.
			int roomRight = work.Right - ownerTopRight.X;
			int roomLeft = ownerTopLeft.X - work.X;
			int x = roomRight >= roomLeft ? work.Right - width : work.X;
			return new PixelPoint(Math.Clamp(x, work.X, Math.Max(work.X, work.Right - width)), y);
		}

		protected override void OnClosed(EventArgs e)
		{
			if(ViewModel != null) {
				ViewModel.IsToolsWindowOpen = false;
			}
			//The view model is shared with MainWindowViewModel: detach it before
			//MesenWindow.OnClosed tries to dispose the DataContext.
			DataContext = null;
			base.OnClosed(e);
			FocusStateChanged?.Invoke(this, EventArgs.Empty);
		}

		private void OnWindowKeyDown(object? sender, KeyEventArgs e)
		{
			KeyModifiers command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
			if(e.Key == Key.O && e.KeyModifiers == (command | KeyModifiers.Shift)) {
				Close();
				e.Handled = true;
				return;
			}

			//Cmd/Ctrl+1..7 jumps between pages.
			if(e.KeyModifiers == command && e.Key >= Key.D1 && e.Key <= Key.D7 && ViewModel != null) {
				ViewModel.SelectedToolPageIndex = e.Key - Key.D1;
				e.Handled = true;
				return;
			}

			//Escape leaves a text box (Enter too, for single-line boxes).
			if(FocusManager?.GetFocusedElement() is TextBox box && (e.Key == Key.Escape || (e.Key == Key.Enter && !box.AcceptsReturn))) {
				FocusManager.ClearFocus();
				e.Handled = true;
			}
		}

		private void OnRefreshClick(object? sender, RoutedEventArgs e) => ViewModel?.RequestRefresh(true);
		private void OnPauseClick(object? sender, RoutedEventArgs e) => ViewModel?.TogglePause();

		private async void OnFrameAdvanceClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.ExecuteFrameAdvanceAsync();
			}
		}

		// ---- Travel ----

		private async void OnWarpChoiceClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.Cheats.ExecuteWarpAsync();
			}
		}

		private async void OnWarpChoiceDoubleTapped(object? sender, TappedEventArgs e)
		{
			if(ViewModel != null && ViewModel.Cheats.SelectedWarp != null && !ViewModel.IsCommandInFlight) {
				await ViewModel.Cheats.ExecuteWarpAsync();
			}
		}

		private async void OnJumpCheckpointClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel?.Cheats.SelectedCheckpoint == null) {
				return;
			}
			if(!ViewModel.Cheats.SelectedCheckpoint.IsTodo) {
				DialogResult answer = await MessageBox.Show(this, ViewModel.Cheats.ConfirmCheckpointText(), "Jump to checkpoint", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
				if(answer != DialogResult.OK) {
					return;
				}
			}
			await ViewModel.Cheats.ExecuteCheckpointAsync();
		}

		private async void OnWarpEntranceClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.ExecuteWarpEntranceAsync();
			}
		}

		private async void OnFallToRoomClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.ExecuteFallToRoomAsync();
			}
		}

		private async void OnSpawnSpriteClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.ExecuteSpawnSpriteAsync();
			}
		}

		// ---- Items ----

		private async void OnRefillClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.Cheats.ExecuteRefillAsync();
			}
		}

		// ---- Progress ----

		private async void OnApplyPresetClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.ExecuteApplyPresetAsync();
			}
		}

		private async void OnSetFlagOnClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.ExecuteSetFlagAsync(true);
			}
		}

		private async void OnSetFlagOffClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.ExecuteSetFlagAsync(false);
			}
		}

		private async void OnSyncSramClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.ExecuteSyncSramAsync();
			}
		}

		private void OnOpenAgentSpectatorClick(object? sender, RoutedEventArgs e)
		{
			ApplicationHelper.GetOrCreateUniqueWindow(this, () => new AgentSpectatorWindow());
		}

		private void OnOpenSaveDataEditorClick(object? sender, RoutedEventArgs e)
		{
			ApplicationHelper.GetOrCreateUniqueWindow(this, () => new OracleSaveDataEditorWindow());
		}

		// ---- Capture ----

		private async void OnCaptureStateClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.ExecuteCaptureStateAsync();
			}
		}

		private async void OnPlayJumpClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel?.SelectedPlayJump == null) {
				return;
			}
			DialogResult answer = await MessageBox.Show(
				this,
				"Jump to " + ViewModel.SelectedPlayJump.Display + "? This writes story bytes and warps, or loads the savestate.",
				"Oracle",
				MessageBoxButtons.YesNo,
				MessageBoxIcon.Warning
			);
			if(answer == DialogResult.Yes) {
				await ViewModel.ExecutePlayJumpAsync();
			}
		}

		private void OnReloadPlayCatalogClick(object? sender, RoutedEventArgs e) => ViewModel?.ReloadPlayCatalog();
		private void OnPlayLooksGoodClick(object? sender, RoutedEventArgs e) => ViewModel?.SavePlayFeedback("looks_good");
		private void OnPlayNeedsChangesClick(object? sender, RoutedEventArgs e) => ViewModel?.SavePlayFeedback("needs_changes");
		private void OnPlayCommentClick(object? sender, RoutedEventArgs e) => ViewModel?.SavePlayFeedback("comment");

		// ---- Macros ----

		private async void OnReloadMacrosClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null) {
				await ViewModel.ReloadMacrosAsync();
			}
		}

		private async void OnRunMacroClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel == null || sender is not Button button || button.Tag is not string macroId) {
				return;
			}
			await ViewModel.RunMacroAsync(macroId);
		}

		// ---- Log ----

		private async void OnCopyLogClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel != null && Clipboard != null) {
				await Clipboard.SetTextAsync(ViewModel.GetSessionLogText());
			}
		}

		private async void OnSaveLogClick(object? sender, RoutedEventArgs e)
		{
			if(ViewModel == null) {
				return;
			}

			IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions() {
				Title = "Save Oracle session log",
				DefaultExtension = "txt",
				SuggestedFileName = "oracle_tools_log.txt"
			});
			if(file == null) {
				return;
			}

			await using Stream stream = await file.OpenWriteAsync();
			using StreamWriter writer = new StreamWriter(stream);
			await writer.WriteAsync(ViewModel.GetSessionLogText());
		}

		private void OnClearLogClick(object? sender, RoutedEventArgs e) => ViewModel?.ClearSessionLog();
	}
}
