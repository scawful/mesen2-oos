package ca.mesen.oos;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;

/**
 * Story checkpoints for the Progression page. Mirrors the desktop
 * oracle_cheats apply_checkpoint rule: resolve the 'after' chain oldest first,
 * write the bytes to WRAM, copy $7EF000-$7EF4FF to the active SRAM slot (main +
 * mirror + inverse checksum), then warp. Bytes no checkpoint names keep their
 * current values. Data comes from CheckpointData (bundled checkpoints.json).
 */
public final class Progression {
    public enum Kind { ENTRANCE, AREA }

    public static final class Checkpoint {
        public final String id;
        public final String label;
        public final int beat;
        public final Kind kind;
        public final int target;
        /** ENTRANCE only: a house entrance whose exit comes from the cache. */
        final boolean cacheExit;
        /** Area to warp to (AREA target, or the house area for a cache entrance); -1 if none. */
        final int area;
        final int viaRoom;
        /** AREA only: entrance to reload through first; -1 for ENTRANCE. */
        final int primeEntrance;
        /** ENTRANCE only: room the entrance leads to; -1 if unknown. */
        final int room;
        final int[] expectModules;
        final int expectRoom;
        final int expectArea;
        final String[] chain;
        /** Triples: addr, op (0 value, 1 set_bits, 2 clear_bits, 3 value-if-higher), operand. */
        final int[] writes;
        /** ENTRANCE only: location.room, a dungeon room to fall into after the entrance; -1 if none. */
        final int fallRoom;

        Checkpoint(String id, String label, int beat, Kind kind, int target, boolean cacheExit,
                   int area, int viaRoom, int primeEntrance, int room,
                   int[] expectModules, int expectRoom, int expectArea,
                   String[] chain, int[] writes) {
            this(id, label, beat, kind, target, cacheExit, area, viaRoom, primeEntrance, room,
                    expectModules, expectRoom, expectArea, chain, writes, -1);
        }

        Checkpoint(String id, String label, int beat, Kind kind, int target, boolean cacheExit,
                   int area, int viaRoom, int primeEntrance, int room,
                   int[] expectModules, int expectRoom, int expectArea,
                   String[] chain, int[] writes, int fallRoom) {
            this.id = id;
            this.label = label;
            this.beat = beat;
            this.kind = kind;
            this.target = target;
            this.cacheExit = cacheExit;
            this.area = area;
            this.viaRoom = viaRoom;
            this.primeEntrance = primeEntrance;
            this.room = room;
            this.expectModules = expectModules;
            this.expectRoom = expectRoom;
            this.expectArea = expectArea;
            this.chain = chain;
            this.writes = writes;
            this.fallRoom = fallRoom;
        }

        public String rowLabel() {
            return beat < 0 ? label : String.format(Locale.ROOT, "%d · %s", beat, label);
        }
    }

    /** Emulator access. LIVE uses MesenNative; tests use a fake. */
    public interface Host {
        int readByte(int addr);
        boolean writeByte(int addr, int value);
        int readSram(int offset);
        boolean writeSram(int offset, int value);
        void pause();
        void resume();
        /** True when the emulator is already paused (the pause menu is open). */
        default boolean isPaused() { return false; }
        /** True when the host can actively reset and pulse Start/A/B for auto-recovery. */
        default boolean supportsRecoveryControls() { return false; }
        /** Power-cycles / resets the SNES console cleanly. */
        default void reset() {}
        /** Pulses a virtual SNES button (BTN_START / BTN_A / BTN_B) for {@code holdMs}. */
        default void pulseButton(int buttonId, long holdMs) {}
        long nowMs();
        void sleepMs(long ms);
    }

    static final int MODULE = 0x7E0010;
    static final int SUBMODULE = 0x7E0011;
    static final int SNES_FRAME = 0x7E001A;
    static final int INDOORS = 0x7E001B;
    static final int MAX_VALID_MODULE = 0x1B;
    static final int BTN_START = 1;
    static final int BTN_A = 2;
    static final int BTN_B = 3;
    static final int SAFE_INDOOR_ENTRANCE = 0x01;
    static final int BRIGHTNESS = 0x7E0013;
    static final int FALL_STATE = 0x7E005C;
    static final int LINK_STATE = 0x7E005D;
    static final int AREA = 0x7E008A;
    static final int HDMA_ENABLE = 0x7E009B;
    static final int ROOM = 0x7E00A0;
    static final int PREV_ROOM = 0x7E00A2;
    static final int SUBSUB = 0x7E00B0;
    static final int CONTINUE_FLAG = 0x7E010A;
    static final int NEXT_MODULE = 0x7E010C;
    static final int ENTRANCE = 0x7E010E;
    static final int RESPAWN_FLAG = 0x7E04AA;
    static final int WORLD_FLAG = 0x7E0FFF;
    static final int SAVED_WORLD = 0x7EF3CA;
    static final int FOLLOWER = 0x7EF3CC;
    static final int GAME_STATE = 0x7EF3C5;
    static final int CRYSTALS = 0x7EF37A;
    static final int SPAWN_FOLLOWER = 0x02;
    static final int SUBMODE_FALL = 0x15;
    static final int MAX_ROOM_ID = 0x127;

    static final int MOD_DUNGEON = 0x07;
    static final int MOD_OVERWORLD = 0x09;
    static final int MOD_SPECIAL = 0x0B;
    static final int MOD_MESSAGE = 0x0E;

    static final int SAVE_START = 0x7EF000;
    static final int SAVE_SIZE = 0x500;
    static final int SRAM_MIRROR = 0xF00;
    static final int SRAM_ACTIVE_SLOT = 0x1FFE;
    static final int CHECKSUM_OFFSET = 0x4FE;

    static final long WAIT_TIMEOUT_MS = 15000;
    static final long WAIT_SETTLE_MS = 300;
    static final long WAIT_POLL_MS = 50;
    static final long ENSURE_PLAYABLE_TIMEOUT_MS = 12000;
    static final long NMI_CHECK_MS = 180;
    static final long BUTTON_HOLD_MS = 85;
    static final long FILE_SELECT_STUCK_MS = 4500;

    private Progression() {}

    static final class Failure extends Exception {
        Failure(String message) { super(message); }
    }

    static boolean isPlayModule(int module) {
        return module == MOD_DUNGEON || module == MOD_OVERWORLD || module == MOD_SPECIAL;
    }

    /** Null when Link is in normal play; otherwise the reason to refuse. */
    static String idleProblem(Host host) {
        int module = host.readByte(MODULE);
        int sub = host.readByte(SUBMODULE);
        if (module < 0 || sub < 0) return "Could not read the game state";
        if (!isPlayModule(module) || sub != 0) {
            return String.format(Locale.ROOT,
                    "Resume normal play first (module $%02X sub $%02X)", module, sub);
        }
        return null;
    }

    private static boolean isNmiFrozen(Host host) {
        int f0 = host.readByte(SNES_FRAME);
        if (f0 < 0) {
            return false;
        }
        host.sleepMs(NMI_CHECK_MS);
        int f1 = host.readByte(SNES_FRAME);
        return f1 >= 0 && f1 == f0;
    }

    /**
     * Brings the SNES into settled normal gameplay ({@code module $07/$09/$0B, sub $00})
     * before applying a warp or checkpoint.
     *
     * <p>When {@link Host#supportsRecoveryControls()} is true:
     * <ul>
     *   <li>Frozen NMI ({@code $7E001A}) or crash module ({@code > 0x1B}): resets the console first.</li>
     *   <li>Title / Attract / File Select ({@code $00..$05}): pulses Start/A to enter File 1.</li>
     *   <li>Item Subscreen / Dialogue ({@code $0E}): pulses Start/B to return to play.</li>
     *   <li>Mid-transition ({@code sub != 0} or transition module): waits cleanly for settle.</li>
     * </ul>
     */
    static String ensurePlayable(Host host) {
        if (host.isPaused()) {
            host.resume();
        }
        int module = host.readByte(MODULE);
        int sub = host.readByte(SUBMODULE);
        if (module < 0 || sub < 0) {
            return "Could not read the game state";
        }
        if (!host.supportsRecoveryControls()) {
            return idleProblem(host);
        }

        boolean needsReset = module > MAX_VALID_MODULE || isNmiFrozen(host);
        if (needsReset) {
            host.reset();
            host.sleepMs(400);
        }

        long deadline = host.nowMs() + ENSURE_PLAYABLE_TIMEOUT_MS;
        long fileSelectSince = -1L;
        int pulseStep = 0;

        while (host.nowMs() < deadline) {
            module = host.readByte(MODULE);
            sub = host.readByte(SUBMODULE);
            if (module < 0 || sub < 0) {
                return "Could not read the game state";
            }
            if (isPlayModule(module) && sub == 0) {
                host.sleepMs(WAIT_SETTLE_MS);
                int m2 = host.readByte(MODULE);
                int s2 = host.readByte(SUBMODULE);
                if (isPlayModule(m2) && s2 == 0) {
                    return null;
                }
                continue;
            }
            if (module > MAX_VALID_MODULE) {
                host.reset();
                host.sleepMs(400);
                fileSelectSince = -1L;
                continue;
            }
            if (module <= 0x05) {
                if (module == 0x01) {
                    if (fileSelectSince < 0L) {
                        fileSelectSince = host.nowMs();
                    } else if (host.nowMs() - fileSelectSince >= FILE_SELECT_STUCK_MS) {
                        return "Create a save file in Slot 1 first (File Select empty)";
                    }
                } else {
                    fileSelectSince = -1L;
                }
                int btn = (pulseStep % 2 == 0) ? BTN_START : BTN_A;
                pulseStep++;
                host.pulseButton(btn, BUTTON_HOLD_MS);
                host.sleepMs(250);
                continue;
            }
            fileSelectSince = -1L;
            if (module == MOD_MESSAGE) {
                int btn = (pulseStep % 2 == 0) ? BTN_START : BTN_B;
                pulseStep++;
                host.pulseButton(btn, BUTTON_HOLD_MS);
                host.sleepMs(200);
                continue;
            }
            // Mid-transition or non-zero submodule: let the engine finish settling.
            host.sleepMs(WAIT_POLL_MS);
        }
        return idleProblem(host);
    }

    /** Final byte per address after applying a checkpoint's writes to current values. */
    static Map<Integer, Integer> resolveBytes(Checkpoint cp, Host host) throws Failure {
        return resolveBytes(cp.writes, host);
    }

    /** Final byte per address after applying packed {addr, op, operand} triples. */
    static Map<Integer, Integer> resolveBytes(int[] writes, Host host) throws Failure {
        Map<Integer, Integer> expected = new LinkedHashMap<>();
        for (int i = 0; i + 2 < writes.length; i += 3) {
            int addr = writes[i];
            int op = writes[i + 1];
            int operand = writes[i + 2] & 0xFF;
            Integer known = expected.get(addr);
            int current = known != null ? known : host.readByte(addr);
            if (current < 0) throw new Failure(String.format(Locale.ROOT, "Could not read $%06X", addr));
            int next;
            switch (op) {
                case 0: next = operand; break;
                case 1: next = (current | operand) & 0xFF; break;
                case 2: next = current & ~operand & 0xFF; break;
                case 3: next = Math.max(current, operand); break; // preset mode "max"
                default: throw new Failure("Bad write op " + op);
            }
            expected.put(addr, next);
        }
        return expected;
    }

    /**
     * Write WRAM bytes in-place and sync SRAM (active slot + mirror + checksum).
     * Pauses for the writes so no frame sees half a preset; an emulator that was
     * already paused (the pause menu) stays paused.
     */
    static String applyWrites(String label, int[] writes, Host host) {
        try {
            String idle = idleProblem(host);
            if (idle != null) return idle;
            requireActiveSlot(host); // refuse before writing anything
            Map<Integer, Integer> expected = resolveBytes(writes, host);
            boolean wasPaused = host.isPaused();
            if (!wasPaused) host.pause();
            int slot;
            try {
                for (Map.Entry<Integer, Integer> e : expected.entrySet()) {
                    if (!host.writeByte(e.getKey(), e.getValue())) {
                        throw new Failure(String.format(Locale.ROOT, "Write failed at $%06X", e.getKey()));
                    }
                }
                slot = syncSram(host);
            } finally {
                if (!wasPaused) host.resume();
            }
            return String.format(Locale.ROOT, "Applied %s (WRAM + slot %d SRAM)", label, slot);
        } catch (Failure f) {
            return "Preset " + label + " failed: " + f.getMessage();
        }
    }

    /** Raw $701FFE word, or -1 when unreadable. */
    static int activeSlotWord(Host host) {
        int lo = host.readSram(SRAM_ACTIVE_SLOT);
        int hi = host.readSram(SRAM_ACTIVE_SLOT + 1);
        return lo < 0 || hi < 0 ? -1 : lo | (hi << 8);
    }

    /** Save slot 1..3 from $701FFE (2/4/6), or -1 when it names no slot (shared rule §3.4). */
    static int activeSlot(Host host) {
        int word = activeSlotWord(host);
        return word < 0 ? -1 : SaveFields.activeSlot(word);
    }

    static int requireActiveSlot(Host host) throws Failure {
        int slot = activeSlot(host);
        if (slot < 0) {
            int word = activeSlotWord(host);
            throw new Failure(word < 0
                    ? "Could not read $701FFE; SRAM not written"
                    : String.format(Locale.ROOT,
                            "$701FFE = $%04X is not a save slot (load a save file first); SRAM not written", word));
        }
        return slot;
    }

    /** Inverse checksum the game expects at +$4FE: 0x5A5A minus the word sum of 0..$4FD. */
    static int inverseChecksum(byte[] block) {
        return SaveFields.checksumFixup(block);
    }

    /** Copy the WRAM save block to the active slot (main + mirror). Returns the slot. */
    static int syncSram(Host host) throws Failure {
        int slot = requireActiveSlot(host); // refuse before touching anything
        byte[] block = new byte[SAVE_SIZE];
        for (int i = 0; i < SAVE_SIZE; i++) {
            int b = host.readByte(SAVE_START + i);
            if (b < 0) throw new Failure(String.format(Locale.ROOT, "Could not read $%06X", SAVE_START + i));
            block[i] = (byte) b;
        }
        int inverse = inverseChecksum(block);
        block[CHECKSUM_OFFSET] = (byte) (inverse & 0xFF);
        block[CHECKSUM_OFFSET + 1] = (byte) (inverse >> 8);
        if (!host.writeByte(SAVE_START + CHECKSUM_OFFSET, inverse & 0xFF)
                || !host.writeByte(SAVE_START + CHECKSUM_OFFSET + 1, inverse >> 8)) {
            throw new Failure("Checksum write failed");
        }
        int base = (slot - 1) * SAVE_SIZE;
        for (int start : new int[]{base, base + SRAM_MIRROR}) {
            for (int i = 0; i < SAVE_SIZE; i++) {
                if (!host.writeSram(start + i, block[i] & 0xFF)) {
                    throw new Failure(String.format(Locale.ROOT, "SRAM write failed at $%04X", start + i));
                }
            }
        }
        return slot;
    }

    /** Write a batch while paused so no frame sees half of it. */
    static void poke(Host host, int... pairs) throws Failure {
        host.pause();
        try {
            for (int i = 0; i + 1 < pairs.length; i += 2) {
                if (!host.writeByte(pairs[i], pairs[i + 1])) {
                    throw new Failure(String.format(Locale.ROOT, "Write failed at $%06X", pairs[i]));
                }
            }
        } finally {
            host.resume();
        }
    }

    static boolean landed(Host host, int[] modules) {
        int module = host.readByte(MODULE);
        int sub = host.readByte(SUBMODULE);
        if (module < 0 || sub < 0) return false;
        boolean wanted = false;
        for (int m : modules) wanted |= m == module;
        return wanted && (sub == 0 || !isPlayModule(module));
    }

    static boolean waitPlay(Host host, int... modules) {
        long deadline = host.nowMs() + WAIT_TIMEOUT_MS;
        while (host.nowMs() < deadline) {
            if (landed(host, modules)) {
                host.sleepMs(WAIT_SETTLE_MS);
                if (landed(host, modules)) return true;
            }
            host.sleepMs(WAIT_POLL_MS);
        }
        return false;
    }

    static String describe(Host host) {
        int lo = host.readByte(ROOM);
        int hi = host.readByte(ROOM + 1);
        return String.format(Locale.ROOT, "module $%02X sub $%02X room $%04X area $%02X",
                host.readByte(MODULE), host.readByte(SUBMODULE),
                (lo < 0 ? 0 : lo) | ((hi < 0 ? 0 : hi) << 8), host.readByte(AREA));
    }

    static void doorWarp(Host host, int eid) throws Failure {
        poke(host, ENTRANCE, eid, ENTRANCE + 1, 0, CONTINUE_FLAG, 0, RESPAWN_FLAG, 0,
                0x7E004D, 0, 0x7E0046, 0, NEXT_MODULE, 0x06, SUBMODULE, 0, SUBSUB, 0, MODULE, 0x0F);
    }

    static void reloadWarp(Host host, int eid) throws Failure {
        poke(host, ENTRANCE, eid, ENTRANCE + 1, 0, CONTINUE_FLAG, 1, RESPAWN_FLAG, 0,
                INDOORS, 1, SUBMODULE, 0, SUBSUB, 0, MODULE, 0x05);
    }

    static void areaWarp(Host host, int viaRoom) throws Failure {
        poke(host, ROOM, viaRoom & 0xFF, ROOM + 1, (viaRoom >> 8) & 0xFF, CONTINUE_FLAG, 0,
                RESPAWN_FLAG, 0, BRIGHTNESS, 0x80, HDMA_ENABLE, 0, SUBMODULE, 0, SUBSUB, 0, MODULE, 0x08);
    }

    static void fall(Host host, int roomId) throws Failure {
        int prevLo = host.readByte(ROOM);
        poke(host, FALL_STATE, 0x20, LINK_STATE, 0x01,
                PREV_ROOM, prevLo < 0 ? 0 : prevLo,
                ROOM + 1, (roomId >> 8) & 0xFF,
                ROOM, roomId & 0xFF,
                SUBMODULE, SUBMODE_FALL);
    }

    static void requireNoSpawnFollower(Host host) throws Failure {
        if (host.readByte(FOLLOWER) == SPAWN_FOLLOWER) {
            throw new Failure("Follower $02 makes the entrance load the spawn point; clear it first");
        }
    }

    private static void executeWarp(Checkpoint cp, Host host, List<String> steps) throws Failure {
        int[] expectMods = cp.expectModules.length > 0 ? cp.expectModules : new int[]{MOD_DUNGEON};
        if (cp.kind == Kind.ENTRANCE) {
            int module = host.readByte(MODULE);
            boolean outdoors = module == MOD_OVERWORLD && host.readByte(INDOORS) == 0;
            String method;
            if (outdoors) {
                method = "door";
            } else if (cp.cacheExit && cp.viaRoom >= 0) {
                areaWarp(host, cp.viaRoom);
                if (!waitPlay(host, MOD_OVERWORLD, MOD_SPECIAL)) {
                    throw new Failure("House area step did not finish; " + describe(host));
                }
                method = host.readByte(MODULE) == MOD_OVERWORLD ? "door" : "reload";
                steps.add(String.format(Locale.ROOT, "area $%02X", cp.area));
            } else {
                method = "reload";
            }
            if (method.equals("door")) doorWarp(host, cp.target);
            else reloadWarp(host, cp.target);
            steps.add(String.format(Locale.ROOT, "entrance $%02X %s", cp.target, method));
            if (!waitPlay(host, concat(expectMods, MOD_MESSAGE))) {
                throw new Failure("Warp did not finish; " + describe(host));
            }
            if (cp.fallRoom >= 0) {
                // location.room: drop into that room of the dungeon just entered (desktop
                // OracleCheats.cs FallToRoom; shared conventions §3.4 rule 5).
                fall(host, cp.fallRoom);
                if (!waitPlay(host, MOD_DUNGEON, MOD_MESSAGE)) {
                    throw new Failure(String.format(Locale.ROOT,
                            "Fall to room $%03X did not finish; %s", cp.fallRoom, describe(host)));
                }
                steps.add(String.format(Locale.ROOT, "fell to room $%03X", cp.fallRoom));
            }
        } else {
            // Module08 keeps the previous HUD and follower graphics; a full
            // entrance reload first rebuilds both, then the area warp follows.
            reloadWarp(host, cp.primeEntrance);
            if (!waitPlay(host, MOD_DUNGEON, MOD_MESSAGE)) {
                throw new Failure("Reload step did not finish; " + describe(host));
            }
            steps.add(String.format(Locale.ROOT, "reload $%02X", cp.primeEntrance));
            areaWarp(host, cp.viaRoom);
            if (!waitPlay(host, MOD_OVERWORLD, MOD_SPECIAL, MOD_MESSAGE)) {
                throw new Failure("Area warp did not finish; " + describe(host));
            }
            steps.add(String.format(Locale.ROOT, "area $%02X", cp.target));
        }
    }

    /** Applies one checkpoint end to end. Blocks for the warp; run off the UI thread. */
    static String apply(Checkpoint cp, Host host) {
        List<String> steps = new ArrayList<>();
        try {
            String idle = ensurePlayable(host);
            if (idle != null) return idle;
            requireActiveSlot(host); // refuse before writing anything
            Map<Integer, Integer> expected = resolveBytes(cp, host);
            int slot;
            host.pause();
            try {
                for (Map.Entry<Integer, Integer> e : expected.entrySet()) {
                    if (!host.writeByte(e.getKey(), e.getValue())) {
                        throw new Failure(String.format(Locale.ROOT, "Write failed at $%06X", e.getKey()));
                    }
                }
                slot = syncSram(host);
            } finally {
                host.resume();
            }
            steps.add("slot " + slot);
            requireNoSpawnFollower(host);
            executeWarp(cp, host, steps);
            String problem = verify(cp, host, expected);
            String summary = cp.id + ": " + String.join(", ", steps);
            return problem == null ? "Checkpoint " + summary : "Checkpoint " + summary + " · CHECK: " + problem;
        } catch (Failure f) {
            String done = steps.isEmpty() ? "" : " (done: " + String.join(", ", steps) + ")";
            return "Checkpoint " + cp.id + " failed: " + f.getMessage() + done;
        }
    }

    /**
     * Warps to an entrance or overworld area from warps.json without overwriting
     * the SRAM save block. Only updates world flags ($7EF3CA/$7E0FFF) when crossing worlds.
     */
    public static String warpOnly(Checkpoint target, Host host) {
        if (target == null) return "No warp target selected";
        List<String> steps = new ArrayList<>();
        try {
            String idle = ensurePlayable(host);
            if (idle != null) return idle;
            requireNoSpawnFollower(host);
            if (target.area >= 0 && target.area < 0x80) {
                int wantWorld = (target.area & 0x40) != 0 ? 0x40 : 0;
                int curWorld = host.readByte(SAVED_WORLD);
                if (curWorld >= 0 && curWorld != wantWorld) {
                    // $7EF3CA is in the save block: keep SRAM (and its checksum) in step,
                    // or a reload lands Link in the old world with a stale block.
                    requireActiveSlot(host);
                    host.pause();
                    try {
                        poke(host, SAVED_WORLD, wantWorld, WORLD_FLAG, wantWorld);
                        syncSram(host);
                    } finally {
                        host.resume();
                    }
                    steps.add("world " + (wantWorld != 0 ? "abyss" : "kalyxo"));
                }
            }
            executeWarp(target, host, steps);
            String problem = verify(target, host, new LinkedHashMap<>());
            String summary = target.label + ": " + String.join(", ", steps);
            return problem == null ? "Warped " + summary : "Warped " + summary + " · CHECK: " + problem;
        } catch (Failure f) {
            String done = steps.isEmpty() ? "" : " (done: " + String.join(", ", steps) + ")";
            return "Warp " + target.label + " failed: " + f.getMessage() + done;
        }
    }

    /** Drops Link into dungeon/interior room ID $0000-$0127 via Module $07 Submode $15. */
    public static String fallToRoom(int roomId, Host host) {
        return fallToRoom(roomId, SAFE_INDOOR_ENTRANCE, host);
    }

    /**
     * Drops Link into dungeon/interior room ID $0000-$0127 from anywhere (overworld, title,
     * subscreen, or dungeon). If currently outside Module $07, enters an interior entrance
     * first so the SNES room-fall handler always succeeds cleanly.
     */
    public static String fallToRoom(int roomId, int primeEntrance, Host host) {
        if (roomId < 0 || roomId > MAX_ROOM_ID) {
            return String.format(Locale.ROOT, "Room $%04X out of range ($0000-$0127)", roomId);
        }
        try {
            String idle = ensurePlayable(host);
            if (idle != null) return idle;
            if (host.readByte(MODULE) != MOD_DUNGEON) {
                int entry = primeEntrance >= 0 ? primeEntrance : SAFE_INDOOR_ENTRANCE;
                reloadWarp(host, entry);
                if (!waitPlay(host, MOD_DUNGEON, MOD_MESSAGE)) {
                    throw new Failure(String.format(Locale.ROOT,
                            "Could not enter interior $%02X before room fall; %s", entry, describe(host)));
                }
                if (host.readByte(MODULE) == MOD_MESSAGE && host.supportsRecoveryControls()) {
                    String ready = ensurePlayable(host);
                    if (ready != null) {
                        throw new Failure(ready);
                    }
                }
            }
            fall(host, roomId);
            if (!waitPlay(host, MOD_DUNGEON, MOD_MESSAGE)) {
                throw new Failure("Room fall did not finish; " + describe(host));
            }
            return String.format(Locale.ROOT, "Fell into room $%04X", roomId);
        } catch (Failure f) {
            return String.format(Locale.ROOT, "Room $%04X fall failed: %s", roomId, f.getMessage());
        }
    }

    /** Null when the landing matches checkpoints.json 'expect'; else the first mismatch. */
    static String verify(Checkpoint cp, Host host, Map<Integer, Integer> expected) {
        int module = host.readByte(MODULE);
        boolean cutscene = !isPlayModule(module) && module != MOD_MESSAGE;
        boolean indoors = host.readByte(INDOORS) != 0;
        if (cp.expectModules.length > 0) {
            boolean ok = false;
            for (int m : cp.expectModules) ok |= m == module;
            if (!ok) return String.format(Locale.ROOT, "module $%02X not expected", module);
        }
        if (cp.expectRoom >= 0 && indoors && !cutscene) {
            int room = host.readByte(ROOM) | (host.readByte(ROOM + 1) << 8);
            if (room != cp.expectRoom) {
                return String.format(Locale.ROOT, "room $%04X != $%04X", room, cp.expectRoom);
            }
        }
        if (cp.expectArea >= 0 && !indoors && !cutscene) {
            int area = host.readByte(AREA);
            if (area != cp.expectArea) {
                return String.format(Locale.ROOT, "area $%02X != $%02X", area, cp.expectArea);
            }
        }
        for (int addr : new int[]{GAME_STATE, CRYSTALS}) {
            Integer want = expected.get(addr);
            if (want != null && host.readByte(addr) != want) {
                return String.format(Locale.ROOT, "$%06X = $%02X, expected $%02X",
                        addr, host.readByte(addr), want);
            }
        }
        return null;
    }

    private static int[] concat(int[] a, int extra) {
        int[] out = Arrays.copyOf(a, a.length + 1);
        out[a.length] = extra;
        return out;
    }

    static final Host LIVE = new Host() {
        public int readByte(int addr) { return MesenNative.readByte(addr); }
        public boolean writeByte(int addr, int value) { return MesenNative.writeByte(addr, value); }
        public int readSram(int offset) { return MesenNative.readSram(offset); }
        public boolean writeSram(int offset, int value) { return MesenNative.writeSram(offset, value); }
        public void pause() { MesenNative.pauseEmu(); }
        public void resume() { MesenNative.resumeEmu(); }
        public boolean isPaused() {
            return MediaCapture.boolField(MediaCapture.parseObjectSafe(MesenNative.statusJson(false)), "paused", false);
        }
        public boolean supportsRecoveryControls() { return true; }
        public void reset() { MesenNative.resetEmu(); }
        public void pulseButton(int buttonId, long holdMs) {
            if (!MesenNative.setVirtualButton(buttonId, true)) {
                return;
            }
            try {
                sleepMs(holdMs);
            } finally {
                MesenNative.setVirtualButton(buttonId, false);
            }
        }
        public long nowMs() { return System.currentTimeMillis(); }
        public void sleepMs(long ms) {
            try {
                Thread.sleep(ms);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            }
        }
    };
}
