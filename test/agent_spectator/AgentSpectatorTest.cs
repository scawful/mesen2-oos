using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Mesen.Utilities;

// Checks the agent spectator's observer contract without a real Mesen:
//   dotnet run --project test/agent_spectator
// Against a real agent socket (prints frame rate and video mode for N seconds):
//   dotnet run --project test/agent_spectator -- --live /tmp/agent.sock [seconds]
internal static class AgentSpectatorTest
{
	private static int checks;

	private static void Check(bool ok, string message)
	{
		if(!ok) throw new Exception("FAILED: " + message);
		checks++;
	}

	public static int Main(string[] args)
	{
		if(args.Length >= 2 && args[0] == "--live") {
			return LiveProbe(args[1], args.Length > 2 ? int.Parse(args[2]) : 10).GetAwaiter().GetResult();
		}
		Discovery();
		Policy();
		RefusesControlCommands().GetAwaiter().GetResult();
		FifoRoundTrip();
		DescribeGame();
		WatchesWithLive().GetAwaiter().GetResult();
		FallsBackWhenAnotherToolStreams().GetAwaiter().GetResult();
		ClearsAbandonedSpectatorStream().GetAwaiter().GetResult();
		EndsWhenSocketDisappears().GetAwaiter().GetResult();
		UnthrottledRun(frameGate: true).GetAwaiter().GetResult();
		UnthrottledRun(frameGate: false).GetAwaiter().GetResult();
		Console.WriteLine($"agent spectator: {checks} checks passed");
		return 0;
	}

	private static string TempDir()
	{
		string dir = Path.Combine("/tmp", "ast-" + Guid.NewGuid().ToString("N")[..8]);
		Directory.CreateDirectory(dir);
		return dir;
	}

	private static void Discovery()
	{
		string root = TempDir();
		string records = Path.Combine(root, "records");
		string status = Path.Combine(root, "status");
		Directory.CreateDirectory(records);
		Directory.CreateDirectory(status);
		string live = Path.Combine(root, "agent.sock");
		string dead = Path.Combine(root, "dead.sock");
		string own = Path.Combine(root, "own.sock");
		string extra = Path.Combine(root, "extra.sock");
		string rc = Path.Combine(root, "mesen2-oos-rc-play.sock");
		foreach(string s in new[] { live, dead, own, extra, rc }) File.WriteAllText(s, "");

		File.WriteAllText(Path.Combine(records, "codex_d6_1.json"), new JsonObject {
			["id"] = "codex_d6_1", ["owner"] = "codex", ["purpose"] = "d6 probe", ["lane"] = "mesen", ["state"] = "running",
			["progress"] = new JsonObject { ["step"] = "enter room 77" },
			["roms"] = new JsonArray(new JsonObject { ["path"] = "/roms/oos.sfc" }),
			["mesens"] = new JsonArray(
				new JsonObject { ["pid"] = 100, ["socket"] = live, ["name"] = "agent" },
				new JsonObject { ["pid"] = 101, ["socket"] = dead, ["name"] = "dead" })
		}.ToJsonString());
		File.WriteAllText(Path.Combine(records, "old_1.json"), new JsonObject {
			["id"] = "old_1", ["owner"] = "old", ["state"] = "finished",
			["mesens"] = new JsonArray(new JsonObject { ["pid"] = 102, ["socket"] = extra })
		}.ToJsonString());
		File.WriteAllText(Path.Combine(records, "broken.json"), "{not json");
		File.WriteAllText(Path.Combine(status, "agent.status"), new JsonObject { ["pid"] = 100, ["socketPath"] = live }.ToJsonString());
		File.WriteAllText(Path.Combine(status, "own.status"), new JsonObject { ["pid"] = 103, ["socketPath"] = own }.ToJsonString());
		File.WriteAllText(Path.Combine(status, "extra.status"), new JsonObject { ["pid"] = 102, ["socketPath"] = extra }.ToJsonString());
		File.WriteAllText(Path.Combine(status, "rc.status"), new JsonObject { ["pid"] = 104, ["socketPath"] = rc }.ToJsonString());
		string probe = Path.Combine(root, "sessions.json");
		File.WriteAllText(probe, new JsonObject { ["sessions"] = new JsonArray(new JsonObject { ["socket"] = extra, ["label"] = "Probe label" }) }.ToJsonString());

		List<AgentSessionInfo> found = AgentSessionDiscovery.Discover(records, status, probe, own, pid => pid != 101);
		Check(found.Count == 2, $"two live sessions, got {found.Count}: {string.Join(", ", found.Select(f => f.SocketPath))}");
		AgentSessionInfo agent = found.Single(f => f.SocketPath == live);
		Check(agent.Owner == "codex" && agent.Purpose == "d6 probe" && agent.Step == "enter room 77" && agent.RomPath == "/roms/oos.sfc", "record fields");
		Check(agent.Source == "native_session" && agent.RecordId == "codex_d6_1", "record source wins over its status file");
		AgentSessionInfo other = found.Single(f => f.SocketPath == extra);
		Check(other.Label == "Probe label" && other.Pid == 102, "status-file session gets its Probes label");
		Check(!found.Any(f => f.SocketPath == own || f.SocketPath == rc || f.SocketPath == dead), "own, rc-play and dead sessions skipped");

		File.Delete(live);
		Check(AgentSessionDiscovery.Discover(records, status, probe, own, _ => true).All(f => f.SocketPath != live), "missing socket file drops the session");

		Check(AgentSessionDiscovery.ReadStep(records, "codex_d6_1") == "enter room 77", "step re-read");
		Check(AgentSessionDiscovery.ReadStep(records, "../records/codex_d6_1") == "", "step path traversal refused");
		Check(AgentSessionDiscovery.Discover(Path.Combine(root, "nope"), Path.Combine(root, "nope"), null, null).Count == 0, "missing dirs");
		Directory.Delete(root, true);
	}

	private static void Policy()
	{
		Check(SpectatorPolicy.OwnerPid("/tmp/mesen2-spectate-4242-7.fifo") == 4242, "owner pid parsed");
		Check(SpectatorPolicy.OwnerPid("/tmp/studio/video.fifo") == 0, "other tools have no spectator owner");
		Check(SpectatorPolicy.OwnerPid("/tmp/mesen2-spectate-x-1.fifo") == 0, "malformed owner");
		Check(SpectatorPolicy.IsAbandonedSpectatorStream("/tmp/mesen2-spectate-4242-7.fifo", 1, _ => false), "dead spectator stream is abandoned");
		Check(!SpectatorPolicy.IsAbandonedSpectatorStream("/tmp/mesen2-spectate-4242-7.fifo", 1, _ => true), "live spectator stream is kept");
		Check(!SpectatorPolicy.IsAbandonedSpectatorStream("/tmp/studio/video.fifo", 1, _ => false), "studio stream never cleared");

		Check(SpectatorPolicy.ComputeEvery(0) == 1 && SpectatorPolicy.ComputeEvery(double.NaN) == 1, "unknown fps sends every frame");
		Check(SpectatorPolicy.ComputeEvery(60.1) == 2 && SpectatorPolicy.ComputeEvery(50) == 2 && SpectatorPolicy.ComputeEvery(100) == 3, "normal speed ~30 fps");
		Check(SpectatorPolicy.ComputeEvery(1200) == 40, "unthrottled run is sampled");
		Check(SpectatorPolicy.ComputeEvery(1e9) == 240, "interval capped");
		Check(SpectatorPolicy.RetuneEvery(38, 1.6) == 2, "too few frames delivered lowers the interval");
		Check(SpectatorPolicy.RetuneEvery(2, 30) == 2 && SpectatorPolicy.RetuneEvery(2, 120) == 8, "on-target kept, too many raised");
		Check(SpectatorPolicy.RetuneEvery(40, 0) == 10, "nothing delivered steps down");
		Check(!SpectatorPolicy.ShouldRetune(2, 3) && SpectatorPolicy.ShouldRetune(2, 4) && SpectatorPolicy.ShouldRetune(40, 2), "retune hysteresis");

		JsonObject observer = JsonNode.Parse("{\"command\":\"STATE\",\"params\":{\"observer\":\"spectator\"}}")!.AsObject();
		JsonObject agent = JsonNode.Parse("{\"command\":\"INPUT\",\"success\":false,\"params\":{\"type\":\"INPUT\",\"buttons\":\"A,UP\",\"frames\":\"8\"}}")!.AsObject();
		Check(SpectatorPolicy.IsObserverEntry(observer) && !SpectatorPolicy.IsObserverEntry(agent), "observer filter");
		Check(SpectatorPolicy.Summarize(agent) == "INPUT buttons=A,UP frames=8  [failed]", "summary: " + SpectatorPolicy.Summarize(agent));

		foreach(string cmd in new[] { "PAUSE", "RESUME", "INPUT", "WRITE", "LOADSTATE", "SAVESTATE", "RESET", "BREAKPOINT", "READ", "READBLOCK", "EXEC_LUA", "BATCH", "STOP_DEBUGGER" }) {
			Check(!SpectatorPolicy.AllowedCommands.Contains(cmd), cmd + " not allowed");
		}
	}

	private static async Task RefusesControlCommands()
	{
		using SpectatorConnection conn = new SpectatorConnection("/tmp/does-not-exist.sock");
		foreach(string cmd in new[] { "PAUSE", "INPUT", "LOADSTATE", "READBLOCK" }) {
			bool refused = false;
			try {
				await conn.SendAsync(cmd, null, CancellationToken.None);
			} catch(InvalidOperationException) {
				refused = true;
			} catch(IOException) {
			}
			Check(refused, cmd + " refused before connecting");
		}
		bool liveRefused = false;
		try {
			await conn.SendAsync("LIVE", new Dictionary<string, string> { ["action"] = "restart" }, CancellationToken.None);
		} catch(InvalidOperationException) {
			liveRefused = true;
		} catch(IOException) {
		}
		Check(liveRefused, "unknown LIVE action refused");
	}

	private static void FifoRoundTrip()
	{
		string dir = TempDir();
		string fifo = Path.Combine(dir, "v.fifo");
		LiveFifoReader.CreateFifo(fifo);
		using LiveFifoReader reader = LiveFifoReader.Open(fifo);
		List<byte[]> frames = new();
		reader.Start(16, f => { lock(frames) frames.Add(f); });
		using(FileStream w = new FileStream(fifo, FileMode.Open, FileAccess.Write)) {
			byte[] data = Enumerable.Range(0, 48).Select(i => (byte)i).ToArray();
			w.Write(data, 0, 5); w.Flush(); Thread.Sleep(20);
			w.Write(data, 5, 30); w.Flush(); Thread.Sleep(20);
			w.Write(data, 35, 13); w.Flush();
		}
		Stopwatch sw = Stopwatch.StartNew();
		while(!reader.WriterClosed && sw.ElapsedMilliseconds < 3000) Thread.Sleep(10);
		Check(frames.Count == 3, $"three frames reassembled from odd chunks, got {frames.Count}");
		Check(frames[2][0] == 32 && frames[2][15] == 47, "frame order and bytes");
		Check(reader.WriterClosed, "writer close detected");
		Directory.Delete(dir, true);
	}

	private static void DescribeGame()
	{
		JsonObject g = JsonNode.Parse(GameStateJson(indoors: true))!.AsObject();
		var (location, health, items, link) = AgentSpectatorSession.DescribeGame(g);
		Check(location == "Room 0x077 · dungeon 0x0C · mode 0x07/00", "indoor location: " + location);
		Check(health == "5.5 / 10 hearts", "health: " + health);
		Check(items.StartsWith("Rupees 120"), "items: " + items);
		Check(link == "Link 1200,800 layer 0", "link: " + link);
		var outdoor = AgentSpectatorSession.DescribeGame(JsonNode.Parse(GameStateJson(indoors: false))!.AsObject());
		Check(outdoor.location.StartsWith("Overworld area 0x33"), "overworld location: " + outdoor.location);
	}

	private static string GameStateJson(bool indoors) =>
		"{\"link\":{\"x\":1200,\"y\":800,\"layer\":0,\"direction\":2,\"state\":0,\"pose\":0}," +
		"\"health\":{\"current\":44,\"max\":80,\"hearts\":5.5,\"max_hearts\":10}," +
		"\"items\":{\"magic\":32,\"rupees\":120,\"bombs\":3,\"arrows\":10}," +
		"\"game\":{\"mode\":7,\"submode\":0,\"indoors\":" + (indoors ? "true" : "false") + ",\"room_id\":119,\"dungeon_id\":12,\"overworld_area\":51}}";

	/// <summary>A stand-in for an agent's Mesen socket that records every request.</summary>
	private sealed class FakeMesen : IDisposable
	{
		public readonly string SocketPath;
		public readonly ConcurrentQueue<JsonObject> Requests = new();
		public string? ActiveVideo;
		private readonly Socket _listener;
		private readonly CancellationTokenSource _cts = new();
		private readonly Stopwatch _clock = Stopwatch.StartNew();
		private CancellationTokenSource? _writer;

		private readonly int _fpsRate;
		private readonly bool _frameGate;

		public FakeMesen(string dir, string? existingStream = null, int fpsRate = 60, bool frameGate = true)
		{
			_fpsRate = fpsRate;
			_frameGate = frameGate;
			SocketPath = Path.Combine(dir, "agent.sock");
			ActiveVideo = existingStream;
			_listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
			_listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
			_listener.Listen(8);
			_ = Task.Run(AcceptLoop);
		}

		private async Task AcceptLoop()
		{
			while(!_cts.IsCancellationRequested) {
				Socket client;
				try {
					client = await _listener.AcceptAsync(_cts.Token);
				} catch {
					return;
				}
				_ = Task.Run(() => Serve(client));
			}
		}

		private async Task Serve(Socket client)
		{
			using Socket c = client;
			using NetworkStream stream = new NetworkStream(c);
			using StreamReader reader = new StreamReader(stream);
			while(!_cts.IsCancellationRequested) {
				string? line;
				try {
					line = await reader.ReadLineAsync(_cts.Token);
				} catch {
					return;
				}
				if(line == null) return;
				JsonObject req = JsonNode.Parse(line)!.AsObject();
				Requests.Enqueue(req);
				byte[] reply = Encoding.UTF8.GetBytes(Respond(req) + "\n");
				try {
					await stream.WriteAsync(reply, _cts.Token);
				} catch {
					return;
				}
			}
		}

		private string Respond(JsonObject req)
		{
			string type = (string)req["type"]!;
			long frame = _clock.ElapsedMilliseconds * _fpsRate / 1000;
			switch(type) {
				case "ROMINFO": return "{\"success\":true,\"data\":{\"filename\":\"oos168x.sfc\"}}";
				case "STATE": return $"{{\"success\":true,\"data\":{{\"running\":true,\"paused\":false,\"frame\":{frame},\"fps\":60.1,\"debugging\":false}}}}";
				case "GAMESTATE": return "{\"success\":true,\"data\":" + GameStateJson(true) + "}";
				case "SCREENSHOT": return "{\"success\":true,\"data\":\"" + Convert.ToBase64String(new byte[] { 1, 2, 3 }) + "\"}";
				case "COMMAND_HISTORY":
					return "{\"success\":true,\"data\":{\"latestSeq\":7,\"oldestSeq\":1,\"entries\":[" +
						"{\"command\":\"INPUT\",\"seq\":6,\"frame\":100,\"success\":true,\"params\":{\"buttons\":\"A\",\"frames\":\"4\"}}," +
						"{\"command\":\"STATE\",\"seq\":7,\"frame\":101,\"success\":true,\"params\":{\"observer\":\"spectator\"}}]}}";
				case "LIVE":
					string action = (string?)req["action"] ?? "status";
					if(action == "start") {
						if(ActiveVideo != null) return "{\"success\":false,\"error\":\"A live stream is already active\"}";
						ActiveVideo = (string)req["video"]!;
						StartWriter(ActiveVideo);
					} else if(action == "stop") {
						_writer?.Cancel();
						ActiveVideo = null;
					}
					return ActiveVideo == null
						? "{\"success\":true,\"data\":{\"active\":false}}"
						: $"{{\"success\":true,\"data\":{{\"active\":true,\"width\":4,\"height\":4,\"video_path\":\"{ActiveVideo}\"{(_frameGate ? ",\"frame_gate\":true" : "")}}}}}";
				default: return "{\"success\":false,\"error\":\"not expected\"}";
			}
		}

		private void StartWriter(string path)
		{
			CancellationTokenSource cts = new();
			_writer = cts;
			Task.Run(() => {
				try {
					using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Write);
					byte[] frame = new byte[64];
					while(!cts.IsCancellationRequested) {
						fs.Write(frame);
						fs.Flush();
						Thread.Sleep(20);
					}
				} catch {
				}
			});
		}

		public List<string> Types => Requests.Select(r => (string)r["type"]!).ToList();

		public void Dispose()
		{
			_writer?.Cancel();
			_cts.Cancel();
			_listener.Dispose();
		}
	}

	private static void CheckObserverContract(FakeMesen fake)
	{
		foreach(JsonObject req in fake.Requests) {
			string type = (string)req["type"]!;
			Check(SpectatorPolicy.AllowedCommands.Contains(type), "only allowed commands sent, saw " + type);
			Check((string?)req["observer"] == "spectator", type + " tagged observer=spectator");
		}
	}

	private static async Task WatchesWithLive()
	{
		string dir = TempDir();
		using FakeMesen fake = new FakeMesen(dir);
		AgentSessionInfo info = new AgentSessionInfo { SocketPath = fake.SocketPath, Pid = Environment.ProcessId, Owner = "codex", Step = "boot" };
		AgentSpectatorSession session = new AgentSpectatorSession(info, dir, dir);
		int frames = 0;
		List<SpectatorOverlay> overlays = new();
		session.BgraFrame += (data, w, h) => { if(w == 4 && h == 4 && data.Length == 64) Interlocked.Increment(ref frames); };
		session.OverlayUpdated += o => { lock(overlays) overlays.Add(o); };
		session.Start();
		await WaitFor(() => frames > 5 && overlays.Count > 1, 5000);

		Check(session.Mode == SpectatorVideoMode.Live, "LIVE mode");
		Check(frames > 5, $"frames streamed through the FIFO ({frames})");
		JsonObject start = fake.Requests.First(r => (string)r["type"]! == "LIVE" && (string?)r["action"] == "start");
		Check((string?)start["every"] == "2" || (string?)start["every"] == "3", "every from measured ~60 fps: " + start["every"]);
		string fifo = (string)start["video"]!;
		Check(SpectatorPolicy.OwnerPid(fifo) == Environment.ProcessId, "FIFO names this spectator");
		SpectatorOverlay last;
		lock(overlays) last = overlays[^1];
		Check(last.Location.StartsWith("Room 0x077"), "overlay location from GAMESTATE");
		Check(overlays.SelectMany(o => o.NewActions).Any(a => a.Contains("INPUT buttons=A")), "agent INPUT in actions log");
		Check(!overlays.SelectMany(o => o.NewActions).Any(a => a.Contains("STATE")), "observer reads filtered out");
		Check(last.LastInput == "buttons=A frames=4", "last input: " + last.LastInput);

		await session.DisposeAsync();
		Check(fake.Types.Last() == "LIVE" && (string?)fake.Requests.Last()["action"] == "stop", "own stream stopped on dispose");
		Check(fake.ActiveVideo == null, "no stream left behind");
		Check(!File.Exists(fifo), "FIFO removed");
		CheckObserverContract(fake);
		Directory.Delete(dir, true);
	}

	private static async Task FallsBackWhenAnotherToolStreams()
	{
		string dir = TempDir();
		using FakeMesen fake = new FakeMesen(dir, existingStream: "/tmp/studio/video.fifo");
		AgentSpectatorSession session = new AgentSpectatorSession(new AgentSessionInfo { SocketPath = fake.SocketPath, Pid = Environment.ProcessId }, dir, dir);
		int pngs = 0;
		session.PngFrame += _ => Interlocked.Increment(ref pngs);
		session.Start();
		await WaitFor(() => pngs > 2, 5000);
		await session.DisposeAsync();
		Check(pngs > 2, "screenshot fallback delivered frames");
		Check(!fake.Requests.Any(r => (string)r["type"]! == "LIVE" && (string?)r["action"] is "start" or "stop"), "never starts or stops another tool's stream");
		Check(fake.ActiveVideo == "/tmp/studio/video.fifo", "studio stream untouched");
		CheckObserverContract(fake);
		Directory.Delete(dir, true);
	}

	private static async Task ClearsAbandonedSpectatorStream()
	{
		string dir = TempDir();
		using FakeMesen fake = new FakeMesen(dir, existingStream: "/tmp/mesen2-spectate-999999-1.fifo");
		AgentSpectatorSession session = new AgentSpectatorSession(new AgentSessionInfo { SocketPath = fake.SocketPath, Pid = Environment.ProcessId }, dir, dir, pid => pid != 999999);
		int frames = 0;
		session.BgraFrame += (_, _, _) => Interlocked.Increment(ref frames);
		session.Start();
		await WaitFor(() => frames > 2, 5000);
		Check(session.Mode == SpectatorVideoMode.Live && frames > 2, "took over a stream left by an exited spectator");
		await session.DisposeAsync();
		CheckObserverContract(fake);
		Directory.Delete(dir, true);
	}

	private static async Task EndsWhenSocketDisappears()
	{
		string dir = TempDir();
		FakeMesen fake = new FakeMesen(dir);
		AgentSpectatorSession session = new AgentSpectatorSession(new AgentSessionInfo { SocketPath = fake.SocketPath, Pid = Environment.ProcessId }, dir, dir);
		string? ended = null;
		int frames = 0;
		session.Ended += r => ended = r;
		session.BgraFrame += (_, _, _) => Interlocked.Increment(ref frames);
		session.Start();
		await WaitFor(() => frames > 0, 5000);
		fake.Dispose();
		File.Delete(fake.SocketPath);
		await WaitFor(() => ended != null, 5000);
		Check(ended != null && ended.Contains("ended"), "session end reported: " + ended);
		await session.DisposeAsync();
		Check(!Directory.EnumerateFiles(dir, "*.fifo").Any(), "FIFO cleaned after the session ended");
		Directory.Delete(dir, true);
	}

	private static async Task UnthrottledRun(bool frameGate)
	{
		string dir = TempDir();
		using FakeMesen fake = new FakeMesen(dir, fpsRate: 1200, frameGate: frameGate);
		AgentSpectatorSession session = new AgentSpectatorSession(new AgentSessionInfo { SocketPath = fake.SocketPath, Pid = Environment.ProcessId }, dir, dir);
		int frames = 0, pngs = 0;
		session.BgraFrame += (_, _, _) => Interlocked.Increment(ref frames);
		session.PngFrame += _ => Interlocked.Increment(ref pngs);
		session.Start();
		await WaitFor(() => frames > 2 || pngs > 2, 5000);
		SpectatorVideoMode mode = session.Mode;
		uint every = session.Every;
		await session.DisposeAsync();
		if(frameGate) {
			Check(mode == SpectatorVideoMode.Live && every >= 30, $"gated LIVE samples an unthrottled run (mode {mode}, every {every})");
		} else {
			Check(mode == SpectatorVideoMode.Screenshot && pngs > 2, $"legacy LIVE replaced by screenshots on an unthrottled run (mode {mode})");
		}
		Check(fake.ActiveVideo == null, "no LIVE stream left on the agent");
		CheckObserverContract(fake);
		Directory.Delete(dir, true);
	}

	private static async Task WaitFor(Func<bool> condition, int timeoutMs)
	{
		Stopwatch sw = Stopwatch.StartNew();
		while(!condition() && sw.ElapsedMilliseconds < timeoutMs) {
			await Task.Delay(25);
		}
	}

	private static async Task<int> LiveProbe(string socket, int seconds)
	{
		AgentSpectatorSession session = new AgentSpectatorSession(new AgentSessionInfo { SocketPath = socket, Pid = PidFromStatus(socket) }, AgentSessionDiscovery.DefaultRecordsDir());
		long frames = 0, pngs = 0;
		SpectatorOverlay? last = null;
		session.BgraFrame += (_, w, h) => Interlocked.Increment(ref frames);
		session.PngFrame += _ => Interlocked.Increment(ref pngs);
		session.OverlayUpdated += o => last = o;
		session.StatusChanged += s => Console.WriteLine("status: " + s);
		session.Ended += r => Console.WriteLine("ended: " + r);
		Stopwatch sw = Stopwatch.StartNew();
		session.Start();
		await Task.Delay(seconds * 1000);
		await session.DisposeAsync();
		double secs = sw.Elapsed.TotalSeconds;
		Console.WriteLine($"mode={session.Mode} every={session.Every} bgra={frames} ({frames / secs:0.0}/s) png={pngs} ({pngs / secs:0.0}/s)");
		if(last != null) {
			Console.WriteLine($"agent fps={last.MeasuredFps:0} frame={last.Frame} paused={last.Paused} debugging={last.Debugging}");
			Console.WriteLine($"location={last.Location} | health={last.Health} | video={last.Video}");
		}
		return 0;
	}

	private static int PidFromStatus(string socket)
	{
		string status = socket.EndsWith(".sock") ? socket[..^5] + ".status" : socket + ".status";
		try {
			return JsonNode.Parse(File.ReadAllText(status))?["pid"]?.GetValue<int>() ?? 0;
		} catch {
			return 0;
		}
	}
}
