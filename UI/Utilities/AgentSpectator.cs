using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Mesen.Utilities
{
	/// <summary>
	/// One agent-owned Mesen process that can be watched. Built from native_session records
	/// (owner, purpose, progress step) and from the status file Mesen writes beside its socket.
	/// </summary>
	public sealed class AgentSessionInfo
	{
		public string SocketPath { get; init; } = "";
		public int Pid { get; init; }
		public string Label { get; init; } = "";
		public string Owner { get; init; } = "";
		public string Purpose { get; init; } = "";
		public string Lane { get; init; } = "";
		public string Step { get; init; } = "";
		public string RecordId { get; init; } = "";
		public string RomPath { get; init; } = "";
		public string Source { get; init; } = "";

		public string DisplayName
		{
			get
			{
				string who = !string.IsNullOrEmpty(Owner) ? Owner : Label;
				string what = !string.IsNullOrEmpty(Purpose) ? " · " + Purpose : "";
				return $"{who}{what}  (pid {Pid})";
			}
		}

		/// <summary>Second line in the session list: current step (when known) and the socket.</summary>
		public string Detail => string.IsNullOrEmpty(Step) ? SocketPath : $"{Step}  ·  {SocketPath}";

		public override string ToString() => DisplayName;
	}

	/// <summary>
	/// Finds live agent Mesen sessions. Only reads files; never connects to a socket.
	/// </summary>
	public static class AgentSessionDiscovery
	{
		private const long MaxJsonBytes = 1024 * 1024;

		public static string DefaultRecordsDir()
		{
			string? env = Environment.GetEnvironmentVariable("OOS_NATIVE_SESSIONS_DIR");
			if(!string.IsNullOrWhiteSpace(env)) {
				return ExpandHome(env);
			}
			return Path.Combine(Home(), ".context/projects/oracle-of-secrets/scratchpad/native_sessions");
		}

		public static string DefaultProbeSessionsFile()
		{
			return Path.Combine(Home(), ".context/projects/oracle-of-secrets/scratchpad/probe_runs/sessions.json");
		}

		/// <summary>Sessions whose socket exists and whose process is alive, newest records first.</summary>
		public static List<AgentSessionInfo> Discover(string recordsDir, string statusDir, string? probeSessionsFile, string? ownSocket, Func<int, bool>? isAlive = null)
		{
			isAlive ??= SpectatorNative.IsProcessAlive;
			Dictionary<string, string> probeLabels = ReadProbeLabels(probeSessionsFile);
			List<AgentSessionInfo> result = new();
			HashSet<string> seen = new(StringComparer.Ordinal);

			bool Accept(string socket, int pid)
			{
				if(string.IsNullOrEmpty(socket) || pid <= 0 || !seen.Add(socket)) {
					return false;
				}
				if(ownSocket != null && socket == ownSocket) {
					return false;
				}
				// scawful's own play session is never an agent run (same rule as the Probes recorder).
				if(socket.Contains("oos-rc-play", StringComparison.Ordinal)) {
					return false;
				}
				return File.Exists(socket) && isAlive(pid);
			}

			if(Directory.Exists(recordsDir)) {
				IEnumerable<FileInfo> records = new DirectoryInfo(recordsDir).EnumerateFiles("*.json")
					.Where(f => f.Length < MaxJsonBytes)
					.OrderByDescending(f => f.LastWriteTimeUtc);
				foreach(FileInfo file in records) {
					JsonNode? record = TryParse(file.FullName);
					if(record is not JsonObject rec || Str(rec, "state") != "running" || rec["mesens"] is not JsonArray mesens) {
						continue;
					}
					string step = rec["progress"] is JsonObject progress ? Str(progress, "step") : "";
					string rom = rec["roms"] is JsonArray roms && roms.Count > 0 && roms[^1] is JsonObject r ? Str(r, "path") : "";
					foreach(JsonNode? m in mesens) {
						if(m is not JsonObject mesen) {
							continue;
						}
						string socket = Str(mesen, "socket");
						int pid = Int(mesen, "pid");
						if(!Accept(socket, pid)) {
							continue;
						}
						result.Add(new AgentSessionInfo() {
							SocketPath = socket,
							Pid = pid,
							Label = probeLabels.GetValueOrDefault(socket, Str(mesen, "name")),
							Owner = Str(rec, "owner"),
							Purpose = Str(rec, "purpose"),
							Lane = Str(rec, "lane"),
							Step = step,
							RecordId = Str(rec, "id"),
							RomPath = rom,
							Source = "native_session",
						});
					}
				}
			}

			if(Directory.Exists(statusDir)) {
				IEnumerable<FileInfo> statuses = new DirectoryInfo(statusDir).EnumerateFiles("*.status")
					.Where(f => f.Length < MaxJsonBytes)
					.OrderByDescending(f => f.LastWriteTimeUtc);
				foreach(FileInfo file in statuses) {
					if(TryParse(file.FullName) is not JsonObject status) {
						continue;
					}
					string socket = Str(status, "socketPath");
					int pid = Int(status, "pid");
					if(!Accept(socket, pid)) {
						continue;
					}
					string name = Path.GetFileNameWithoutExtension(socket);
					result.Add(new AgentSessionInfo() {
						SocketPath = socket,
						Pid = pid,
						Label = probeLabels.GetValueOrDefault(socket, name),
						Source = "status file",
					});
				}
			}
			return result;
		}

		/// <summary>The session's current progress step from its native_session record, or "".</summary>
		public static string ReadStep(string recordsDir, string recordId)
		{
			if(string.IsNullOrEmpty(recordId) || recordId.Contains('/') || recordId.Contains('\\') || recordId.Contains("..")) {
				return "";
			}
			string path = Path.Combine(recordsDir, recordId + ".json");
			return TryParse(path) is JsonObject rec && rec["progress"] is JsonObject progress ? Str(progress, "step") : "";
		}

		private static Dictionary<string, string> ReadProbeLabels(string? path)
		{
			Dictionary<string, string> labels = new(StringComparer.Ordinal);
			if(path != null && TryParse(path) is JsonObject root && root["sessions"] is JsonArray sessions) {
				foreach(JsonNode? s in sessions) {
					if(s is JsonObject spec && Str(spec, "socket") is string sock && sock.Length > 0 && Str(spec, "label") is string label && label.Length > 0) {
						labels[sock] = label;
					}
				}
			}
			return labels;
		}

		private static JsonNode? TryParse(string path)
		{
			try {
				FileInfo info = new FileInfo(path);
				if(!info.Exists || info.Length >= MaxJsonBytes) {
					return null;
				}
				return JsonNode.Parse(File.ReadAllText(path));
			} catch {
				return null;
			}
		}

		internal static string Str(JsonObject obj, string key)
		{
			try {
				return obj[key] is JsonValue v && v.TryGetValue(out string? s) ? s ?? "" : "";
			} catch {
				return "";
			}
		}

		internal static int Int(JsonObject obj, string key)
		{
			try {
				if(obj[key] is JsonValue v) {
					if(v.TryGetValue(out int i)) return i;
					if(v.TryGetValue(out long l) && l is > 0 and < int.MaxValue) return (int)l;
				}
			} catch { }
			return 0;
		}

		private static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		private static string ExpandHome(string path) => path.StartsWith("~/") ? Path.Combine(Home(), path[2..]) : path;
	}

	/// <summary>
	/// Rules that keep the spectator an observer: which commands it may send, which LIVE stream it owns,
	/// and how often to sample frames so an unthrottled agent run stays within budget.
	/// </summary>
	public static class SpectatorPolicy
	{
		/// <summary>Every observer request carries this param, so the agent's command log can drop it.</summary>
		public const string ObserverKey = "observer";
		public const string ObserverValue = "spectator";

		/// <summary>Above this agent frame rate a run counts as unthrottled.</summary>
		public const double UnthrottledFps = 150.0;

		/// <summary>Consecutive 2 Hz overlay polls that must agree before the stream is retuned.</summary>
		public const int RetuneVotes = 3;

		/// <summary>Frames per second the live view aims for.</summary>
		public const double TargetFps = 30.0;

		/// <summary>
		/// Commands the spectator may send. LIVE is limited to status, start, and stop of the
		/// spectator's own stream. GAMESTATE only on builds where it reads WRAM without the debugger.
		/// </summary>
		public static readonly IReadOnlySet<string> AllowedCommands = new HashSet<string>(StringComparer.Ordinal) {
			"STATE", "ROMINFO", "GAMESTATE", "COMMAND_HISTORY", "SCREENSHOT", "LIVE"
		};

		public const string FifoPrefix = "mesen2-spectate-";

		public static string FifoPath(string dir, int uiPid, int serial) => Path.Combine(dir, $"{FifoPrefix}{uiPid}-{serial}.fifo");

		/// <summary>The pid of the spectator that owns a LIVE stream writing to this path, or 0 when another tool owns it.</summary>
		public static int OwnerPid(string? videoPath)
		{
			if(string.IsNullOrEmpty(videoPath)) {
				return 0;
			}
			string name = Path.GetFileName(videoPath);
			if(!name.StartsWith(FifoPrefix, StringComparison.Ordinal) || !name.EndsWith(".fifo", StringComparison.Ordinal)) {
				return 0;
			}
			string middle = name[FifoPrefix.Length..^5];
			int dash = middle.IndexOf('-');
			return dash > 0 && int.TryParse(middle[..dash], out int pid) ? pid : 0;
		}

		/// <summary>True when a LIVE stream was left behind by a spectator process that has exited.</summary>
		public static bool IsAbandonedSpectatorStream(string? videoPath, int ownPid, Func<int, bool> isAlive)
		{
			int owner = OwnerPid(videoPath);
			return owner > 0 && owner != ownPid && !isAlive(owner);
		}

		/// <summary>Frame interval for LIVE: send every Nth emulated frame so about TargetFps reach the viewer.</summary>
		public static uint ComputeEvery(double measuredFps, double targetFps = TargetFps)
		{
			if(double.IsNaN(measuredFps) || measuredFps <= targetFps) {
				return 1;
			}
			return (uint)Math.Clamp(Math.Round(measuredFps / targetFps, MidpointRounding.AwayFromZero), 1, 240);
		}

		/// <summary>
		/// Corrects the interval from the frames actually delivered. At max speed the core passes only some
		/// emulated frames to the renderer, so the emulated frame rate alone overestimates the interval.
		/// </summary>
		public static uint RetuneEvery(uint current, double deliveredFps, double targetFps = TargetFps)
		{
			if(deliveredFps <= 0.01) {
				return Math.Max(1u, current / 4);
			}
			return (uint)Math.Clamp(Math.Round(current * deliveredFps / targetFps, MidpointRounding.AwayFromZero), 1, 240);
		}

		/// <summary>Restart the stream only when the interval is off by 2x or more, to avoid churn.</summary>
		public static bool ShouldRetune(uint current, uint desired)
		{
			return desired >= current * 2 || desired * 2 <= current;
		}

		/// <summary>Drop the spectator's own requests from the agent's command history.</summary>
		public static bool IsObserverEntry(JsonObject entry)
		{
			return entry["params"] is JsonObject p && p[ObserverKey] is JsonValue v && v.TryGetValue(out string? s) && s == ObserverValue;
		}

		/// <summary>One line for the actions log, e.g. "INPUT buttons=A,UP frames=8".</summary>
		public static string Summarize(JsonObject entry)
		{
			string command = AgentSessionDiscovery.Str(entry, "command");
			StringBuilder sb = new StringBuilder(command);
			if(entry["params"] is JsonObject p) {
				foreach(KeyValuePair<string, JsonNode?> kv in p) {
					if(kv.Key == "type") continue;
					string value = kv.Value is JsonValue jv && jv.TryGetValue(out string? s) ? s ?? "" : kv.Value?.ToJsonString() ?? "";
					if(value.Length > 40) value = value[..40] + "…";
					sb.Append(' ').Append(kv.Key).Append('=').Append(value);
				}
			}
			if(entry["success"] is JsonValue ok && ok.TryGetValue(out bool success) && !success) {
				sb.Append("  [failed]");
			}
			return sb.ToString();
		}
	}

	/// <summary>
	/// A persistent, read-only connection to an agent's Mesen socket. Refuses any command
	/// outside <see cref="SpectatorPolicy.AllowedCommands"/> and tags every request as an observer.
	/// </summary>
	public sealed class SpectatorConnection : IDisposable
	{
		private readonly string _socketPath;
		private readonly int _timeoutMs;
		private Socket? _socket;
		private NetworkStream? _stream;
		private StreamReader? _reader;

		public SpectatorConnection(string socketPath, int timeoutMs = 2000)
		{
			_socketPath = socketPath;
			_timeoutMs = timeoutMs;
		}

		public bool IsConnected => _socket?.Connected == true;

		/// <summary>Sends one command and returns the response object; throws IOException when the socket is gone.</summary>
		public async Task<JsonObject> SendAsync(string type, IReadOnlyDictionary<string, string>? args, CancellationToken ct)
		{
			if(!SpectatorPolicy.AllowedCommands.Contains(type)) {
				throw new InvalidOperationException($"Spectator refuses to send {type}");
			}
			if(type == "LIVE" && args != null && args.TryGetValue("action", out string? action) && action != "status" && action != "start" && action != "stop") {
				throw new InvalidOperationException($"Spectator refuses LIVE {action}");
			}

			JsonObject request = new() { ["type"] = type };
			if(args != null) {
				foreach(KeyValuePair<string, string> pair in args) {
					request[pair.Key] = pair.Value;
				}
			}
			request[SpectatorPolicy.ObserverKey] = SpectatorPolicy.ObserverValue;

			try {
				await EnsureConnectedAsync(ct).ConfigureAwait(false);
				byte[] payload = Encoding.UTF8.GetBytes(request.ToJsonString() + "\n");
				using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
				timeout.CancelAfter(_timeoutMs);
				await _stream!.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
				string? line = await _reader!.ReadLineAsync(timeout.Token).ConfigureAwait(false);
				if(line == null) {
					throw new IOException("Socket closed");
				}
				return JsonNode.Parse(line) as JsonObject ?? throw new IOException("Malformed response");
			} catch(Exception ex) when(ex is not InvalidOperationException) {
				// A half-read reply would desync the next request, so always start a fresh connection.
				Close();
				if(ct.IsCancellationRequested) {
					throw;
				}
				throw ex is IOException ? ex : new IOException(ex.Message, ex);
			}
		}

		private async Task EnsureConnectedAsync(CancellationToken ct)
		{
			if(_socket?.Connected == true && _stream != null) {
				return;
			}
			Close();
			Socket socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
			try {
				using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
				timeout.CancelAfter(_timeoutMs);
				await socket.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath), timeout.Token).ConfigureAwait(false);
			} catch {
				socket.Dispose();
				throw;
			}
			_socket = socket;
			_stream = new NetworkStream(socket, ownsSocket: false);
			_reader = new StreamReader(_stream, Encoding.UTF8, false, 1 << 16, leaveOpen: true);
		}

		public void Close()
		{
			_reader?.Dispose();
			_stream?.Dispose();
			_socket?.Dispose();
			_reader = null;
			_stream = null;
			_socket = null;
		}

		public void Dispose() => Close();
	}

	/// <summary>
	/// Reads fixed-size BGRA frames from a FIFO that the agent's LIVE stream writes. The reader keeps
	/// only the newest frame; when it falls behind, Mesen drops frames on its side instead of queueing.
	/// </summary>
	public sealed class LiveFifoReader : IDisposable
	{
		private Thread? _thread;
		private volatile bool _stop;
		private int _fd;

		public long FramesRead { get; private set; }
		/// <summary>Set when the writer closed the pipe after sending data (stream stopped or process exited).</summary>
		public bool WriterClosed { get; private set; }

		private LiveFifoReader(int fd)
		{
			_fd = fd;
		}

		/// <summary>Creates the FIFO, readable and writable by this user only.</summary>
		public static void CreateFifo(string path)
		{
			if(File.Exists(path)) {
				File.Delete(path);
			}
			if(SpectatorNative.mkfifo(path, Convert.ToUInt32("600", 8)) != 0) {
				throw new IOException($"mkfifo {path} failed (errno {Marshal.GetLastPInvokeError()})");
			}
		}

		/// <summary>Opens a FIFO for reading without blocking; do this before LIVE start so the writer connects at once.</summary>
		public static LiveFifoReader Open(string path)
		{
			int fd = SpectatorNative.open(path, SpectatorNative.O_RDONLY | SpectatorNative.O_NONBLOCK);
			if(fd < 0) {
				throw new IOException($"open {path} failed (errno {Marshal.GetLastPInvokeError()})");
			}
			return new LiveFifoReader(fd);
		}

		/// <summary>Starts reading frames of frameBytes each; onFrame runs on the reader thread with a fresh array.</summary>
		public void Start(int frameBytes, Action<byte[]> onFrame)
		{
			if(_thread != null || frameBytes <= 0) {
				throw new InvalidOperationException("Reader already started or frame size unknown");
			}
			_thread = new Thread(() => Run(frameBytes, onFrame)) { IsBackground = true, Name = "Spectator LIVE reader" };
			_thread.Start();
		}

		/// <summary>True while the reader thread runs.</summary>
		public bool IsRunning => _thread?.IsAlive == true;


		private unsafe void Run(int frameBytes, Action<byte[]> onFrame)
		{
			byte[] frame = new byte[frameBytes];
			int filled = 0;
			bool gotData = false;
			SpectatorNative.PollFd pfd = new SpectatorNative.PollFd() { fd = _fd, events = SpectatorNative.POLLIN };
			while(!_stop) {
				pfd.revents = 0;
				// macOS poll() does not always report EOF on a FIFO, so a timeout still tries a
				// non-blocking read: it returns 0 once the writer has closed, or EAGAIN while it is open.
				SpectatorNative.poll(ref pfd, 1, 200);
				if(_stop) {
					break;
				}
				long n;
				fixed(byte* p = &frame[filled]) {
					n = SpectatorNative.read(_fd, p, (nint)(frameBytes - filled));
				}
				if(n > 0) {
					gotData = true;
					filled += (int)n;
					if(filled == frameBytes) {
						FramesRead++;
						onFrame(frame);
						frame = new byte[frameBytes];
						filled = 0;
					}
				} else if(n == 0) {
					if(gotData) {
						WriterClosed = true;
						return;
					}
					// No writer yet (or between reconnects): avoid spinning on HUP.
					Thread.Sleep(50);
				} else {
					int errno = Marshal.GetLastPInvokeError();
					if(errno != SpectatorNative.EAGAIN && errno != SpectatorNative.EINTR) {
						WriterClosed = true;
						return;
					}
				}
			}
		}

		public void Dispose()
		{
			_stop = true;
			if(_thread != null && _thread.IsAlive && Thread.CurrentThread != _thread) {
				_thread.Join(1000);
			}
			if(_fd >= 0) {
				SpectatorNative.close(_fd);
				_fd = -1;
			}
		}
	}

	internal static unsafe class SpectatorNative
	{
		public static readonly int O_RDONLY = 0;
		public static readonly int O_NONBLOCK = OperatingSystem.IsMacOS() ? 0x0004 : 0x0800;
		public static readonly int EAGAIN = OperatingSystem.IsMacOS() ? 35 : 11;
		public const int EINTR = 4;
		public const int EPERM = 1;
		public const short POLLIN = 0x0001;

		[StructLayout(LayoutKind.Sequential)]
		public struct PollFd
		{
			public int fd;
			public short events;
			public short revents;
		}

		[DllImport("libc", SetLastError = true)] public static extern int mkfifo(string path, uint mode);
		[DllImport("libc", SetLastError = true)] public static extern int open(string path, int flags);
		[DllImport("libc", SetLastError = true)] public static extern nint read(int fd, byte* buffer, nint count);
		[DllImport("libc", SetLastError = true)] public static extern int close(int fd);
		[DllImport("libc", SetLastError = true)] public static extern int poll(ref PollFd fds, uint nfds, int timeout);
		[DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int sig);

		public static bool IsProcessAlive(int pid)
		{
			if(pid <= 0 || OperatingSystem.IsWindows()) {
				return false;
			}
			return kill(pid, 0) == 0 || Marshal.GetLastPInvokeError() == EPERM;
		}
	}
}
