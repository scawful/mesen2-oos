package ca.mesen.oos;

import java.util.ArrayList;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;

/**
 * Shared save fields (assets/oracle/save_fields.json, copied from Oracle Data/debug) and the
 * shared write rules of docs/oracle_shared_conventions.md section 3.4. Java port of
 * tools/oos_client/mesen2_client_lib/oracle_data.py; both must pass
 * tests/fixtures/oracle/conventions_vectors.json (Android/tests/ConventionsVectorsTest.java).
 * Pure Java so host tests run without org.json.
 */
final class SaveFields {
    static final String ASSET = "oracle/save_fields.json";
    static final String SCHEMA = "oracle-debug-save-fields/1";
    static final String[] WRITE_OPS = {"value", "set_bits", "clear_bits"};
    static final int OP_VALUE = 0;
    static final int OP_SET_BITS = 1;
    static final int OP_CLEAR_BITS = 2;
    static final int SAVE_SIZE = 0x500;
    static final int CHECKSUM_FIXUP = 0x4FE;
    static final int CHECKSUM_TARGET = 0x5A5A;

    /** Byte access; Inventory.Memory extends this. readByte returns -1 when unreadable. */
    interface Mem {
        int readByte(int address);
        boolean writeByte(int address, int value);
    }

    static final class Also {
        final String when;
        final String op;
        final int addr;
        final int value;
        final int ifEquals;   // -1 when absent
        final int[] table;    // lookup only

        Also(String when, String op, int addr, int value, int ifEquals, int[] table) {
            this.when = when;
            this.op = op;
            this.addr = addr;
            this.value = value;
            this.ifEquals = ifEquals;
            this.table = table;
        }
    }

    static final class Field {
        final String key;
        final String tab;      // tab key: items | songs | dungeons | story
        final String label;
        final String kind;     // value | word | bits | flag | song | action
        final int addr;        // -1 for actions
        final int mask;
        final int max;
        final int step;
        final int threshold;
        final String[] names;  // null when absent
        final boolean owned;
        final int[] toggle;    // {off, on} or null
        final String action;   // action id or null
        final List<Also> also;

        Field(String key, String tab, String label, String kind, int addr, int mask, int max, int step,
              int threshold, String[] names, boolean owned, int[] toggle, String action, List<Also> also) {
            this.key = key;
            this.tab = tab;
            this.label = label;
            this.kind = kind;
            this.addr = addr;
            this.mask = mask;
            this.max = max;
            this.step = step;
            this.threshold = threshold;
            this.names = names;
            this.owned = owned;
            this.toggle = toggle;
            this.action = action;
            this.also = also;
        }

        /** A field with no companion writes (the built-in Inventory fallback rows). */
        static Field plain(String key, String tab, String label, String kind, int addr, int mask, int max,
                           int step, int threshold, String[] names) {
            return new Field(key, tab, label, kind, addr, mask, max, step, threshold, names,
                    false, null, null, Collections.<Also>emptyList());
        }
    }

    /** What one edit did. value is the field read back (0/1 for flag/song), -1 if unreadable. */
    static final class Edit {
        final boolean written;
        final boolean companionsWritten;
        final int value;

        Edit(boolean written, boolean companionsWritten, int value) {
            this.written = written;
            this.companionsWritten = companionsWritten;
            this.value = value;
        }
    }

    final List<Field> fields;
    final Map<String, Field> byKey;
    /** tab key -> label, in file order. */
    final Map<String, String> tabs;

    private SaveFields(List<Field> fields, Map<String, String> tabs) {
        this.fields = Collections.unmodifiableList(fields);
        Map<String, Field> index = new LinkedHashMap<>();
        for (Field f : fields) index.put(f.key, f);
        this.byKey = Collections.unmodifiableMap(index);
        this.tabs = Collections.unmodifiableMap(tabs);
    }

    Field get(String key) {
        Field f = byKey.get(key);
        if (f == null) throw new IllegalArgumentException("unknown save field " + key);
        return f;
    }

    /** First non-action field at addr (and mask, for flags; pass 0 to ignore the mask). */
    Field at(int addr, int mask) {
        for (Field f : fields) {
            if (f.addr == addr && !"action".equals(f.kind) && (mask == 0 || f.mask == mask)) return f;
        }
        return null;
    }

    /** Throws IllegalArgumentException on bad JSON or an unknown schema. */
    static SaveFields parse(String json) {
        Map<String, Object> root = MiniJson.object(MiniJson.parse(json));
        Object schema = root.get("schema");
        if (!SCHEMA.equals(schema)) {
            throw new IllegalArgumentException("save_fields schema " + schema + ", this build reads " + SCHEMA);
        }
        Map<String, String> tabs = new LinkedHashMap<>();
        for (Object t : MiniJson.array(root.get("tabs"))) {
            Map<String, Object> tab = MiniJson.object(t);
            tabs.put(MiniJson.string(tab.get("key"), ""), MiniJson.string(tab.get("label"), ""));
        }
        List<Field> fields = new ArrayList<>();
        for (Object o : MiniJson.array(root.get("fields"))) {
            Map<String, Object> f = MiniJson.object(o);
            String kind = MiniJson.string(f.get("kind"), "");
            String[] names = null;
            if (f.get("names") instanceof List) {
                List<Object> raw = MiniJson.array(f.get("names"));
                names = new String[raw.size()];
                for (int i = 0; i < names.length; i++) names[i] = MiniJson.string(raw.get(i), "");
            }
            int[] toggle = null;
            if (f.get("toggle") instanceof List) {
                List<Object> raw = MiniJson.array(f.get("toggle"));
                toggle = new int[]{hex(raw.get(0)), hex(raw.get(raw.size() - 1))};
            }
            List<Also> also = new ArrayList<>();
            for (Object a : MiniJson.array(f.get("also"))) {
                Map<String, Object> m = MiniJson.object(a);
                int[] table = null;
                if (m.get("table") instanceof List) {
                    List<Object> raw = MiniJson.array(m.get("table"));
                    table = new int[raw.size()];
                    for (int i = 0; i < table.length; i++) table[i] = hex(raw.get(i));
                }
                also.add(new Also(MiniJson.string(m.get("when"), ""), MiniJson.string(m.get("op"), ""),
                        hex(m.get("addr")), m.containsKey("value") ? hex(m.get("value")) : 0,
                        m.containsKey("if_equals") ? hex(m.get("if_equals")) : -1, table));
            }
            fields.add(new Field(
                    MiniJson.string(f.get("key"), ""), MiniJson.string(f.get("tab"), ""),
                    MiniJson.string(f.get("label"), ""), kind,
                    f.containsKey("addr") ? hex(f.get("addr")) : -1,
                    f.containsKey("mask") ? hex(f.get("mask")) : 0,
                    f.get("max") instanceof Number ? ((Number) f.get("max")).intValue() : 0xFF,
                    f.get("step") instanceof Number ? ((Number) f.get("step")).intValue() : 1,
                    f.get("threshold") instanceof Number ? ((Number) f.get("threshold")).intValue() : 0,
                    names, Boolean.TRUE.equals(f.get("owned")), toggle,
                    f.containsKey("action") ? MiniJson.string(f.get("action"), "") : null,
                    Collections.unmodifiableList(also)));
        }
        return new SaveFields(fields, tabs);
    }

    static int hex(Object value) {
        if (value instanceof Boolean) throw new IllegalArgumentException("expected a number, got " + value);
        if (value instanceof Number) return ((Number) value).intValue();
        String s = String.valueOf(value).trim().toLowerCase(Locale.ROOT).replace("$", "");
        if (s.startsWith("0x")) s = s.substring(2);
        return Integer.parseInt(s, 16);
    }

    // ------------------------------------------------------------ reading

    static int read(Field f, Mem mem) {
        if ("action".equals(f.kind)) return 0;
        int lo = mem.readByte(f.addr);
        if (lo < 0) return -1;
        switch (f.kind) {
            case "flag": return (lo & f.mask) != 0 ? 1 : 0;
            case "song": return lo >= f.threshold ? 1 : 0;
            case "word": {
                int hi = mem.readByte(f.addr + 1);
                return hi < 0 ? -1 : lo | (hi << 8);
            }
            default: return lo;
        }
    }

    /** Owned fields count only an exact $01 (the game checks == 1). */
    static boolean isOwned(Field f, Mem mem) {
        return mem.readByte(f.addr) == 1;
    }

    static String text(Field f, int value) {
        if ("flag".equals(f.kind) || "song".equals(f.kind)) return value != 0 ? "ON" : "OFF";
        if ("bits".equals(f.kind)) return String.format(Locale.ROOT, "$%02X", value);
        if (f.toggle != null) {
            if (value == f.toggle[1]) return "ON";
            if (value == f.toggle[0]) return "OFF";
            return other(value);
        }
        if (f.names != null) return value >= 0 && value < f.names.length ? f.names[value] : other(value);
        if (f.owned) return value == 0 ? "no" : (value == 1 ? "yes" : other(value));
        return Integer.toString(value);
    }

    private static String other(int value) {
        return "Other (" + value + ")";
    }

    // ------------------------------------------------------------ editing

    /**
     * One edit plus its companion writes. Exactly one of: value (Integer), flag (Boolean), or
     * toggle. Values clamp to 0..max (toggle fields accept only their two values).
     */
    static Edit edit(Field f, Mem mem, Integer value, Boolean flag, boolean toggle) {
        if ("action".equals(f.kind)) {
            throw new IllegalArgumentException(f.key + " is an action; frontends implement '" + f.action + "'");
        }
        int before = mem.readByte(f.addr);
        if (before < 0) return new Edit(false, false, -1);
        if ("flag".equals(f.kind)) {
            boolean on = flag == null ? (before & f.mask) == 0 : flag;
            int next = on ? (before | f.mask) : (before & ~f.mask & 0xFF);
            if (!mem.writeByte(f.addr, next)) return new Edit(false, false, -1);
            boolean ok = also(f, mem, on ? "set" : "clear", next);
            return new Edit(true, ok, read(f, mem));
        }
        if ("song".equals(f.kind)) {
            boolean on = flag == null ? before < f.threshold : flag;
            int next = on ? f.threshold : Math.max(0, f.threshold - 1);
            if (!mem.writeByte(f.addr, next)) return new Edit(false, false, -1);
            boolean ok = also(f, mem, on ? "set" : "clear", next);
            return new Edit(true, ok, read(f, mem));
        }
        int v;
        if (toggle) {
            if (f.toggle != null) {
                v = before == f.toggle[1] ? f.toggle[0] : f.toggle[1];
            } else {
                int cur = read(f, mem);
                if (cur < 0) return new Edit(false, false, -1);
                v = cur != 0 ? 0 : f.max;
            }
        } else if (value != null) {
            v = value;
        } else {
            throw new IllegalArgumentException(f.key + ": edit needs value, flag or toggle");
        }
        if (f.toggle != null) {
            if (v != f.toggle[0] && v != f.toggle[1]) {
                throw new IllegalArgumentException(f.key + ": value must be one of its toggle values");
            }
        } else {
            v = Math.max(0, Math.min(f.max, v));
        }
        boolean written;
        if ("word".equals(f.kind)) {
            written = mem.writeByte(f.addr, v & 0xFF) && mem.writeByte(f.addr + 1, (v >> 8) & 0xFF);
        } else {
            written = mem.writeByte(f.addr, v);
        }
        if (!written) return new Edit(false, false, -1);
        boolean ok = also(f, mem, v != 0 ? "nonzero" : "zero", v);
        return new Edit(true, ok, read(f, mem));
    }

    private static boolean also(Field f, Mem mem, String event, int value) {
        boolean ok = true;
        for (Also a : f.also) {
            if (!"always".equals(a.when) && !a.when.equals(event)) continue;
            int cur = mem.readByte(a.addr);
            if (cur < 0) {
                ok = false;
                continue;
            }
            switch (a.op) {
                case "copy":
                    ok &= mem.writeByte(a.addr, value & 0xFF);
                    if ("word".equals(f.kind)) ok &= mem.writeByte(a.addr + 1, (value >> 8) & 0xFF);
                    break;
                case "raise":
                    if (cur < a.value) ok &= mem.writeByte(a.addr, a.value);
                    break;
                case "set_bits":
                    ok &= mem.writeByte(a.addr, cur | a.value);
                    break;
                case "clear_bits":
                    ok &= mem.writeByte(a.addr, cur & ~a.value & 0xFF);
                    break;
                case "value":
                    if (a.ifEquals < 0 || cur == a.ifEquals) ok &= mem.writeByte(a.addr, a.value);
                    break;
                case "lookup":
                    if (a.table != null && value >= 0 && value < a.table.length) {
                        ok &= mem.writeByte(a.addr, a.table[value]);
                    }
                    break;
                default:
                    throw new IllegalArgumentException(f.key + ": unknown also op " + a.op);
            }
        }
        return ok;
    }

    // ------------------------------------------------------------ writes (§3.4)

    /** {addr, op, operand, mode}: op 0 value / 1 set_bits / 2 clear_bits; mode 0 set / 1 max / 2 or. */
    static int[] validateWrite(Map<String, Object> write, boolean allowMode) {
        int op = -1;
        int count = 0;
        for (int i = 0; i < WRITE_OPS.length; i++) {
            if (write.containsKey(WRITE_OPS[i])) {
                op = i;
                count++;
            }
        }
        if (count != 1) {
            throw new IllegalArgumentException("write " + write.get("addr")
                    + ": needs exactly one of value/set_bits/clear_bits, has " + count);
        }
        if (!write.containsKey("addr")) throw new IllegalArgumentException("write has no addr");
        int addr = hex(write.get("addr"));
        if (addr < 0x7E0000 || addr > 0x7FFFFF) {
            throw new IllegalArgumentException(String.format(Locale.ROOT,
                    "write 0x%06X: address outside WRAM $7E0000-$7FFFFF", addr));
        }
        int operand = hex(write.get(WRITE_OPS[op]));
        if (operand < 0 || operand > 0xFF) {
            throw new IllegalArgumentException(String.format(Locale.ROOT,
                    "write 0x%06X: operand 0x%X is more than one byte", addr, operand));
        }
        String mode = MiniJson.string(write.get("mode"), "set");
        int modeId;
        switch (mode) {
            case "set": modeId = 0; break;
            case "max": modeId = 1; break;
            case "or": modeId = 2; break;
            default: modeId = -1;
        }
        if (modeId != 0 && (!allowMode || modeId < 0)) {
            throw new IllegalArgumentException(String.format(Locale.ROOT,
                    "write 0x%06X: mode '%s' not allowed", addr, mode));
        }
        return new int[]{addr, op, operand, modeId};
    }

    static int applyWrite(int current, int op, int operand, int mode) {
        if (op == OP_SET_BITS) return (current | operand) & 0xFF;
        if (op == OP_CLEAR_BITS) return current & ~operand & 0xFF;
        if (mode == 1) return Math.max(current, operand);
        if (mode == 2) return (current | operand) & 0xFF;
        return operand;
    }

    /** Folds writes in file order onto current bytes: {addr: final byte} in first-touch order. */
    static Map<Integer, Integer> foldWrites(List<Object> writes, Mem mem, boolean allowMode) {
        Map<Integer, Integer> out = new LinkedHashMap<>();
        for (Object w : writes) {
            int[] v = validateWrite(MiniJson.object(w), allowMode);
            Integer known = out.get(v[0]);
            int current = known != null ? known : mem.readByte(v[0]) & 0xFF;
            out.put(v[0], applyWrite(current, v[1], v[2], v[3]));
        }
        return out;
    }

    // ------------------------------------------------------------ save block

    /** $701FFE word -> save slot 1..3, or -1: callers must then refuse to write SRAM. */
    static int activeSlot(int word) {
        switch (word & 0xFFFF) {
            case 0x0002: return 1;
            case 0x0004: return 2;
            case 0x0006: return 3;
            default: return -1;
        }
    }

    /** Word written at +$4FE so the 16-bit LE word sum of the block is $5A5A. */
    static int checksumFixup(byte[] block) {
        if (block.length < CHECKSUM_FIXUP) {
            throw new IllegalArgumentException("save block is " + block.length + " bytes");
        }
        int total = 0;
        for (int i = 0; i < CHECKSUM_FIXUP; i += 2) {
            total += (block[i] & 0xFF) | ((block[i + 1] & 0xFF) << 8);
        }
        return (CHECKSUM_TARGET - total) & 0xFFFF;
    }
}
