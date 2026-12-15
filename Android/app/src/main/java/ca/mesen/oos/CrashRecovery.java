package ca.mesen.oos;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.PrintWriter;
import java.io.StringWriter;
import java.nio.charset.StandardCharsets;
import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.TimeZone;

/**
 * Pure-Java SNES crash/hang watchdog and automatic crash report writer.
 *
 * <p>Detects two real-world SNES failure modes during active, unpaused gameplay:
 * <ul>
 *   <li>{@code snes_nmi_freeze}: emulator frames advance by {@code >= 90} frames over
 *       {@code >= 2.5s} wall time while SNES NMI counter {@code $7E001A} stays completely frozen.</li>
 *   <li>{@code invalid_module}: SNES game module {@code $7E0010 > 0x1B} sustained for
 *       {@code >= 1.5s} wall time while unpaused.</li>
 * </ul>
 *
 * <p>Zero Android framework imports so host unit tests run directly via {@code javac}/{@code java}.
 */
public final class CrashRecovery {
    public static final String REASON_NMI_FREEZE = "snes_nmi_freeze";
    public static final String REASON_INVALID_MODULE = "invalid_module";

    public static final long NMI_FREEZE_MIN_EMU_FRAMES = 90L;
    public static final long NMI_FREEZE_MIN_WALL_MS = 2500L;
    public static final int INVALID_MODULE_MAX_VALID = 0x1B;
    public static final long INVALID_MODULE_MIN_WALL_MS = 1500L;
    public static final long BOOT_GRACE_MS = 4000L;
    public static final long RECOVERY_COOLDOWN_MS = 15000L;

    public static final class Sample {
        public final long nowMs;
        public final long emuFrames;
        public final int snesFrame;
        public final int mode;
        public final int sub;
        public final int indoor;
        public final int room;
        public final int area;
        public final int linkX;
        public final int linkY;
        public final int health;
        public final boolean paused;
        public final boolean romLoaded;
        public final boolean uiOpen;

        public Sample(
                long nowMs,
                long emuFrames,
                int snesFrame,
                int mode,
                int sub,
                int indoor,
                int room,
                int area,
                int linkX,
                int linkY,
                int health,
                boolean paused,
                boolean romLoaded,
                boolean uiOpen) {
            this.nowMs = nowMs;
            this.emuFrames = emuFrames;
            this.snesFrame = snesFrame;
            this.mode = mode;
            this.sub = sub;
            this.indoor = indoor;
            this.room = room;
            this.area = area;
            this.linkX = linkX;
            this.linkY = linkY;
            this.health = health;
            this.paused = paused;
            this.romLoaded = romLoaded;
            this.uiOpen = uiOpen;
        }
    }

    public static final class Trigger {
        public final String reason;
        public final String detail;
        public final Sample sample;

        Trigger(String reason, String detail, Sample sample) {
            this.reason = reason;
            this.detail = detail;
            this.sample = sample;
        }
    }

    public static final class ReportData {
        public final long timestampMs;
        public final String reason;
        public final String rom;
        public final String romSha256;
        public final String build;
        public final String lastWarpOrState;
        public final Sample sample;
        public final String apkVersion;

        public ReportData(
                long timestampMs,
                String reason,
                String rom,
                String romSha256,
                String build,
                String lastWarpOrState,
                Sample sample,
                String apkVersion) {
            this.timestampMs = timestampMs;
            this.reason = reason == null ? "" : reason;
            this.rom = rom == null ? "" : rom;
            this.romSha256 = romSha256 == null ? "" : romSha256;
            this.build = build == null ? "" : build;
            this.lastWarpOrState = lastWarpOrState == null ? "" : lastWarpOrState;
            this.sample = sample;
            this.apkVersion = apkVersion == null ? "" : apkVersion;
        }
    }

    private long graceUntilMs = 0L;
    private long cooldownUntilMs = 0L;
    private int lastSnesFrame = -1;
    private long freezeStartWallMs = -1L;
    private long freezeStartEmuFrames = -1L;
    private long invalidModuleSinceMs = -1L;
    private boolean stalled = false;
    private boolean flaggedCrashed = false;

    /**
     * Resets transient freeze/module timers and opens a 4.0s grace window.
     * Call on ROM boot, console reset, state load, menu open/close, or warp launch.
     */
    public synchronized void noteSafeTransition(long nowMs) {
        clearAnchors();
        long nextGrace = nowMs + BOOT_GRACE_MS;
        if (nextGrace > graceUntilMs) {
            graceUntilMs = nextGrace;
        }
    }

    /** Clears crash/stall flags after an explicit successful console reset or boot. */
    public synchronized void clearCrashFlag() {
        flaggedCrashed = false;
        stalled = false;
    }

    public synchronized boolean isFlaggedCrashed() {
        return flaggedCrashed;
    }

    public synchronized boolean isStalled() {
        return stalled;
    }

    private void clearAnchors() {
        lastSnesFrame = -1;
        freezeStartWallMs = -1L;
        freezeStartEmuFrames = -1L;
        invalidModuleSinceMs = -1L;
        stalled = false;
    }

    /**
     * Observes one live telemetry sample. Returns a {@link Trigger} when a sustained SNES
     * NMI freeze or invalid crash module is confirmed; returns {@code null} otherwise.
     */
    public synchronized Trigger observe(Sample sample) {
        if (sample == null || !sample.romLoaded || sample.paused || sample.uiOpen || sample.emuFrames < 0) {
            clearAnchors();
            return null;
        }

        if (sample.nowMs < graceUntilMs || sample.nowMs < cooldownUntilMs) {
            // Track baseline cleanly during grace/cooldown without firing.
            lastSnesFrame = sample.snesFrame;
            freezeStartWallMs = sample.nowMs;
            freezeStartEmuFrames = sample.emuFrames;
            invalidModuleSinceMs = -1L;
            stalled = false;
            return null;
        }

        // 1. Invalid crash module ($7E0010 > 0x1B) sustained for >= 1.5s.
        if (sample.mode > INVALID_MODULE_MAX_VALID) {
            if (invalidModuleSinceMs < 0L) {
                invalidModuleSinceMs = sample.nowMs;
            } else if (sample.nowMs - invalidModuleSinceMs >= INVALID_MODULE_MIN_WALL_MS) {
                flaggedCrashed = true;
                cooldownUntilMs = sample.nowMs + RECOVERY_COOLDOWN_MS;
                graceUntilMs = sample.nowMs + BOOT_GRACE_MS;
                String detail = String.format(
                        Locale.US,
                        "module $%02X sub $%02X sustained for %dms",
                        sample.mode,
                        sample.sub,
                        sample.nowMs - invalidModuleSinceMs);
                clearAnchors();
                return new Trigger(REASON_INVALID_MODULE, detail, sample);
            }
        } else {
            invalidModuleSinceMs = -1L;
        }

        // 2. SNES NMI freeze ($7E001A unchanged while emulator frames advance >= 90 over >= 2.5s).
        if (sample.snesFrame < 0) {
            lastSnesFrame = -1;
            freezeStartWallMs = -1L;
            freezeStartEmuFrames = -1L;
            stalled = false;
            return null;
        }

        if (lastSnesFrame < 0
                || sample.snesFrame != lastSnesFrame
                || sample.emuFrames < freezeStartEmuFrames
                || freezeStartWallMs < 0L) {
            lastSnesFrame = sample.snesFrame;
            freezeStartWallMs = sample.nowMs;
            freezeStartEmuFrames = sample.emuFrames;
            stalled = false;
            return null;
        }

        long deltaFrames = sample.emuFrames - freezeStartEmuFrames;
        long deltaWall = sample.nowMs - freezeStartWallMs;
        if (deltaFrames >= 30L && deltaWall >= 1000L) {
            stalled = true;
        }
        if (deltaFrames >= NMI_FREEZE_MIN_EMU_FRAMES && deltaWall >= NMI_FREEZE_MIN_WALL_MS) {
            flaggedCrashed = true;
            cooldownUntilMs = sample.nowMs + RECOVERY_COOLDOWN_MS;
            graceUntilMs = sample.nowMs + BOOT_GRACE_MS;
            String detail = String.format(
                    Locale.US,
                    "snesFrame=$%02X frozen for %d emu frames (%dms)",
                    sample.snesFrame & 0xFF,
                    deltaFrames,
                    deltaWall);
            clearAnchors();
            return new Trigger(REASON_NMI_FREEZE, detail, sample);
        }

        return null;
    }

    /** Creates {@code <capturesDir>/crash_<yyyyMMdd_HHmmss>/} with collision-safe suffix. */
    public static File createCrashFolder(File capturesDir, long nowMs) throws IOException {
        if (capturesDir == null) {
            throw new IOException("Captures directory unavailable");
        }
        if (!capturesDir.isDirectory() && !capturesDir.mkdirs()) {
            throw new IOException("Could not create Captures directory: " + capturesDir);
        }
        SimpleDateFormat fmt = new SimpleDateFormat("yyyyMMdd_HHmmss", Locale.US);
        String base = "crash_" + fmt.format(new Date(nowMs));
        File dir = new File(capturesDir, base);
        int suffix = 1;
        while (dir.exists()) {
            dir = new File(capturesDir, base + "_" + suffix);
            suffix++;
        }
        if (!dir.mkdirs()) {
            throw new IOException("Could not create crash folder: " + dir);
        }
        return dir;
    }

    /** Writes {@code crash_report.json} inside {@code crashDir}. */
    public static File writeCrashReport(File crashDir, ReportData data) throws IOException {
        if (crashDir == null || data == null) {
            throw new IOException("Missing crash directory or report data");
        }
        if (!crashDir.isDirectory() && !crashDir.mkdirs()) {
            throw new IOException("Could not create crash folder: " + crashDir);
        }
        SimpleDateFormat iso = new SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss'Z'", Locale.US);
        iso.setTimeZone(TimeZone.getTimeZone("UTC"));
        Sample s = data.sample;
        StringBuilder sb = new StringBuilder(512);
        sb.append("{\n");
        sb.append("  \"timestamp\": ").append(jsonString(iso.format(new Date(data.timestampMs)))).append(",\n");
        sb.append("  \"reason\": ").append(jsonString(data.reason)).append(",\n");
        sb.append("  \"rom\": ").append(jsonString(data.rom)).append(",\n");
        sb.append("  \"rom_sha256\": ").append(jsonString(data.romSha256)).append(",\n");
        sb.append("  \"build\": ").append(jsonString(data.build)).append(",\n");
        sb.append("  \"last_warp_or_state\": ").append(jsonString(data.lastWarpOrState)).append(",\n");
        sb.append("  \"frames\": ").append(s != null ? s.emuFrames : -1L).append(",\n");
        sb.append("  \"snesFrame\": ").append(s != null ? s.snesFrame : -1).append(",\n");
        sb.append("  \"mode\": ").append(s != null ? s.mode : -1).append(",\n");
        sb.append("  \"sub\": ").append(s != null ? s.sub : -1).append(",\n");
        sb.append("  \"indoor\": ").append(s != null ? s.indoor : -1).append(",\n");
        sb.append("  \"room\": ").append(s != null ? s.room : -1).append(",\n");
        sb.append("  \"area\": ").append(s != null ? s.area : -1).append(",\n");
        sb.append("  \"linkX\": ").append(s != null ? s.linkX : -1).append(",\n");
        sb.append("  \"linkY\": ").append(s != null ? s.linkY : -1).append(",\n");
        sb.append("  \"health\": ").append(s != null ? s.health : -1).append(",\n");
        sb.append("  \"apk_version\": ").append(jsonString(data.apkVersion)).append("\n");
        sb.append("}\n");

        File out = new File(crashDir, "crash_report.json");
        writeUtf8(out, sb.toString());
        return out;
    }

    /** Writes {@code <capturesDir>/last_android_crash.txt} on an uncaught Java/Kotlin exception. */
    public static File writeUncaughtCrashNote(
            File capturesDir,
            Throwable throwable,
            String romPath,
            String lastWarpOrState,
            String apkVersion,
            long nowMs) {
        if (capturesDir == null) {
            return null;
        }
        try {
            if (!capturesDir.isDirectory() && !capturesDir.mkdirs()) {
                return null;
            }
            SimpleDateFormat iso = new SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss'Z'", Locale.US);
            iso.setTimeZone(TimeZone.getTimeZone("UTC"));
            StringWriter sw = new StringWriter();
            PrintWriter pw = new PrintWriter(sw);
            pw.println("timestamp: " + iso.format(new Date(nowMs)));
            pw.println("apk_version: " + (apkVersion == null ? "" : apkVersion));
            pw.println("rom: " + (romPath == null ? "" : romPath));
            pw.println("last_warp_or_state: " + (lastWarpOrState == null ? "" : lastWarpOrState));
            pw.println("--- stack trace ---");
            if (throwable != null) {
                throwable.printStackTrace(pw);
            }
            pw.flush();
            File out = new File(capturesDir, "last_android_crash.txt");
            writeUtf8(out, sw.toString());
            return out;
        } catch (Exception ignored) {
            return null;
        }
    }

    private static void writeUtf8(File out, String text) throws IOException {
        try (FileOutputStream fos = new FileOutputStream(out)) {
            fos.write(text.getBytes(StandardCharsets.UTF_8));
            fos.getFD().sync();
        }
    }

    private static String jsonString(String s) {
        if (s == null) {
            return "\"\"";
        }
        StringBuilder out = new StringBuilder(s.length() + 2);
        out.append('"');
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            switch (c) {
                case '"': out.append("\\\""); break;
                case '\\': out.append("\\\\"); break;
                case '\n': out.append("\\n"); break;
                case '\r': out.append("\\r"); break;
                case '\t': out.append("\\t"); break;
                default:
                    if (c < 0x20) {
                        out.append(String.format(Locale.US, "\\u%04x", (int) c));
                    } else {
                        out.append(c);
                    }
            }
        }
        out.append('"');
        return out.toString();
    }
}
