package ca.mesen.oos;

import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Date;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.TimeZone;

/**
 * oos-artifact/1: one artifact layout and manifest shared with desktop and tools/oos_client
 * (docs/oracle_shared_conventions.md section 3.5, schemas/oracle/oos-artifact-1.schema.json).
 * Java port of tools/oos_client/mesen2_client_lib/oracle_artifacts.py. Pure Java (minSdk 21, no
 * java.time) so host tests run it.
 *
 * Android root: getExternalFilesDir(null)/Oracle, so `adb pull` collects it without run-as.
 */
final class OracleArtifacts {
    static final String SCHEMA = "oos-artifact/1";
    static final String ROOT_DIR = "Oracle";
    static final int SLUG_MAX = 40;

    private OracleArtifacts() {}

    static File root(File externalFilesDir, File internalFilesDir) {
        File base = externalFilesDir != null ? externalFilesDir : internalFilesDir;
        return base == null ? null : new File(base, ROOT_DIR);
    }

    /** Folder per directory kind: states, bugs, sessions. */
    static String kindDir(String kind) {
        switch (kind) {
            case "state": return "states";
            case "bug": return "bugs";
            case "session": return "sessions";
            default: throw new IllegalArgumentException("not a directory artifact kind: " + kind);
        }
    }

    /** Lowercase; every run of characters outside [a-z0-9] becomes one '-'; at most 40 characters. */
    static String slug(String title) {
        String s = (title == null ? "" : title).toLowerCase(Locale.ROOT).replaceAll("[^a-z0-9]+", "-");
        s = trimDashes(s);
        if (s.length() > SLUG_MAX) s = s.substring(0, SLUG_MAX);
        while (s.endsWith("-")) s = s.substring(0, s.length() - 1);
        return s;
    }

    private static String trimDashes(String s) {
        int start = 0;
        int end = s.length();
        while (start < end && s.charAt(start) == '-') start++;
        while (end > start && s.charAt(end - 1) == '-') end--;
        return s.substring(start, end);
    }

    static String artifactId(String kind, String title, long epochMs) {
        SimpleDateFormat fmt = new SimpleDateFormat("yyyyMMdd'T'HHmmss'Z'", Locale.US);
        fmt.setTimeZone(TimeZone.getTimeZone("UTC"));
        String s = slug(title);
        String stamp = fmt.format(new Date(epochMs));
        return s.isEmpty() ? stamp + "-" + kind : stamp + "-" + kind + "-" + s;
    }

    static String isoUtc(long epochMs) {
        SimpleDateFormat fmt = new SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss.SSS'Z'", Locale.US);
        fmt.setTimeZone(TimeZone.getTimeZone("UTC"));
        return fmt.format(new Date(epochMs));
    }

    /** Creates <root>/<kind dir>/<id>/ (suffix -2, -3 on collision). Returns null when it cannot. */
    static File newArtifactDir(File root, String kind, String title, long epochMs) {
        if (root == null) return null;
        File parent = new File(root, kindDir(kind));
        parent.mkdirs();
        String base = artifactId(kind, title, epochMs);
        File dir = new File(parent, base);
        for (int n = 2; dir.exists() && n < 1000; n++) dir = new File(parent, base + "-" + n);
        return dir.mkdirs() || dir.isDirectory() ? dir : null;
    }

    static String roleFor(String name) {
        String n = name.toLowerCase(Locale.ROOT);
        if (n.endsWith(".mss")) return "state";
        if (n.startsWith("thumb") && n.endsWith(".png")) return "thumbnail";
        if (n.endsWith(".png")) return "screenshot";
        if (n.endsWith(".mp4") || n.endsWith(".avi")) return "video";
        if (n.equals("report.json") || n.equals("report.md")) return "report";
        if (n.contains("telemetry")) return "telemetry";
        return "other";
    }

    static String sha256(File file) throws IOException {
        MessageDigest md;
        try {
            md = MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException e) {
            throw new IOException(e);
        }
        byte[] buf = new byte[1 << 16];
        try (InputStream in = new FileInputStream(file)) {
            for (int n; (n = in.read(buf)) > 0; ) md.update(buf, 0, n);
        }
        StringBuilder out = new StringBuilder();
        for (byte b : md.digest()) out.append(String.format(Locale.ROOT, "%02x", b & 0xFF));
        return out.toString();
    }

    /** Manifest fields; build with setters, then {@link #write(File)} beside the files it lists. */
    static final class Manifest {
        final String id;
        final String kind;
        final long createdMs;
        String title;
        String note;
        String category;
        final List<String> tags = new ArrayList<>();
        String sourceApp = "mesen-android";
        String sourceVersion;
        String sourceBuild;
        String sourceDevice;
        String romFilename;
        String romSha1;
        String romCrc32;
        String romBuild;
        /** snake_case game snapshot; values are Integer, Boolean or String. Null = omitted keys. */
        final Map<String, Object> game = new LinkedHashMap<>();
        final List<String> fileNames = new ArrayList<>();
        final List<String> warnings = new ArrayList<>();
        final List<String> errors = new ArrayList<>();

        Manifest(String id, String kind, long createdMs) {
            this.id = id;
            this.kind = kind;
            this.createdMs = createdMs;
        }

        /** Adds an int game key, skipping unknown (negative) readings. */
        Manifest gameInt(String key, int value) {
            if (value >= 0) game.put(key, value);
            return this;
        }

        String toJson(File dir) throws IOException {
            String sha1 = romSha1 == null ? "" : romSha1.trim().toLowerCase(Locale.ROOT);
            if (!sha1.matches("[0-9a-f]{40}")) {
                throw new IOException("rom.sha1 (40 hex) is required: it is the restore compatibility key");
            }
            StringBuilder j = new StringBuilder("{\n");
            field(j, "schema", SCHEMA);
            field(j, "id", id);
            field(j, "kind", kind);
            field(j, "status", errors.isEmpty() ? "complete" : "partial");
            field(j, "created_at", isoUtc(createdMs));
            field(j, "title", emptyToNull(title));
            field(j, "note", emptyToNull(note));
            field(j, "category", emptyToNull(category));
            j.append("  \"tags\": ").append(stringArray(tags)).append(",\n");
            j.append("  \"source\": {")
                    .append("\"app\": ").append(q(sourceApp))
                    .append(", \"version\": ").append(q(sourceVersion))
                    .append(", \"build\": ").append(q(sourceBuild))
                    .append(", \"device\": ").append(q(sourceDevice)).append("},\n");
            String crc = romCrc32 == null || romCrc32.isEmpty() ? null : romCrc32.toLowerCase(Locale.ROOT);
            j.append("  \"rom\": {")
                    .append("\"filename\": ").append(q(romFilename))
                    .append(", \"sha1\": ").append(q(sha1))
                    .append(", \"crc32\": ").append(q(crc))
                    .append(", \"build\": ").append(q(emptyToNull(romBuild))).append("},\n");
            if (game.isEmpty()) {
                j.append("  \"game\": null,\n");
            } else {
                j.append("  \"game\": {");
                boolean first = true;
                for (Map.Entry<String, Object> e : game.entrySet()) {
                    if (!first) j.append(", ");
                    first = false;
                    Object v = e.getValue();
                    j.append(q(e.getKey())).append(": ").append(v instanceof String ? q((String) v) : String.valueOf(v));
                }
                j.append("},\n");
            }
            j.append("  \"files\": [");
            boolean first = true;
            for (String name : fileNames) {
                File f = new File(dir, name);
                if (!f.isFile()) continue;
                j.append(first ? "\n" : ",\n");
                first = false;
                j.append("    {\"name\": ").append(q(name))
                        .append(", \"role\": ").append(q(roleFor(name)))
                        .append(", \"size\": ").append(f.length())
                        .append(", \"sha256\": ").append(q(sha256(f))).append("}");
            }
            j.append(first ? "],\n" : "\n  ],\n");
            j.append("  \"warnings\": ").append(stringArray(warnings)).append(",\n");
            j.append("  \"errors\": ").append(stringArray(errors)).append("\n}\n");
            return j.toString();
        }

        /** Writes manifest.json into dir (atomically via a temp file). */
        File write(File dir) throws IOException {
            File out = new File(dir, "manifest.json");
            File tmp = new File(dir, "manifest.json.tmp");
            MediaCapture.writeUtf8(tmp, toJson(dir));
            if (!tmp.renameTo(out)) {
                out.delete();
                if (!tmp.renameTo(out)) throw new IOException("could not write " + out);
            }
            return out;
        }
    }

    private static String emptyToNull(String s) {
        return s == null || s.isEmpty() ? null : s;
    }

    private static void field(StringBuilder j, String key, String value) {
        j.append("  ").append(q(key)).append(": ").append(q(value)).append(",\n");
    }

    private static String stringArray(List<String> values) {
        StringBuilder out = new StringBuilder("[");
        for (int i = 0; i < values.size(); i++) {
            if (i > 0) out.append(", ");
            out.append(q(values.get(i)));
        }
        return out.append("]").toString();
    }

    static String q(String s) {
        if (s == null) return "null";
        StringBuilder out = new StringBuilder("\"");
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            switch (c) {
                case '"': out.append("\\\""); break;
                case '\\': out.append("\\\\"); break;
                case '\n': out.append("\\n"); break;
                case '\r': out.append("\\r"); break;
                case '\t': out.append("\\t"); break;
                default:
                    if (c < 0x20) out.append(String.format(Locale.ROOT, "\\u%04x", (int) c));
                    else out.append(c);
            }
        }
        return out.append('"').toString();
    }
}
