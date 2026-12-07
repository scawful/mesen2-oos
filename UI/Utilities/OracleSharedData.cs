using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mesen.Utilities
{
	/// <summary>Shared Oracle data broke a convention (missing file, unknown schema, bad write).</summary>
	public sealed class OracleDataException : Exception
	{
		public OracleDataException(string message) : base(message) { }
	}

	/// <summary>Byte access for the save-field engine (live WRAM in the app, a dictionary in tests).</summary>
	public interface IOracleMemory
	{
		int ReadByte(uint address);
		void WriteByte(uint address, int value);
	}

	public sealed class OracleDictMemory : IOracleMemory
	{
		public Dictionary<uint, int> Data { get; } = new();
		public int ReadByte(uint address) => Data.TryGetValue(address, out int v) ? v : 0;
		public void WriteByte(uint address, int value) => Data[address] = value & 0xFF;
	}

	/// <summary>One write from checkpoints.json or presets.json: exactly one op.</summary>
	public sealed class OracleWrite
	{
		public uint Address { get; init; }
		public string Op { get; init; } = "value";
		public int Operand { get; init; }
		public string Mode { get; init; } = "set";
		public string Name { get; init; } = "";

		public int Apply(int current)
		{
			return Op switch {
				"set_bits" => (current | Operand) & 0xFF,
				"clear_bits" => current & ~Operand & 0xFF,
				_ => Mode switch {
					"max" => Math.Max(current & 0xFF, Operand),
					"or" => (current | Operand) & 0xFF,
					_ => Operand
				}
			};
		}
	}

	/// <summary>
	/// docs/oracle_shared_conventions.md §3.1-3.5 for the desktop app. Must agree with
	/// tools/oos_client/mesen2_client_lib/oracle_data.py, oracle_artifacts.py and the Android port on
	/// tests/fixtures/oracle/conventions_vectors.json (run by tools/oracle_play_test).
	/// </summary>
	public static class OracleSharedData
	{
		public static readonly IReadOnlyDictionary<string, string> Schemas = new Dictionary<string, string>() {
			["save_fields.json"] = "oracle-debug-save-fields/1",
			["checkpoints.json"] = "oracle-debug-checkpoints/1",
			["presets.json"] = "oracle-debug-presets/1",
			["warps.json"] = "oracle-debug-warps/1",
		};
		private static readonly string[] WriteOps = { "value", "set_bits", "clear_bits" };
		private static readonly string[] PresetModes = { "set", "max", "or" };
		public const int SaveSize = 0x500;
		public const int ChecksumFixupOffset = 0x4FE;

		// ------------------------------------------------------------ data directory (§3.2)

		public static List<string> DebugDataCandidates(Func<string, string?>? env = null, string? home = null)
		{
			env ??= Environment.GetEnvironmentVariable;
			List<string> list = new();
			string? direct = env("OOS_DEBUG_DATA");
			if(!string.IsNullOrWhiteSpace(direct)) {
				list.Add(ExpandHome(direct));
			}
			foreach(string name in new[] { "OOS_ROOT", "ORACLE_OF_SECRETS_ROOT", "MESEN2_PROJECT_ROOT" }) {
				string? root = env(name);
				if(!string.IsNullOrWhiteSpace(root)) {
					list.Add(Path.Combine(ExpandHome(root), "Data", "debug"));
				}
			}
			home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
			list.Add(Path.Combine(home, "src", "hobby", "oracle-of-secrets", "Data", "debug"));
			return list;
		}

		/// <summary>First existing of OOS_DEBUG_DATA, OOS_ROOT, ORACLE_OF_SECRETS_ROOT, MESEN2_PROJECT_ROOT, ~/src/hobby/oracle-of-secrets.</summary>
		public static string? DebugDataDir(Func<string, string?>? env = null, string? home = null)
		{
			return DebugDataCandidates(env, home).FirstOrDefault(Directory.Exists);
		}

		private static string ExpandHome(string path)
		{
			if(path == "~" || path.StartsWith("~/")) {
				return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Length > 2 ? path[2..] : "");
			}
			return path;
		}

		/// <summary>Parse one shared file and refuse an unknown schema.</summary>
		public static JsonDocument Load(string name, string? directory = null)
		{
			directory ??= DebugDataDir() ?? throw new OracleDataException("Oracle Data/debug not found; set OOS_DEBUG_DATA or OOS_ROOT.");
			string path = Path.Combine(directory, name);
			if(!File.Exists(path)) {
				throw new OracleDataException(path + " not found");
			}
			JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
			CheckSchema(doc.RootElement, name, path);
			return doc;
		}

		public static void CheckSchema(JsonElement root, string name, string where)
		{
			if(!Schemas.TryGetValue(name, out string? expected)) {
				return;
			}
			string? got = root.TryGetProperty("schema", out JsonElement s) ? s.GetString() : null;
			if(got != expected) {
				throw new OracleDataException($"{where}: schema '{got}', this build reads '{expected}'");
			}
		}

		// ------------------------------------------------------------ writes (§3.4)

		public static int Hex(string text)
		{
			string t = text.Trim().Replace("$", "");
			if(t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
				t = t[2..];
			}
			return int.Parse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
		}

		public static int Hex(JsonElement e)
		{
			return e.ValueKind == JsonValueKind.Number ? e.GetInt32() : Hex(e.GetString() ?? throw new OracleDataException("expected a hex string"));
		}

		/// <summary>Parse a write; throws unless it has exactly one op, a one-byte operand and a WRAM address.</summary>
		public static OracleWrite ParseWrite(JsonElement w, bool allowMode = false)
		{
			string[] ops = WriteOps.Where(op => w.TryGetProperty(op, out _)).ToArray();
			string addrText = w.TryGetProperty("addr", out JsonElement a) ? a.ToString() : "?";
			if(ops.Length != 1) {
				throw new OracleDataException($"write {addrText}: needs exactly one of value/set_bits/clear_bits, has {(ops.Length == 0 ? "none" : string.Join(", ", ops))}");
			}
			if(a.ValueKind == JsonValueKind.Undefined) {
				throw new OracleDataException("write has no addr");
			}
			int addr = Hex(a);
			if(addr < 0x7E0000 || addr > 0x7FFFFF) {
				throw new OracleDataException($"write 0x{addr:X6}: address outside WRAM $7E0000-$7FFFFF");
			}
			int operand = Hex(w.GetProperty(ops[0]));
			if(operand < 0 || operand > 0xFF) {
				throw new OracleDataException($"write 0x{addr:X6}: operand 0x{operand:X} is more than one byte");
			}
			string mode = w.TryGetProperty("mode", out JsonElement m) ? m.GetString() ?? "set" : "set";
			if(mode != "set" && (!allowMode || !PresetModes.Contains(mode))) {
				throw new OracleDataException($"write 0x{addr:X6}: mode '{mode}' not allowed");
			}
			return new OracleWrite() {
				Address = (uint)addr, Op = ops[0], Operand = operand, Mode = mode,
				Name = w.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : ""
			};
		}

		/// <summary>Fold writes in file order onto current bytes; returns final byte per address in first-touch order.</summary>
		public static List<KeyValuePair<uint, int>> Fold(IEnumerable<OracleWrite> writes, Func<uint, int> read)
		{
			Dictionary<uint, int> values = new();
			List<uint> order = new();
			foreach(OracleWrite w in writes) {
				if(!values.TryGetValue(w.Address, out int current)) {
					current = read(w.Address) & 0xFF;
					order.Add(w.Address);
				}
				values[w.Address] = w.Apply(current);
			}
			return order.Select(addr => new KeyValuePair<uint, int>(addr, values[addr])).ToList();
		}

		// ------------------------------------------------------------ save block

		/// <summary>$701FFE word to slot 1..3, or null: callers must then refuse to write SRAM.</summary>
		public static int? ActiveSlot(int word)
		{
			return (word & 0xFFFF) switch { 2 => 1, 4 => 2, 6 => 3, _ => null };
		}

		/// <summary>Inverse word stored at +$4FE so the LE word sum of the block is $5A5A.</summary>
		public static int ChecksumFixup(byte[] block)
		{
			if(block.Length < ChecksumFixupOffset) {
				throw new OracleDataException($"save block is {block.Length} bytes");
			}
			int sum = 0;
			for(int i = 0; i < ChecksumFixupOffset; i += 2) {
				sum = (sum + (block[i] | (block[i + 1] << 8))) & 0xFFFF;
			}
			return (0x5A5A - sum) & 0xFFFF;
		}

		// ------------------------------------------------------------ artifacts (§3.5)

		public static readonly string[] ArtifactKinds = { "state", "bug", "screenshot", "video", "session" };

		public static string Slug(string? title)
		{
			string s = Regex.Replace((title ?? "").ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
			return (s.Length > 40 ? s[..40] : s).TrimEnd('-');
		}

		public static string ArtifactId(string kind, string? title, DateTime utc)
		{
			if(!ArtifactKinds.Contains(kind)) {
				throw new OracleDataException($"unknown artifact kind '{kind}'");
			}
			string stamp = utc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
			string slug = Slug(title);
			return slug.Length > 0 ? $"{stamp}-{kind}-{slug}" : $"{stamp}-{kind}";
		}

		/// <summary>OOS_ARTIFACT_ROOT, else &lt;Mesen home&gt;/Oracle.</summary>
		public static string ArtifactRoot(string mesenHome, Func<string, string?>? env = null)
		{
			env ??= Environment.GetEnvironmentVariable;
			string? overrideRoot = env("OOS_ARTIFACT_ROOT");
			return string.IsNullOrWhiteSpace(overrideRoot) ? Path.Combine(mesenHome, "Oracle") : ExpandHome(overrideRoot);
		}

		public static string RoleFor(string name)
		{
			string n = name.ToLowerInvariant();
			if(n.EndsWith(".mss")) return "state";
			if(n.StartsWith("thumb") && n.EndsWith(".png")) return "thumbnail";
			if(n.EndsWith(".png")) return "screenshot";
			if(n.EndsWith(".mp4") || n.EndsWith(".avi")) return "video";
			if(n == "report.json" || n == "report.md") return "report";
			if(n.Contains("telemetry")) return "telemetry";
			return "other";
		}

		/// <summary>
		/// Write a directory artifact (state, bug, session): &lt;root&gt;/&lt;kind&gt;s/&lt;id&gt;/{files, manifest.json}.
		/// Returns the manifest path. rom needs a 40-hex sha1 (the restore compatibility key).
		/// </summary>
		public static string WriteArtifact(string root, string kind, string? title, IReadOnlyDictionary<string, byte[]> files,
			string romFilename, string romSha1, string? romCrc32, string? romBuild, string appVersion,
			IReadOnlyDictionary<string, object?>? game = null, string? note = null, string? category = null,
			DateTime? utcNow = null, IEnumerable<string>? errors = null)
		{
			string folder = kind switch { "state" => "states", "bug" => "bugs", "session" => "sessions",
				_ => throw new OracleDataException($"WriteArtifact handles state/bug/session, not '{kind}'") };
			string sha1 = romSha1.ToLowerInvariant();
			if(!Regex.IsMatch(sha1, "^[0-9a-f]{40}$")) {
				throw new OracleDataException("rom.sha1 (40 hex) is required");
			}
			DateTime now = (utcNow ?? DateTime.UtcNow).ToUniversalTime();
			string parent = Path.Combine(root, folder);
			Directory.CreateDirectory(parent);
			string baseId = ArtifactId(kind, title, now);
			string id = baseId;
			for(int n = 2; Directory.Exists(Path.Combine(parent, id)); n++) {
				id = $"{baseId}-{n}";
			}
			string dir = Path.Combine(parent, id);
			Directory.CreateDirectory(dir);
			List<string> errs = errors?.ToList() ?? new();

			using MemoryStream ms = new();
			using(Utf8JsonWriter j = new(ms, new JsonWriterOptions() { Indented = true })) {
				j.WriteStartObject();
				j.WriteString("schema", "oos-artifact/1");
				j.WriteString("id", id);
				j.WriteString("kind", kind);
				j.WriteString("status", errs.Count > 0 ? "partial" : "complete");
				j.WriteString("created_at", now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
				WriteNullable(j, "title", string.IsNullOrEmpty(title) ? null : title);
				WriteNullable(j, "note", note);
				WriteNullable(j, "category", category);
				j.WriteStartArray("tags"); j.WriteEndArray();
				j.WriteStartObject("source");
				j.WriteString("app", "mesen-desktop");
				j.WriteString("version", appVersion);
				j.WriteNull("build");
				j.WriteNull("device");
				j.WriteEndObject();
				j.WriteStartObject("rom");
				WriteNullable(j, "filename", romFilename);
				j.WriteString("sha1", sha1);
				WriteNullable(j, "crc32", romCrc32?.ToLowerInvariant());
				WriteNullable(j, "build", romBuild);
				j.WriteEndObject();
				if(game == null) {
					j.WriteNull("game");
				} else {
					j.WriteStartObject("game");
					foreach(KeyValuePair<string, object?> g in game) {
						switch(g.Value) {
							case null: j.WriteNull(g.Key); break;
							case bool b: j.WriteBoolean(g.Key, b); break;
							case int i: j.WriteNumber(g.Key, i); break;
							case long l: j.WriteNumber(g.Key, l); break;
							case byte by: j.WriteNumber(g.Key, by); break;
							default: j.WriteString(g.Key, Convert.ToString(g.Value, CultureInfo.InvariantCulture)); break;
						}
					}
					j.WriteEndObject();
				}
				j.WriteStartArray("files");
				foreach(KeyValuePair<string, byte[]> f in files) {
					File.WriteAllBytes(Path.Combine(dir, f.Key), f.Value);
					j.WriteStartObject();
					j.WriteString("name", f.Key);
					j.WriteString("role", RoleFor(f.Key));
					j.WriteNumber("size", f.Value.Length);
					j.WriteString("sha256", Convert.ToHexString(SHA256.HashData(f.Value)).ToLowerInvariant());
					j.WriteEndObject();
				}
				j.WriteEndArray();
				j.WriteStartArray("warnings"); j.WriteEndArray();
				j.WriteStartArray("errors");
				foreach(string e in errs) j.WriteStringValue(e);
				j.WriteEndArray();
				j.WriteEndObject();
			}
			string manifest = Path.Combine(dir, "manifest.json");
			File.WriteAllText(manifest, Encoding.UTF8.GetString(ms.ToArray()) + "\n");
			return manifest;
		}

		private static void WriteNullable(Utf8JsonWriter j, string name, string? value)
		{
			if(value == null) j.WriteNull(name); else j.WriteString(name, value);
		}

		/// <summary>The one restore rule: manifest rom.sha1 equals the loaded ROM's sha1.</summary>
		public static bool RomCompatible(string? manifestSha1, string? loadedSha1)
		{
			return !string.IsNullOrEmpty(manifestSha1) && string.Equals(manifestSha1, loadedSha1, StringComparison.OrdinalIgnoreCase);
		}
	}

	public sealed class OracleAlso
	{
		public string When { get; init; } = "always";
		public uint Address { get; init; }
		public string Op { get; init; } = "";
		public int? Value { get; init; }
		public int? IfEquals { get; init; }
		public int[] Table { get; init; } = Array.Empty<int>();
	}

	/// <summary>One entry of Data/debug/save_fields.json.</summary>
	public sealed class OracleSaveField
	{
		public string Key { get; init; } = "";
		public string Tab { get; init; } = "";
		public string Label { get; init; } = "";
		public string Kind { get; init; } = "value";
		public uint Address { get; init; }
		public string Symbol { get; init; } = "";
		public int Mask { get; init; }
		public int Max { get; init; } = 0xFF;
		public int Step { get; init; } = 1;
		public string[]? Names { get; init; }
		public bool Owned { get; init; }
		public int Threshold { get; init; }
		public int[]? Toggle { get; init; }
		public string Action { get; init; } = "";
		public List<OracleAlso> Also { get; init; } = new();
	}

	/// <summary>Save-field catalog and edit engine shared with Python (oracle_data.SaveFields) and Android.</summary>
	public sealed class OracleSaveFields
	{
		public List<OracleSaveField> Fields { get; } = new();
		private readonly Dictionary<string, OracleSaveField> _byKey = new();

		public static OracleSaveFields Load(string? directory = null)
		{
			using JsonDocument doc = OracleSharedData.Load("save_fields.json", directory);
			return Parse(doc.RootElement);
		}

		public static OracleSaveFields Parse(JsonElement root)
		{
			OracleSharedData.CheckSchema(root, "save_fields.json", "save_fields.json");
			OracleSaveFields catalog = new();
			foreach(JsonElement f in root.GetProperty("fields").EnumerateArray()) {
				string kind = Str(f, "kind", "value");
				OracleSaveField field = new() {
					Key = Str(f, "key"), Tab = Str(f, "tab"), Label = Str(f, "label"), Kind = kind,
					Address = kind == "action" ? 0 : (uint)OracleSharedData.Hex(f.GetProperty("addr")),
					Symbol = Str(f, "symbol"),
					Mask = f.TryGetProperty("mask", out JsonElement m) ? OracleSharedData.Hex(m) : 0,
					Max = f.TryGetProperty("max", out JsonElement mx) && mx.ValueKind == JsonValueKind.Number ? mx.GetInt32() : 0xFF,
					Step = f.TryGetProperty("step", out JsonElement st) && st.ValueKind == JsonValueKind.Number ? st.GetInt32() : 1,
					Names = f.TryGetProperty("names", out JsonElement nm) ? nm.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : null,
					Owned = f.TryGetProperty("owned", out JsonElement ow) && ow.ValueKind == JsonValueKind.True,
					Threshold = f.TryGetProperty("threshold", out JsonElement th) ? th.GetInt32() : 0,
					Toggle = f.TryGetProperty("toggle", out JsonElement tg) ? tg.EnumerateArray().Select(OracleSharedData.Hex).ToArray() : null,
					Action = Str(f, "action"),
					Also = f.TryGetProperty("also", out JsonElement al) ? al.EnumerateArray().Select(a => new OracleAlso() {
						When = Str(a, "when", "always"),
						Address = (uint)OracleSharedData.Hex(a.GetProperty("addr")),
						Op = Str(a, "op"),
						Value = a.TryGetProperty("value", out JsonElement v) ? OracleSharedData.Hex(v) : null,
						IfEquals = a.TryGetProperty("if_equals", out JsonElement ie) ? OracleSharedData.Hex(ie) : null,
						Table = a.TryGetProperty("table", out JsonElement t) ? t.EnumerateArray().Select(OracleSharedData.Hex).ToArray() : Array.Empty<int>()
					}).ToList() : new()
				};
				catalog.Fields.Add(field);
				catalog._byKey[field.Key] = field;
			}
			return catalog;
		}

		private static string Str(JsonElement e, string name, string fallback = "")
		{
			return e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
		}

		public OracleSaveField this[string key] => _byKey.TryGetValue(key, out OracleSaveField? f) ? f : throw new OracleDataException($"unknown save field '{key}'");

		public OracleSaveField? Find(string key) => _byKey.TryGetValue(key, out OracleSaveField? f) ? f : null;

		/// <summary>The field with this address (and mask for flags), for hand-written UI catalogs that want the shared semantics.</summary>
		public OracleSaveField? FindByAddress(uint address, int mask = 0)
		{
			return Fields.FirstOrDefault(f => f.Address == address && (mask == 0 ? f.Kind is "value" or "word" or "bits" : f.Kind == "flag" && f.Mask == mask));
		}

		public static int Read(OracleSaveField f, IOracleMemory mem)
		{
			if(f.Kind == "action") return 0;
			int lo = mem.ReadByte(f.Address);
			return f.Kind switch {
				"flag" => (lo & f.Mask) != 0 ? 1 : 0,
				"song" => lo >= f.Threshold ? 1 : 0,
				"word" => lo | (mem.ReadByte(f.Address + 1) << 8),
				_ => lo
			};
		}

		/// <summary>Owned fields count only an exact $01 (the game checks == 1).</summary>
		public static bool IsOwned(OracleSaveField f, IOracleMemory mem) => mem.ReadByte(f.Address) == 1;

		public static string Text(OracleSaveField f, int value)
		{
			if(f.Kind == "flag" || f.Kind == "song") return value != 0 ? "ON" : "OFF";
			if(f.Kind == "bits") return $"${value:X2}";
			string other = $"Other ({value})";
			if(f.Toggle != null) return value == f.Toggle[^1] ? "ON" : value == f.Toggle[0] ? "OFF" : other;
			if(f.Names != null) return value >= 0 && value < f.Names.Length ? f.Names[value] : other;
			if(f.Owned) return value == 0 ? "no" : value == 1 ? "yes" : other;
			return value.ToString(CultureInfo.InvariantCulture);
		}

		/// <summary>Apply one edit plus its companion writes; returns the field's new value.</summary>
		public int Edit(OracleSaveField f, IOracleMemory mem, int? value = null, bool? flag = null, bool toggle = false)
		{
			if(f.Kind == "action") {
				throw new OracleDataException($"{f.Key} is an action ('{f.Action}')");
			}
			int before = mem.ReadByte(f.Address);
			if(f.Kind == "flag") {
				bool on = flag ?? (before & f.Mask) == 0;
				int next = on ? before | f.Mask : before & ~f.Mask & 0xFF;
				mem.WriteByte(f.Address, next);
				RunAlso(f, mem, on ? "set" : "clear", next);
				return Read(f, mem);
			}
			if(f.Kind == "song") {
				bool on = flag ?? before < f.Threshold;
				mem.WriteByte(f.Address, on ? f.Threshold : Math.Max(0, f.Threshold - 1));
				RunAlso(f, mem, on ? "set" : "clear", mem.ReadByte(f.Address));
				return Read(f, mem);
			}
			if(toggle) {
				if(f.Toggle != null) {
					value = before == f.Toggle[^1] ? f.Toggle[0] : f.Toggle[^1];
				} else {
					value = Read(f, mem) != 0 ? 0 : f.Max;
				}
			}
			if(value == null) {
				throw new OracleDataException($"{f.Key}: edit needs value, flag or toggle");
			}
			int v = value.Value;
			if(f.Toggle != null) {
				if(!f.Toggle.Contains(v)) throw new OracleDataException($"{f.Key}: value must be one of the toggle values");
			} else {
				v = Math.Clamp(v, 0, f.Max);
			}
			mem.WriteByte(f.Address, v & 0xFF);
			if(f.Kind == "word") {
				mem.WriteByte(f.Address + 1, (v >> 8) & 0xFF);
			}
			RunAlso(f, mem, v != 0 ? "nonzero" : "zero", v);
			return Read(f, mem);
		}

		private static void RunAlso(OracleSaveField f, IOracleMemory mem, string evt, int value)
		{
			foreach(OracleAlso a in f.Also) {
				if(a.When != "always" && a.When != evt) continue;
				int cur = mem.ReadByte(a.Address);
				switch(a.Op) {
					case "copy":
						mem.WriteByte(a.Address, value & 0xFF);
						if(f.Kind == "word") mem.WriteByte(a.Address + 1, (value >> 8) & 0xFF);
						break;
					case "raise":
						if(cur < (a.Value ?? 0)) mem.WriteByte(a.Address, a.Value ?? 0);
						break;
					case "set_bits":
						mem.WriteByte(a.Address, cur | (a.Value ?? 0));
						break;
					case "clear_bits":
						mem.WriteByte(a.Address, cur & ~(a.Value ?? 0) & 0xFF);
						break;
					case "value":
						if(a.IfEquals == null || cur == a.IfEquals) mem.WriteByte(a.Address, a.Value ?? 0);
						break;
					case "lookup":
						if(value >= 0 && value < a.Table.Length) mem.WriteByte(a.Address, a.Table[value]);
						break;
					default:
						throw new OracleDataException($"{f.Key}: unknown also op '{a.Op}'");
				}
			}
		}
	}
}
