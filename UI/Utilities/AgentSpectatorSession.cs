using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Mesen.Utilities
{
	public enum SpectatorVideoMode
	{
		None,
		Live,
		Screenshot
	}

	/// <summary>What the overlay shows; produced about twice a second.</summary>
	public sealed class SpectatorOverlay
	{
		public string RomName { get; init; } = "";
		public long Frame { get; init; }
		public double MeasuredFps { get; init; }
		public bool Paused { get; init; }
		public bool Debugging { get; init; }
		public string Step { get; init; } = "";
		public string Location { get; init; } = "";
		public string Health { get; init; } = "";
		public string Items { get; init; } = "";
		public string LinkPosition { get; init; } = "";
		public string LastInput { get; init; } = "";
		public string Video { get; init; } = "";
		public IReadOnlyList<string> NewActions { get; init; } = Array.Empty<string>();
	}

	/// <summary>
	/// Watches one agent session: a LIVE frame stream (or SCREENSHOT polling when LIVE is unavailable)
	/// plus a 2 Hz overlay poll. Never pauses, resumes, sends input, loads or saves state, or attaches
	/// the debugger. Runs on background threads; events fire on those threads.
	/// </summary>
	public sealed class AgentSpectatorSession : IAsyncDisposable
	{
		private const int TickMs = 125;            // screenshot fallback: 8 fps
		private const int OverlayEveryTicks = 4;   // 2 Hz
		private const int StepEveryTicks = 16;     // 0.5 Hz
		private const int MaxLiveRestarts = 3;

		private readonly AgentSessionInfo _info;
		private readonly string _recordsDir;
		private readonly string _fifoDir;
		private readonly Func<int, bool> _isAlive;
		private readonly SpectatorConnection _conn;
		private readonly CancellationTokenSource _cts = new();
		private readonly int _uiPid = Environment.ProcessId;
		private static int _fifoSerial;
		private Task? _loop;

		private SpectatorVideoMode _mode = SpectatorVideoMode.None;
		private string _videoNote = "";
		private LiveFifoReader? _reader;
		private string? _fifoPath;
		private uint _every = 1;
		private bool _frameGate;
		private long _windowFrames;
		private DateTime _windowStart;
		private double _deliveredFps;
		private int _retuneVotes;
		private int _liveRestarts;

		private bool _modernBuild;
		private ulong _lastSeq;
		private string _romName = "";
		private string _step;
		private string _lastInput = "";
		private long _lastFrame = -1;
		private DateTime _lastFrameAt;
		private double _fps;
		private bool _paused;
		private bool _haveFrame;

		public event Action<byte[], int, int>? BgraFrame;
		public event Action<byte[]>? PngFrame;
		public event Action<SpectatorOverlay>? OverlayUpdated;
		public event Action<string>? StatusChanged;
		public event Action<string>? Ended;

		public AgentSessionInfo Info => _info;
		public SpectatorVideoMode Mode => _mode;
		public uint Every => _every;

		public AgentSpectatorSession(AgentSessionInfo info, string recordsDir, string fifoDir = "/tmp", Func<int, bool>? isAlive = null)
		{
			_info = info;
			_recordsDir = recordsDir;
			_fifoDir = fifoDir;
			_isAlive = isAlive ?? SpectatorNative.IsProcessAlive;
			_conn = new SpectatorConnection(info.SocketPath);
			_step = info.Step;
		}

		public void Start()
		{
			_loop ??= Task.Run(() => RunAsync(_cts.Token));
		}

		private async Task RunAsync(CancellationToken ct)
		{
			bool initialized = false;
			int tick = 0;
			StatusChanged?.Invoke("Connecting…");
			try {
				while(!ct.IsCancellationRequested) {
					if(!File.Exists(_info.SocketPath) || !_isAlive(_info.Pid)) {
						Ended?.Invoke("Session ended (socket or process gone).");
						return;
					}
					try {
						if(!initialized) {
							await InitializeAsync(ct).ConfigureAwait(false);
							initialized = true;
							tick = 0;
						}

						if(_mode == SpectatorVideoMode.Live && _reader != null && !_reader.IsRunning) {
							await RecoverLiveAsync(ct).ConfigureAwait(false);
						}
						if(_mode == SpectatorVideoMode.Screenshot && (!_paused || !_haveFrame)) {
							await PollScreenshotAsync(ct).ConfigureAwait(false);
						}
						if(tick % OverlayEveryTicks == 0) {
							if(tick % StepEveryTicks == 0) {
								_step = AgentSessionDiscovery.ReadStep(_recordsDir, _info.RecordId) is { Length: > 0 } s ? s : _step;
							}
							await PollOverlayAsync(ct).ConfigureAwait(false);
							await MaybeRetuneAsync(ct).ConfigureAwait(false);
						}
					} catch(IOException ex) {
						initialized = false;
						await StopVideoAsync(sendStop: false).ConfigureAwait(false);
						StatusChanged?.Invoke($"Waiting for session socket… ({ex.Message})");
						await Task.Delay(1000, ct).ConfigureAwait(false);
						continue;
					}
					tick++;
					await Task.Delay(TickMs, ct).ConfigureAwait(false);
				}
			} catch(OperationCanceledException) {
			} catch(Exception ex) {
				Ended?.Invoke("Spectator stopped: " + ex.Message);
			}
		}

		private async Task InitializeAsync(CancellationToken ct)
		{
			JsonObject rom = await _conn.SendAsync("ROMINFO", null, ct).ConfigureAwait(false);
			_romName = rom["data"] is JsonObject romData ? AgentSessionDiscovery.Str(romData, "filename") : "";

			// COMMAND_HISTORY since= marks builds from 2026-11-23 on; those read GAMESTATE from WRAM
			// without attaching the debugger, so only they get the rich overlay.
			JsonObject hist = await _conn.SendAsync("COMMAND_HISTORY", Args("since", "0", "count", "1"), ct).ConfigureAwait(false);
			_modernBuild = hist["data"] is JsonObject histData && histData["latestSeq"] != null;
			if(_modernBuild) {
				ulong latest = (ulong)Num(hist["data"]!["latestSeq"]);
				_lastSeq = latest > 30 ? latest - 30 : 0;
			}

			// Measure the agent's real frame rate before choosing the LIVE interval.
			await PollStateAsync(ct).ConfigureAwait(false);
			await Task.Delay(400, ct).ConfigureAwait(false);
			await PollStateAsync(ct).ConfigureAwait(false);
			_every = _paused ? 2 : SpectatorPolicy.ComputeEvery(_fps);
			_liveRestarts = 0;
			await StartVideoAsync(ct).ConfigureAwait(false);
		}

		private async Task StartVideoAsync(CancellationToken ct)
		{
			JsonObject status = await _conn.SendAsync("LIVE", Args("action", "status"), ct).ConfigureAwait(false);
			if(status["success"]?.GetValue<bool>() != true) {
				UseScreenshots("LIVE is not supported by this Mesen build: " + Error(status));
				return;
			}
			if(status["data"] is JsonObject live && live["active"]?.GetValue<bool>() == true) {
				string path = AgentSessionDiscovery.Str(live, "video_path");
				int owner = SpectatorPolicy.OwnerPid(path);
				if(owner == _uiPid || SpectatorPolicy.IsAbandonedSpectatorStream(path, _uiPid, _isAlive)) {
					// Our own leftover, or one from a spectator that exited without stopping it.
					await _conn.SendAsync("LIVE", Args("action", "stop"), ct).ConfigureAwait(false);
				} else {
					UseScreenshots(owner > 0 ? $"another spectator (pid {owner}) holds the LIVE stream" : "the agent's own LIVE stream is active");
					return;
				}
			}

			string fifo = SpectatorPolicy.FifoPath(_fifoDir, _uiPid, Interlocked.Increment(ref _fifoSerial));
			LiveFifoReader reader;
			try {
				LiveFifoReader.CreateFifo(fifo);
				reader = LiveFifoReader.Open(fifo);
			} catch(Exception ex) {
				TryDelete(fifo);
				UseScreenshots("could not create the frame pipe: " + ex.Message);
				return;
			}

			JsonObject start = await _conn.SendAsync("LIVE", Args("action", "start", "video", fifo, "every", _every.ToString(CultureInfo.InvariantCulture)), ct).ConfigureAwait(false);
			if(start["success"]?.GetValue<bool>() != true || start["data"] is not JsonObject data) {
				reader.Dispose();
				TryDelete(fifo);
				UseScreenshots("LIVE start failed: " + Error(start));
				return;
			}
			// Builds without frame_gate render a full camera frame on every emulated frame while LIVE is on,
			// which slows an unthrottled run; SCREENSHOT is encoded on the socket thread instead.
			_frameGate = data["frame_gate"]?.GetValue<bool>() == true;
			if(!_frameGate && _fps > SpectatorPolicy.UnthrottledFps) {
				reader.Dispose();
				TryDelete(fifo);
				await _conn.SendAsync("LIVE", Args("action", "stop"), ct).ConfigureAwait(false);
				UseScreenshots($"this Mesen build's LIVE would slow an unthrottled run ({_fps:0} fps)");
				return;
			}
			int width = (int)Num(data["width"]);
			int height = (int)Num(data["height"]);
			if(width <= 0 || height <= 0) {
				reader.Dispose();
				TryDelete(fifo);
				await _conn.SendAsync("LIVE", Args("action", "stop"), ct).ConfigureAwait(false);
				UseScreenshots("LIVE reported no frame size");
				return;
			}
			_reader = reader;
			_fifoPath = fifo;
			_windowFrames = 0;
			_windowStart = DateTime.UtcNow;
			_mode = SpectatorVideoMode.Live;
			_videoNote = "";
			reader.Start(width * height * 4, frame => {
				_haveFrame = true;
				BgraFrame?.Invoke(frame, width, height);
			});
			StatusChanged?.Invoke($"Watching live ({width}x{height}, every {_every} frame{(_every == 1 ? "" : "s")}).");
		}

		private async Task RecoverLiveAsync(CancellationToken ct)
		{
			await StopVideoAsync(sendStop: true).ConfigureAwait(false);
			if(++_liveRestarts > MaxLiveRestarts) {
				UseScreenshots("the LIVE stream kept closing");
				return;
			}
			StatusChanged?.Invoke("Frame stream closed; restarting…");
			await StartVideoAsync(ct).ConfigureAwait(false);
		}

		private async Task MaybeRetuneAsync(CancellationToken ct)
		{
			DateTime now = DateTime.UtcNow;
			long delivered = _reader?.FramesRead ?? 0;
			if(_mode != SpectatorVideoMode.Live || _paused || _fps < 1) {
				_retuneVotes = 0;
				_windowFrames = delivered;
				_windowStart = now;
				return;
			}
			if(!_frameGate && _fps > SpectatorPolicy.UnthrottledFps) {
				if(++_retuneVotes >= SpectatorPolicy.RetuneVotes) {
					_retuneVotes = 0;
					await StopVideoAsync(sendStop: true).ConfigureAwait(false);
					UseScreenshots($"this Mesen build's LIVE would slow an unthrottled run ({_fps:0} fps)");
				}
				return;
			}
			double seconds = (now - _windowStart).TotalSeconds;
			if(seconds < 1.5) {
				return;
			}
			double rate = (delivered - _windowFrames) / seconds;
			_windowFrames = delivered;
			_windowStart = now;
			_deliveredFps = rate;
			uint desired = SpectatorPolicy.RetuneEvery(_every, rate);
			if(!SpectatorPolicy.ShouldRetune(_every, desired)) {
				_retuneVotes = 0;
				return;
			}
			if(++_retuneVotes < 2) {
				return;
			}
			_retuneVotes = 0;
			_every = desired;
			await StopVideoAsync(sendStop: true).ConfigureAwait(false);
			await StartVideoAsync(ct).ConfigureAwait(false);
		}

		private void UseScreenshots(string why)
		{
			_mode = SpectatorVideoMode.Screenshot;
			_videoNote = why;
			StatusChanged?.Invoke("Watching via screenshots (8 fps): " + why + ".");
		}

		private async Task PollScreenshotAsync(CancellationToken ct)
		{
			JsonObject resp = await _conn.SendAsync("SCREENSHOT", null, ct).ConfigureAwait(false);
			if(resp["success"]?.GetValue<bool>() == true && resp["data"] is JsonValue v && v.TryGetValue(out string? b64) && !string.IsNullOrEmpty(b64)) {
				try {
					byte[] png = Convert.FromBase64String(b64);
					_haveFrame = true;
					PngFrame?.Invoke(png);
				} catch(FormatException) {
				}
			}
		}

		private async Task PollStateAsync(CancellationToken ct)
		{
			JsonObject state = await _conn.SendAsync("STATE", null, ct).ConfigureAwait(false);
			if(state["data"] is not JsonObject data) {
				return;
			}
			long frame = (long)Num(data["frame"]);
			_paused = data["paused"]?.GetValue<bool>() == true;
			DateTime now = DateTime.UtcNow;
			if(_lastFrame >= 0 && frame >= _lastFrame) {
				double seconds = (now - _lastFrameAt).TotalSeconds;
				if(seconds > 0.05) {
					double sample = (frame - _lastFrame) / seconds;
					_fps = _fps <= 0 ? sample : _fps * 0.5 + sample * 0.5;
				}
			} else {
				_fps = 0;
			}
			_lastFrame = frame;
			_lastFrameAt = now;
			Debugging = data["debugging"]?.GetValue<bool>() == true;
		}

		private bool Debugging { get; set; }

		private async Task PollOverlayAsync(CancellationToken ct)
		{
			await PollStateAsync(ct).ConfigureAwait(false);

			string location = "", health = "", items = "", link = "";
			List<string> actions = new();
			if(_modernBuild) {
				JsonObject game = await _conn.SendAsync("GAMESTATE", null, ct).ConfigureAwait(false);
				if(game["data"] is JsonObject g) {
					(location, health, items, link) = DescribeGame(g);
				}

				JsonObject hist = await _conn.SendAsync("COMMAND_HISTORY", Args("since", _lastSeq.ToString(CultureInfo.InvariantCulture), "count", "200"), ct).ConfigureAwait(false);
				if(hist["data"] is JsonObject h) {
					ulong latest = (ulong)Num(h["latestSeq"]);
					ulong oldest = (ulong)Num(h["oldestSeq"]);
					if(latest < _lastSeq) {
						actions.Add("— emulator restarted —");
						_lastSeq = 0;
					} else if(oldest > _lastSeq + 1 && _lastSeq > 0) {
						actions.Add($"— {oldest - _lastSeq - 1} commands not shown —");
					}
					if(h["entries"] is JsonArray entries) {
						foreach(JsonNode? node in entries) {
							if(node is not JsonObject entry) continue;
							_lastSeq = Math.Max(_lastSeq, (ulong)Num(entry["seq"]));
							if(SpectatorPolicy.IsObserverEntry(entry)) continue;
							string line = SpectatorPolicy.Summarize(entry);
							string cmd = AgentSessionDiscovery.Str(entry, "command");
							if(cmd == "INPUT") {
								_lastInput = line[5..].Trim();
							}
							actions.Add($"{(long)Num(entry["frame"]),8}  {line}");
						}
					}
				}
			}

			string video = _mode switch {
				SpectatorVideoMode.Live => $"LIVE · every {_every} · {_deliveredFps:0} fps shown" + (_frameGate ? "" : " · legacy LIVE"),
				SpectatorVideoMode.Screenshot => "Screenshots · 8 fps" + (_videoNote.Length > 0 ? " · " + _videoNote : ""),
				_ => "—"
			};

			OverlayUpdated?.Invoke(new SpectatorOverlay() {
				RomName = _romName,
				Frame = _lastFrame,
				MeasuredFps = _fps,
				Paused = _paused,
				Debugging = Debugging,
				Step = _step,
				Location = location,
				Health = health,
				Items = items,
				LinkPosition = link,
				LastInput = _lastInput,
				Video = video,
				NewActions = actions
			});
		}

		/// <summary>Turns a GAMESTATE payload into overlay lines.</summary>
		public static (string location, string health, string items, string link) DescribeGame(JsonObject g)
		{
			string location = "", health = "", items = "", link = "";
			if(g["game"] is JsonObject game) {
				bool indoors = game["indoors"] is JsonValue iv && (iv.TryGetValue(out bool b) ? b : Num(iv) != 0);
				location = indoors
					? $"Room 0x{(long)Num(game["room_id"]):X3}" + (game["dungeon_id"] != null ? $" · dungeon 0x{(long)Num(game["dungeon_id"]):X2}" : "")
					: $"Overworld area 0x{(long)Num(game["overworld_area"]):X2}";
				location += $" · mode 0x{(long)Num(game["mode"]):X2}/{(long)Num(game["submode"]):X2}";
			}
			if(g["health"] is JsonObject hp) {
				double hearts = Num(hp["hearts"]);
				double maxHearts = Num(hp["max_hearts"]);
				health = maxHearts > 0 ? $"{hearts:0.##} / {maxHearts:0.##} hearts" : $"{(long)Num(hp["current"])} / {(long)Num(hp["max"])}";
			}
			if(g["items"] is JsonObject it) {
				items = $"Rupees {(long)Num(it["rupees"])} · Bombs {(long)Num(it["bombs"])} · Arrows {(long)Num(it["arrows"])} · Magic {(long)Num(it["magic"])}";
			}
			if(g["link"] is JsonObject l) {
				link = $"Link {(long)Num(l["x"])},{(long)Num(l["y"])} layer {(long)Num(l["layer"])}";
			}
			return (location, health, items, link);
		}

		private async Task StopVideoAsync(bool sendStop)
		{
			LiveFifoReader? reader = _reader;
			string? fifo = _fifoPath;
			_reader = null;
			_fifoPath = null;
			if(_mode == SpectatorVideoMode.Live) {
				_mode = SpectatorVideoMode.None;
			}
			if(sendStop && fifo != null) {
				try {
					// Stop only the stream this spectator started.
					using CancellationTokenSource timeout = new CancellationTokenSource(1500);
					JsonObject status = await _conn.SendAsync("LIVE", Args("action", "status"), timeout.Token).ConfigureAwait(false);
					if(status["data"] is JsonObject live && live["active"]?.GetValue<bool>() == true && AgentSessionDiscovery.Str(live, "video_path") == fifo) {
						await _conn.SendAsync("LIVE", Args("action", "stop"), timeout.Token).ConfigureAwait(false);
					}
				} catch {
				}
			}
			reader?.Dispose();
			if(fifo != null) {
				TryDelete(fifo);
			}
		}

		public async ValueTask DisposeAsync()
		{
			_cts.Cancel();
			if(_loop != null) {
				try {
					await _loop.ConfigureAwait(false);
				} catch {
				}
			}
			await StopVideoAsync(sendStop: true).ConfigureAwait(false);
			_conn.Dispose();
			_cts.Dispose();
		}

		private static Dictionary<string, string> Args(params string[] kv)
		{
			Dictionary<string, string> args = new();
			for(int i = 0; i + 1 < kv.Length; i += 2) {
				args[kv[i]] = kv[i + 1];
			}
			return args;
		}

		private static string Error(JsonObject resp) => resp["error"]?.ToString() ?? "unknown error";

		internal static double Num(JsonNode? node)
		{
			if(node is not JsonValue v) return 0;
			if(v.TryGetValue(out double d)) return d;
			if(v.TryGetValue(out long l)) return l;
			if(v.TryGetValue(out bool b)) return b ? 1 : 0;
			if(v.TryGetValue(out string? s) && s != null) {
				s = s.Trim();
				if(s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && long.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex)) return hex;
				if(double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)) return parsed;
			}
			return 0;
		}

		private static void TryDelete(string path)
		{
			try {
				File.Delete(path);
			} catch {
			}
		}
	}
}
