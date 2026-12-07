using Mesen.Utilities;
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Mesen.Interop
{
	public enum MemoryType { SnesMemory, SnesSaveRam }
	public enum RomFormat { Unknown, Sfc }
	public sealed class RomInfo { public RomFormat Format { get; set; } }
	public static class EmuApi
	{
		public static RomInfo GetRomInfo() => new RomInfo();
		public static bool IsPaused() => true;
		public static void Pause() {}
		public static void Resume() {}
		public static void LoadStateFile(string path) {}
	}
	public static class DebugApi
	{
		public static void InitializeDebugger() {}
		public static byte GetMemoryValue(MemoryType type, uint address) => 0;
		public static void SetMemoryValue(MemoryType type, uint address, byte value) {}
		public static byte[] GetMemoryValues(MemoryType type, uint start, uint end) => new byte[end - start + 1];
		public static void SetMemoryValues(MemoryType type, uint address, byte[] data, int length) {}
	}
}

namespace Mesen.Utilities
{
	public static class OracleStateLibrary
	{
		public static string GetLibraryRootPath() => Path.GetTempPath();
	}
}

internal static class Program
{
	private const string Checkpoints = """
	{
	  "schema": "oracle-debug-checkpoints/1",
	  "checkpoints": [
	    {"id": "intro-bed", "label": "Bed", "location": {"entrance": "0x01"},
	     "writes": [{"addr": "0x7EF3C5", "value": "0x00", "name": "GameState"}]},
	    {"id": "fortress-open", "label": "Fortress", "after": "intro-bed", "location": {"entrance": "0x37"},
	     "writes": [{"addr": "0x7EF3D4", "set_bits": "0x02", "name": "MakuTreeQuest"}]}
	  ],
	  "todo": [{"id": "abyss-owl", "reason": "not placed"}]
	}
	""";

	private const string Warps = """
	{
	  "schema": "oracle-debug-warps/1",
	  "entrances": [
	    {"id": "0x01", "label": "Link's House", "room": "0x0104", "area": "0x33"},
	    {"id": "0x37", "label": "Fortress", "room": "0x000C", "area": "0x4B"},
	    {"id": "0x10", "label": "Village Shop", "room": "0x0110", "area": "0x18"}
	  ],
	  "areas": [
	    {"area": "0x40", "name": "Temporal Gate", "via_room": "0x0020"},
	    {"area": "0xB0", "name": "Special", "via_room": "0x0001"}
	  ]
	}
	""";

	public static int Main()
	{
		Expect(OraclePlayCatalog.ApplyWrite(0x10, "set_bits", 0x02) == 0x12, "set_bits");
		Expect(OraclePlayCatalog.ApplyWrite(0xFF, "clear_bits", 0x0F) == 0xF0, "clear_bits");
		byte[] block = new byte[0x500];
		Expect(OraclePlayCatalog.StampSaveChecksum(block) == 0x5A5A, "checksum");

		OraclePlayCatalog.Catalog catalog = OraclePlayCatalog.Parse(Checkpoints, Warps);
		Expect(catalog.Error.Length == 0, catalog.Error);
		OraclePlayCatalog.Jump? fortress = OraclePlayCatalog.Find(catalog, "checkpoint", "fortress-open");
		Expect(fortress != null && fortress.Chain.Count == 2 && fortress.Chain[0] == "intro-bed", "chain");
		Expect(fortress!.StoryWrites.Count == 2 && fortress.StoryWrites[1].Op == "set_bits", "writes");
		Expect(fortress.Method == "reload", "method " + fortress.Method);
		Expect(Poke(fortress, 0x7E010E) == 0x37 && Poke(fortress, 0x7E0010) == 0x05 && Poke(fortress, 0x7EF3CA) == 0x40, "pokes");
		OraclePlayCatalog.Jump? shop = OraclePlayCatalog.Find(catalog, "warp-entrance", "0x10");
		Expect(shop != null && shop.Method == "unsupported", "shop");
		OraclePlayCatalog.Jump? gate = OraclePlayCatalog.Find(catalog, "warp-area", "0x40");
		Expect(gate != null && gate.Method == "area" && Poke(gate, 0x7E0010) == 0x08, "area");
		OraclePlayCatalog.Jump? special = OraclePlayCatalog.Find(catalog, "warp-area", "0xB0");
		Expect(special != null && special.Unsupported, "special");
		OraclePlayCatalog.Jump? todo = OraclePlayCatalog.Find(catalog, "checkpoint", "abyss-owl");
		Expect(todo != null && todo.Todo, "todo");
		Expect(OraclePlayCatalog.Parse("{\"schema\":\"other\"}", Warps).Error.Length > 0, "bad schema");
		string noRom = OraclePlayJump.Execute(fortress);
		Expect(noRom == "No ROM loaded.", noRom);

		string liveDir = OraclePlayCatalog.ResolveDebugDataDirectory();
		if(!string.IsNullOrWhiteSpace(liveDir)) {
			OraclePlayCatalog.Catalog live = OraclePlayCatalog.LoadFromDirectory(liveDir);
			Expect(live.Error.Length == 0, "live catalog error: " + live.Error);
			Expect(live.Entrances.Count > 0 && live.Areas.Count > 0 && live.Checkpoints.Count > 0, "live catalog empty");
			Expect(live.Warnings.Count == 0, "live catalog warnings: " + string.Join("; ", live.Warnings));
			Console.WriteLine($"Live Data/debug ok ({live.Checkpoints.Count} checkpoints, {live.Entrances.Count} entrances, {live.Areas.Count} areas)");
		}

		// Strict writes: a write with no op or two ops is refused, never written as 0.
		OraclePlayCatalog.Catalog strict = OraclePlayCatalog.Parse(Checkpoints.Replace("\"set_bits\": \"0x02\"", "\"note\": \"no op\""), Warps);
		Expect(strict.Warnings.Any(w => w.Contains("exactly one")), "no-op write must warn: " + string.Join("; ", strict.Warnings));

		int vectors = RunConventionVectors();
		Console.WriteLine($"Conventions vectors ok ({vectors} cases)");
		Console.WriteLine("OraclePlayCatalogTest ok");
		return 0;
	}

	private static string RepoRoot()
	{
		for(DirectoryInfo? d = new(AppContext.BaseDirectory); d != null; d = d.Parent) {
			if(Directory.Exists(Path.Combine(d.FullName, "tests", "fixtures", "oracle"))) return d.FullName;
		}
		throw new InvalidOperationException("tests/fixtures/oracle not found above " + AppContext.BaseDirectory);
	}

	private static OracleDictMemory Mem(JsonElement bytes)
	{
		OracleDictMemory m = new();
		foreach(JsonProperty p in bytes.EnumerateObject()) m.WriteByte((uint)OracleSharedData.Hex(p.Name), OracleSharedData.Hex(p.Value));
		return m;
	}

	/// <summary>tests/fixtures/oracle/conventions_vectors.json against OracleSharedData (same file as Python and Android).</summary>
	private static int RunConventionVectors()
	{
		string root = RepoRoot();
		using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "tests", "fixtures", "oracle", "conventions_vectors.json")));
		JsonElement v = doc.RootElement;
		Expect(v.GetProperty("schema").GetString() == "oos-conventions-vectors/1", "vectors schema");
		OracleSaveFields fields = OracleSaveFields.Load(Path.Combine(root, "Android", "app", "src", "main", "assets", "oracle"));
		int n = 0;

		foreach(JsonElement c in v.GetProperty("field_edits").EnumerateArray()) {
			string name = c.GetProperty("name").GetString()!;
			OracleDictMemory m = Mem(c.GetProperty("before"));
			JsonElement e = c.GetProperty("edit");
			fields.Edit(fields[c.GetProperty("key").GetString()!], m,
				value: e.TryGetProperty("value", out JsonElement val) ? val.GetInt32() : null,
				flag: e.TryGetProperty("flag", out JsonElement fl) ? fl.GetBoolean() : null,
				toggle: e.TryGetProperty("toggle", out JsonElement tg) && tg.GetBoolean());
			foreach(JsonProperty p in c.GetProperty("after").EnumerateObject()) {
				int got = m.ReadByte((uint)OracleSharedData.Hex(p.Name));
				Expect(got == OracleSharedData.Hex(p.Value), $"field_edits '{name}' {p.Name}: got ${got:X2}, want {p.Value}");
			}
			n++;
		}
		foreach(JsonElement c in v.GetProperty("field_reads").EnumerateArray()) {
			string name = c.GetProperty("name").GetString()!;
			OracleSaveField f = fields[c.GetProperty("key").GetString()!];
			OracleDictMemory m = Mem(c.GetProperty("before"));
			int value = OracleSaveFields.Read(f, m);
			if(c.TryGetProperty("owned", out JsonElement owned)) Expect(OracleSaveFields.IsOwned(f, m) == owned.GetBoolean(), "owned " + name);
			if(c.TryGetProperty("text", out JsonElement text)) Expect(OracleSaveFields.Text(f, value) == text.GetString(), $"text {name}: {OracleSaveFields.Text(f, value)}");
			if(c.TryGetProperty("flag", out JsonElement flag)) Expect((value != 0) == flag.GetBoolean(), "flag " + name);
			n++;
		}
		foreach(JsonElement c in v.GetProperty("write_folds").EnumerateArray()) {
			OracleDictMemory m = Mem(c.GetProperty("before"));
			List<OracleWrite> writes = c.GetProperty("writes").EnumerateArray().Select(w => OracleSharedData.ParseWrite(w, allowMode: true)).ToList();
			Dictionary<string, string> got = OracleSharedData.Fold(writes, a => m.ReadByte(a)).ToDictionary(kv => $"0x{kv.Key:X6}", kv => $"0x{kv.Value:X2}");
			Dictionary<string, string> want = c.GetProperty("after").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
			Expect(got.Count == want.Count && got.All(kv => want.TryGetValue(kv.Key, out string? w) && w == kv.Value), "write_folds " + c.GetProperty("name").GetString());
			n++;
		}
		foreach(JsonElement c in v.GetProperty("write_rejects").EnumerateArray()) {
			bool threw = false;
			try { OracleSharedData.ParseWrite(c.GetProperty("write"), allowMode: true); } catch(OracleDataException) { threw = true; }
			Expect(threw, "write_rejects " + c.GetProperty("name").GetString());
			n++;
		}
		foreach(JsonElement c in v.GetProperty("active_slot").EnumerateArray()) {
			int? want = c.GetProperty("slot").ValueKind == JsonValueKind.Null ? null : c.GetProperty("slot").GetInt32();
			Expect(OracleSharedData.ActiveSlot(OracleSharedData.Hex(c.GetProperty("word"))) == want, "active_slot " + c.GetProperty("word"));
			n++;
		}
		foreach(JsonElement c in v.GetProperty("checksum").EnumerateArray()) {
			byte[] block = new byte[OracleSharedData.SaveSize];
			foreach(JsonProperty p in c.GetProperty("bytes").EnumerateObject()) block[OracleSharedData.Hex(p.Name)] = (byte)OracleSharedData.Hex(p.Value);
			Expect(OracleSharedData.ChecksumFixup(block) == OracleSharedData.Hex(c.GetProperty("fixup")), "checksum " + c.GetProperty("name").GetString());
			n++;
		}
		foreach(JsonElement c in v.GetProperty("artifact_ids").EnumerateArray()) {
			DateTime utc = DateTime.Parse(c.GetProperty("utc").GetString()!, System.Globalization.CultureInfo.InvariantCulture,
				System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
			string got = OracleSharedData.ArtifactId(c.GetProperty("kind").GetString()!, c.GetProperty("title").GetString(), utc);
			Expect(got == c.GetProperty("id").GetString(), "artifact id " + got);
			n++;
		}

		// Writer round trip: same layout Python and Android read (oos-artifact/1, collision suffix).
		string tmp = Path.Combine(Path.GetTempPath(), "oos-artifact-test-" + Guid.NewGuid().ToString("N"));
		try {
			DateTime when = new(2026, 12, 7, 22, 15, 30, 123, DateTimeKind.Utc);
			Dictionary<string, byte[]> files = new() { ["state.mss"] = new byte[] { 1, 2, 3 }, ["thumb.png"] = new byte[] { 4 } };
			string first = OracleSharedData.WriteArtifact(tmp, "state", "D4 boss door!", files, "oos168x.sfc",
				"0E365616014911F7C6FFDA04D9A0CF718BB204C2", "9109C3A5", "b72", "test", utcNow: when);
			string second = OracleSharedData.WriteArtifact(tmp, "state", "D4 boss door!", files, "oos168x.sfc",
				"0e365616014911f7c6ffda04d9a0cf718bb204c2", null, null, "test", utcNow: when);
			Expect(Path.GetFileName(Path.GetDirectoryName(first)) == "20261207T221530Z-state-d4-boss-door", first);
			Expect(Path.GetFileName(Path.GetDirectoryName(second)) == "20261207T221530Z-state-d4-boss-door-2", second);
			using JsonDocument m = JsonDocument.Parse(File.ReadAllText(first));
			Expect(m.RootElement.GetProperty("rom").GetProperty("sha1").GetString() == "0e365616014911f7c6ffda04d9a0cf718bb204c2", "sha1 lowercase");
			Expect(m.RootElement.GetProperty("created_at").GetString() == "2026-12-07T22:15:30.123Z", "created_at");
			Expect(m.RootElement.GetProperty("files")[1].GetProperty("role").GetString() == "thumbnail", "thumb role");
			Expect(OracleSharedData.RomCompatible("0E365616014911F7C6FFDA04D9A0CF718BB204C2", "0e365616014911f7c6ffda04d9a0cf718bb204c2"), "rom compat");
		} finally {
			if(Directory.Exists(tmp)) Directory.Delete(tmp, true);
		}

		// The current-layout fixture written by another frontend reads here too.
		string fixture = Path.Combine(root, "tests", "fixtures", "oracle", "artifacts", "current", "states", "20261207T221530Z-state-d4-boss-door");
		using JsonDocument fx = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture, "manifest.json")));
		foreach(JsonElement f in fx.RootElement.GetProperty("files").EnumerateArray()) {
			byte[] data = File.ReadAllBytes(Path.Combine(fixture, f.GetProperty("name").GetString()!));
			string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
			Expect(sha == f.GetProperty("sha256").GetString() && data.Length == f.GetProperty("size").GetInt32(), "fixture file " + f.GetProperty("name"));
		}
		return n;
	}

	private static int Poke(OraclePlayCatalog.Jump jump, uint addr)
	{
		OraclePlayCatalog.Write? write = jump.WarpPokes.FirstOrDefault(item => item.Addr == addr);
		return write == null ? -1 : write.Operand;
	}

	private static void Expect(bool ok, string message)
	{
		if(!ok) throw new InvalidOperationException(message);
	}
}
