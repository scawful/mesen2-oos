package ca.mesen.oos;

import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.time.Instant;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * Runs tests/fixtures/oracle/conventions_vectors.json (shared with tools/oos_client pytest and the
 * desktop tools/oracle_play_test) against SaveFields / OracleArtifacts, plus an oos-artifact/1
 * bug-capture round trip. Field keys refer to the bundled assets/oracle/save_fields.json.
 */
final class ConventionsVectorsTest {
    private static int checks;

    static final class Mem implements SaveFields.Mem {
        final Map<Integer, Integer> data = new HashMap<>();

        public int readByte(int address) { return data.getOrDefault(address, 0); }
        public boolean writeByte(int address, int value) { data.put(address, value & 0xFF); return true; }
    }

    public static void main(String[] args) throws Exception {
        Map<String, Object> vectors = MiniJson.object(MiniJson.parse(read(find(
                "tests/fixtures/oracle/conventions_vectors.json", "../tests/fixtures/oracle/conventions_vectors.json"))));
        check("oos-conventions-vectors/1".equals(vectors.get("schema")), "vectors schema");
        SaveFields fields = SaveFields.parse(read(find("Android/app/src/main/assets/oracle/save_fields.json",
                "app/src/main/assets/oracle/save_fields.json")));
        check(fields.fields.size() == 279, "279 shared fields");

        fieldEdits(fields, MiniJson.array(vectors.get("field_edits")));
        fieldReads(fields, MiniJson.array(vectors.get("field_reads")));
        writeFolds(MiniJson.array(vectors.get("write_folds")));
        writeRejects(MiniJson.array(vectors.get("write_rejects")));
        activeSlot(MiniJson.array(vectors.get("active_slot")));
        checksum(MiniJson.array(vectors.get("checksum")));
        artifactIds(MiniJson.array(vectors.get("artifact_ids")));
        unknownSchemaRefused();
        bugCaptureManifest();
        slotLabel();
        System.out.println("ConventionsVectorsTest OK (" + checks + " checks)");
    }

    private static Mem mem(Object before) {
        Mem m = new Mem();
        for (Map.Entry<String, Object> e : MiniJson.object(before).entrySet()) {
            m.data.put(SaveFields.hex(e.getKey()), SaveFields.hex(e.getValue()));
        }
        return m;
    }

    private static void fieldEdits(SaveFields fields, List<Object> cases) {
        for (Object o : cases) {
            Map<String, Object> c = MiniJson.object(o);
            String name = MiniJson.string(c.get("name"), "?");
            Map<String, Object> edit = MiniJson.object(c.get("edit"));
            Mem m = mem(c.get("before"));
            Object value = edit.get("value");
            Object flag = edit.get("flag");
            SaveFields.Edit e = SaveFields.edit(fields.get(MiniJson.string(c.get("key"), "")), m,
                    value instanceof Number ? ((Number) value).intValue() : null,
                    flag instanceof Boolean ? (Boolean) flag : null,
                    Boolean.TRUE.equals(edit.get("toggle")));
            check(e.written && e.companionsWritten, name + ": written");
            for (Map.Entry<String, Object> want : MiniJson.object(c.get("after")).entrySet()) {
                int got = m.readByte(SaveFields.hex(want.getKey()));
                check(got == SaveFields.hex(want.getValue()),
                        name + ": " + want.getKey() + " = " + Integer.toHexString(got) + ", want " + want.getValue());
            }
        }
    }

    private static void fieldReads(SaveFields fields, List<Object> cases) {
        for (Object o : cases) {
            Map<String, Object> c = MiniJson.object(o);
            String name = MiniJson.string(c.get("name"), "?");
            SaveFields.Field f = fields.get(MiniJson.string(c.get("key"), ""));
            Mem m = mem(c.get("before"));
            int value = SaveFields.read(f, m);
            if (c.containsKey("owned")) {
                check(SaveFields.isOwned(f, m) == Boolean.TRUE.equals(c.get("owned")), name + ": owned");
            }
            if (c.containsKey("text")) {
                String text = SaveFields.text(f, value);
                check(text.equals(c.get("text")), name + ": text " + text + ", want " + c.get("text"));
            }
            if (c.containsKey("flag")) {
                check((value != 0) == Boolean.TRUE.equals(c.get("flag")), name + ": flag");
            }
        }
    }

    private static void writeFolds(List<Object> cases) {
        for (Object o : cases) {
            Map<String, Object> c = MiniJson.object(o);
            Mem m = mem(c.get("before"));
            Map<Integer, Integer> out = SaveFields.foldWrites(MiniJson.array(c.get("writes")), m, true);
            Map<String, Object> after = MiniJson.object(c.get("after"));
            check(out.size() == after.size(), c.get("name") + ": touched bytes");
            for (Map.Entry<String, Object> want : after.entrySet()) {
                Integer got = out.get(SaveFields.hex(want.getKey()));
                check(got != null && got == SaveFields.hex(want.getValue()), c.get("name") + ": " + want.getKey());
            }
            // Checkpoints/presets pack the same writes; Progression.resolveBytes must agree.
            int[] packed = new int[MiniJson.array(c.get("writes")).size() * 3];
            int i = 0;
            for (Object w : MiniJson.array(c.get("writes"))) {
                int[] op = CheckpointData.writeOp(MiniJson.object(w), true);
                packed[i++] = op[0];
                packed[i++] = op[1];
                packed[i++] = op[2];
            }
            ProgressionTest.Emu emu = new ProgressionTest.Emu(0x09, 0);
            for (Map.Entry<Integer, Integer> e : m.data.entrySet()) emu.wram.put(e.getKey(), e.getValue());
            try {
                check(Progression.resolveBytes(packed, emu).equals(out), c.get("name") + ": Progression agrees");
            } catch (Progression.Failure f) {
                throw new AssertionError(f.getMessage());
            }
        }
    }

    private static void writeRejects(List<Object> cases) {
        for (Object o : cases) {
            Map<String, Object> c = MiniJson.object(o);
            Map<String, Object> w = MiniJson.object(c.get("write"));
            boolean rejected = false;
            try {
                SaveFields.validateWrite(w, true);
            } catch (IllegalArgumentException expected) {
                rejected = true;
            }
            check(rejected, c.get("name") + ": SaveFields rejects");
            rejected = false;
            try {
                CheckpointData.writeOp(w);
            } catch (IllegalArgumentException expected) {
                rejected = true;
            }
            check(rejected, c.get("name") + ": checkpoint writes reject");
        }
        Map<String, Object> maxMode = MiniJson.object(MiniJson.parse(
                "{\"addr\":\"0x7EF343\",\"value\":\"0x32\",\"mode\":\"max\"}"));
        boolean rejected = false;
        try {
            CheckpointData.writeOp(maxMode);
        } catch (IllegalArgumentException expected) {
            rejected = true;
        }
        check(rejected, "mode only in presets");
    }

    private static void activeSlot(List<Object> cases) {
        for (Object o : cases) {
            Map<String, Object> c = MiniJson.object(o);
            int word = SaveFields.hex(c.get("word"));
            Object slot = c.get("slot");
            int want = slot instanceof Number ? ((Number) slot).intValue() : -1;
            check(SaveFields.activeSlot(word) == want, "active slot " + c.get("word"));
            ProgressionTest.Emu emu = new ProgressionTest.Emu(0x09, 0);
            emu.sram.put(Progression.SRAM_ACTIVE_SLOT, word & 0xFF);
            emu.sram.put(Progression.SRAM_ACTIVE_SLOT + 1, (word >> 8) & 0xFF);
            check(Progression.activeSlot(emu) == want, "Progression active slot " + c.get("word"));
        }
    }

    private static void checksum(List<Object> cases) {
        for (Object o : cases) {
            Map<String, Object> c = MiniJson.object(o);
            byte[] block = new byte[SaveFields.SAVE_SIZE];
            for (Map.Entry<String, Object> e : MiniJson.object(c.get("bytes")).entrySet()) {
                block[SaveFields.hex(e.getKey())] = (byte) SaveFields.hex(e.getValue());
            }
            check(SaveFields.checksumFixup(block) == SaveFields.hex(c.get("fixup")), c.get("name") + ": fixup");
            check(Progression.inverseChecksum(block) == SaveFields.hex(c.get("fixup")), c.get("name") + ": Progression");
        }
    }

    private static void artifactIds(List<Object> cases) {
        for (Object o : cases) {
            Map<String, Object> c = MiniJson.object(o);
            long ms = Instant.parse(MiniJson.string(c.get("utc"), "")).toEpochMilli();
            String id = OracleArtifacts.artifactId(MiniJson.string(c.get("kind"), ""),
                    MiniJson.string(c.get("title"), ""), ms);
            check(id.equals(c.get("id")), "artifact id " + id + ", want " + c.get("id"));
        }
    }

    private static void unknownSchemaRefused() {
        boolean refused = false;
        try {
            SaveFields.parse("{\"schema\":\"oracle-debug-save-fields/9\",\"fields\":[]}");
        } catch (IllegalArgumentException expected) {
            refused = expected.getMessage().contains("this build reads");
        }
        check(refused, "unknown save_fields schema refused");
        check(Inventory.installJson("{\"schema\":\"x\"}") != null && Inventory.installedFields() == null,
                "bad asset keeps the built-in catalog");
    }

    private static void bugCaptureManifest() throws Exception {
        File tmp = Files.createTempDirectory("oos-artifacts").toFile();
        File reports = new File(tmp, "Captures/BugReports");
        File oracle = new File(tmp, "Oracle");
        String sha1 = "0E365616014911F7C6FFDA04D9A0CF718BB204C2";
        MediaCapture.SnapshotHooks hooks = new MediaCapture.SnapshotHooks() {
            public boolean saveScreenshot(File png) { return write(png, new byte[]{(byte) 0x89, 'P', 'N', 'G'}); }
            public boolean saveState(File state) { return write(state, new byte[]{'M', 'S', 'S', 1}); }
            public String statusJson() {
                return "{\"sha1\":\"" + sha1 + "\",\"mode\":7,\"sub\":0,\"indoor\":1,\"area\":0,"
                        + "\"linkX\":4216,\"linkY\":4625,\"health\":68,\"maxHealth\":80}";
            }
            public int readByte(int addr) {
                if (addr == 0x7E00A0) return 0x88;
                if (addr == 0x7E00A1) return 0x00;
                if (addr == Inventory.GAME_STATE) return 2;
                return 0;
            }
            public String romPath() { return "/sdcard/Roms/oos168x.sfc"; }
            public String appVersion() { return "0.1.58"; }
            public String appBuild() { return "1974"; }
            public String deviceName() { return "rg353p"; }
            public String romBuild() { return "b72"; }
        };
        long ms = Instant.parse("2026-12-07T22:15:30.123Z").toEpochMilli();
        MediaCapture.BugSnapshotResult res = MediaCapture.writeBugSnapshot(
                reports, oracle, "oos168x.sfc", "Collision / Layer", "door sticks", hooks, ms, null);
        check(res.ok, "bug snapshot ok: " + res.message);
        File dir = new File(oracle, "bugs/20261207T221530Z-bug-collision-layer");
        check(res.bundleDir.equals(dir), "bundle under Oracle/bugs/<id>: " + res.bundleDir);
        Map<String, Object> m = MiniJson.object(MiniJson.parse(read(new File(dir, "manifest.json"))));
        check("oos-artifact/1".equals(m.get("schema")) && "bug".equals(m.get("kind"))
                && dir.getName().equals(m.get("id")) && "complete".equals(m.get("status")), "manifest header");
        check("2026-12-07T22:15:30.123Z".equals(m.get("created_at")), "created_at UTC with ms");
        check("collision / layer".equalsIgnoreCase(MiniJson.string(m.get("category"), "")), "category kept");
        Map<String, Object> rom = MiniJson.object(m.get("rom"));
        check(sha1.toLowerCase().equals(rom.get("sha1")) && "b72".equals(rom.get("build"))
                && "oos168x.sfc".equals(rom.get("filename")), "rom.sha1 lowercase + build");
        Map<String, Object> source = MiniJson.object(m.get("source"));
        check("mesen-android".equals(source.get("app")) && "0.1.58".equals(source.get("version"))
                && "rg353p".equals(source.get("device")), "source");
        Map<String, Object> game = MiniJson.object(m.get("game"));
        check(((Number) game.get("room")).intValue() == 0x88 && Boolean.TRUE.equals(game.get("indoors"))
                && ((Number) game.get("game_state")).intValue() == 2, "game snake_case keys");
        List<Object> files = MiniJson.array(m.get("files"));
        check(files.size() == 3, "state, screenshot, report listed (no replay): " + files.size());
        for (Object o : files) {
            Map<String, Object> f = MiniJson.object(o);
            File file = new File(dir, MiniJson.string(f.get("name"), ""));
            check(file.isFile() && ((Number) f.get("size")).longValue() == file.length()
                    && OracleArtifacts.sha256(file).equals(f.get("sha256")), "file entry verifies: " + f.get("name"));
        }
        check("state".equals(MiniJson.object(files.get(0)).get("role"))
                && "screenshot".equals(MiniJson.object(files.get(1)).get("role"))
                && "report".equals(MiniJson.object(files.get(2)).get("role")), "roles");
        check(PlaySession.feedbackFile(reports).isFile(), "feedback still beside legacy reports");

        MediaCapture.BugSnapshotResult second = MediaCapture.writeBugSnapshot(
                reports, oracle, "oos168x.sfc", "Collision / Layer", "", hooks, ms, null);
        check(second.bundleDir.getName().equals("20261207T221530Z-bug-collision-layer-2"), "collision suffix -2");
        List<MediaCapture.CaptureItem> recent = MediaCapture.listRecent(MediaCapture.capturesRoot(tmp, null), oracle, 10);
        check(recent.size() == 2 && recent.get(0).kind == MediaCapture.Kind.BUG_SNAPSHOT, "Oracle bugs listed");
    }

    private static void slotLabel() throws Exception {
        File tmp = Files.createTempDirectory("oos-label").toFile();
        File state = new File(tmp, "oos168x_1.mss");
        write(state, new byte[]{1});
        String label = SaveStateSlots.locationLabel(1, 0x88, 0, "");
        check("Room $0088".equals(label), "indoor label");
        check(SaveStateSlots.writeLabel(state, label), "label written");
        check("Room $0088".equals(SaveStateSlots.inspect(1, state.getPath()).label), "label read back");
        check("Area $1E · Ranch".equals(SaveStateSlots.locationLabel(0, 0, 0x1E, "Ranch")), "outdoor label");
        check(SaveStateSlots.writeLabel(state, "") && !new File(state.getPath() + ".label").exists(),
                "empty label deletes the sidecar");
    }

    private static boolean write(File f, byte[] bytes) {
        try {
            Files.write(f.toPath(), bytes);
            return true;
        } catch (Exception e) {
            return false;
        }
    }

    private static File find(String... paths) {
        for (String p : paths) {
            File f = new File(p);
            if (f.isFile()) return f;
        }
        throw new AssertionError("not found: " + String.join(", ", paths));
    }

    private static String read(File f) throws Exception {
        return new String(Files.readAllBytes(f.toPath()), StandardCharsets.UTF_8);
    }

    private static void check(boolean ok, String message) {
        checks++;
        if (!ok) throw new AssertionError(message);
    }
}
