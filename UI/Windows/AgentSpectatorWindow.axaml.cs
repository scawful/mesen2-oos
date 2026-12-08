using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Mesen.Utilities;
using Mesen.ViewModels;

namespace Mesen.Windows
{
	/// <summary>
	/// Watches an agent's (usually headless) Mesen process live. Read-only: see AgentSpectatorSession.
	/// </summary>
	public class AgentSpectatorWindow : MesenWindow
	{
		private readonly AgentSpectatorViewModel _model = new();
		private readonly DispatcherTimer _refreshTimer;
		private readonly string _recordsDir = AgentSessionDiscovery.DefaultRecordsDir();
		private Image _image = null!;
		private ListBox _actionsList = null!;

		private AgentSpectatorSession? _spectator;
		private int _generation;

		// Newest decoded frame waiting for the UI thread; older ones are overwritten (latest wins).
		private sealed record BgraFrame(byte[] Data, int Width, int Height);
		private BgraFrame? _pendingBgra;
		private Bitmap? _pendingPng;
		private int _renderQueued;
		private WriteableBitmap? _front;
		private WriteableBitmap? _back;
		private Bitmap? _shown;

		public AgentSpectatorWindow()
		{
			InitializeComponent();
			DataContext = _model;
			_model.PropertyChanged += OnModelPropertyChanged;
			_refreshTimer = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) => RefreshSessions());
		}

		private void InitializeComponent()
		{
			AvaloniaXamlLoader.Load(this);
			_image = this.GetControl<Image>("FrameImage");
			_actionsList = this.GetControl<ListBox>("ActionsList");
		}

		protected override void OnOpened(EventArgs e)
		{
			base.OnOpened(e);
			RefreshSessions();
			_refreshTimer.Start();
		}

		protected override void OnClosed(EventArgs e)
		{
			_refreshTimer.Stop();
			_model.PropertyChanged -= OnModelPropertyChanged;
			// Wait briefly so the LIVE stream this window started is stopped before the app might exit.
			StopSpectator(wait: true);
			base.OnClosed(e);
		}

		private void RefreshSessions()
		{
			string? own = OracleAgentStatus.GetLocalSocketPath();
			Task.Run(() => AgentSessionDiscovery.Discover(_recordsDir, "/tmp", AgentSessionDiscovery.DefaultProbeSessionsFile(), own))
				.ContinueWith(t => {
					if(t.IsCompletedSuccessfully) {
						Dispatcher.UIThread.Post(() => _model.SetSessions(t.Result));
					}
				});
		}

		private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if(e.PropertyName != nameof(AgentSpectatorViewModel.SelectedSession)) {
				return;
			}
			AgentSessionInfo? selected = _model.SelectedSession;
			if(selected == null) {
				// The list was rebuilt; the running spectator keeps going until its session ends.
				return;
			}
			if(_spectator != null && _spectator.Info.SocketPath == selected.SocketPath && _spectator.Info.Pid == selected.Pid) {
				return;
			}
			StartSpectator(selected);
		}

		private void StartSpectator(AgentSessionInfo info)
		{
			StopSpectator(wait: false);
			int generation = ++_generation;
			_model.BeginWatching(info);
			ClearFrame();

			AgentSpectatorSession spectator = new AgentSpectatorSession(info, _recordsDir);
			spectator.BgraFrame += (data, w, h) => {
				if(generation != _generation) return;
				Interlocked.Exchange(ref _pendingBgra, new BgraFrame(data, w, h));
				QueueRender();
			};
			spectator.PngFrame += png => {
				if(generation != _generation) return;
				try {
					using MemoryStream ms = new MemoryStream(png);
					Bitmap bmp = new Bitmap(ms);
					Interlocked.Exchange(ref _pendingPng, bmp)?.Dispose();
					QueueRender();
				} catch {
				}
			};
			spectator.OverlayUpdated += overlay => Dispatcher.UIThread.Post(() => {
				if(generation != _generation) return;
				_model.ApplyOverlay(overlay);
				if(overlay.NewActions.Count > 0 && _model.Actions.Count > 0) {
					_actionsList.ScrollIntoView(_model.Actions.Count - 1);
				}
			});
			spectator.StatusChanged += status => Dispatcher.UIThread.Post(() => {
				if(generation == _generation) _model.StatusText = status;
			});
			spectator.Ended += reason => Dispatcher.UIThread.Post(() => {
				if(generation != _generation) return;
				StopSpectator(wait: false);
				_model.EndWatching(reason + " The last frame stays on screen.");
				RefreshSessions();
			});
			_spectator = spectator;
			spectator.Start();
		}

		private void StopSpectator(bool wait)
		{
			AgentSpectatorSession? spectator = _spectator;
			_spectator = null;
			_generation++;
			if(spectator == null) {
				return;
			}
			Task stop = Task.Run(async () => await spectator.DisposeAsync());
			if(wait) {
				stop.Wait(2000);
			}
			_model.IsWatching = false;
		}

		private void QueueRender()
		{
			if(Interlocked.Exchange(ref _renderQueued, 1) == 0) {
				Dispatcher.UIThread.Post(RenderPending, DispatcherPriority.Render);
			}
		}

		private void RenderPending()
		{
			Interlocked.Exchange(ref _renderQueued, 0);
			Bitmap? png = Interlocked.Exchange(ref _pendingPng, null);
			if(png != null) {
				Bitmap? previous = _shown;
				_image.Source = png;
				_shown = png;
				_model.HasFrame = true;
				if(previous != null && previous != _front && previous != _back) {
					previous.Dispose();
				}
			}

			BgraFrame? frame = Interlocked.Exchange(ref _pendingBgra, null);
			if(frame == null) {
				return;
			}
			// Two bitmaps, swapped each frame, so the Image sees a new Source and redraws.
			if(_back == null || _back.PixelSize.Width != frame.Width || _back.PixelSize.Height != frame.Height) {
				_back?.Dispose();
				_back = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
			}
			using(ILockedFramebuffer fb = _back.Lock()) {
				int rowBytes = frame.Width * 4;
				for(int y = 0; y < frame.Height; y++) {
					Marshal.Copy(frame.Data, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
				}
			}
			Bitmap? old = _shown;
			_image.Source = _back;
			_shown = _back;
			_model.HasFrame = true;
			if(old != null && old != _front && old != _back) {
				old.Dispose();
			}
			(_front, _back) = (_back, _front);
		}

		private void ClearFrame()
		{
			Interlocked.Exchange(ref _pendingBgra, null);
			Interlocked.Exchange(ref _pendingPng, null)?.Dispose();
			_image.Source = null;
			_model.HasFrame = false;
			if(_shown != null && _shown != _front && _shown != _back) {
				_shown.Dispose();
			}
			_shown = null;
		}

		private void OnRefreshClick(object? sender, RoutedEventArgs e) => RefreshSessions();

		private void OnWatchClick(object? sender, RoutedEventArgs e)
		{
			if(sender is Button { Tag: AgentSessionInfo info }) {
				// Selecting the row starts watching (OnModelPropertyChanged); restart if it is already selected but stopped.
				if(_model.SelectedSession == info && _spectator == null) {
					StartSpectator(info);
				} else {
					_model.SelectedSession = info;
				}
			}
		}

		private void OnStopClick(object? sender, RoutedEventArgs e)
		{
			StopSpectator(wait: false);
			_model.SelectedSession = null;
			_model.EndWatching("Stopped watching. The agent's run continues.");
		}

		private async void OnSavePngClick(object? sender, RoutedEventArgs e)
		{
			Bitmap? frame = _shown;
			if(frame == null || StorageProvider == null) {
				return;
			}
			IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions() {
				Title = "Save spectator frame",
				DefaultExtension = "png",
				SuggestedFileName = $"agent-{DateTime.Now:yyyyMMdd-HHmmss}.png"
			});
			if(file != null) {
				await using Stream stream = await file.OpenWriteAsync();
				frame.Save(stream);
			}
		}
	}
}
