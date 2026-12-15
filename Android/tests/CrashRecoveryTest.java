package ca.mesen.oos;

import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Comparator;
import java.util.Map;
import java.util.stream.Stream;

/** Standalone host unit tests for CrashRecovery watchdog, cooldowns, and crash report writers. */
public final class CrashRecoveryTest {
    private static int checks;

    private static void check(boolean condition, String message) {
        checks++;
        if (!condition) {
            throw new AssertionError(message);
        }
    }

    private static CrashRecovery.Sample sample(
            long nowMs,
            long emuFrames,
            int snesFrame,
            int mode,
            boolean paused,
            boolean romLoaded,
            boolean uiOpen) {
        return new CrashRecovery.Sample(
                nowMs, emuFrames, snesFrame, mode, 0, 1, 0x29, 0x00, 128, 160, 0x30,
                paused, romLoaded, uiOpen);
    }

    public static void main(String[] args) throws Exception {
        // 1. Normal gameplay never triggers
        CrashRecovery wd = new CrashRecovery();
        wd.noteSafeTransition(0L);
        for (int i = 0; i < 20; i++) {
            long t = 5000L + i * 500L;
            CrashRecovery.Trigger tr = wd.observe(sample(t, 300L + i * 30L, (i * 30) & 0xFF, 0x07, false, true, false));
            check(tr == null, "Normal advancing NMI never triggers at step " + i);
        }
        check(!wd.isFlaggedCrashed() && !wd.isStalled(), "Normal play leaves watchdog clean");

        // 2. Boot grace window (4.0s) suppresses false positives even if NMI is frozen during boot
        CrashRecovery graceWd = new CrashRecovery();
        graceWd.noteSafeTransition(1000L);
        check(graceWd.observe(sample(2000L, 100L, 5, 0x07, false, true, false)) == null,
                "Frozen NMI during grace window does not trigger (2s)");
        check(graceWd.observe(sample(4900L, 300L, 5, 0x07, false, true, false)) == null,
                "Frozen NMI right before grace window end does not trigger");

        // 3. Pause / UI open / no ROM never triggers and resets freeze timers
        CrashRecovery pauseWd = new CrashRecovery();
        pauseWd.observe(sample(10000L, 100L, 42, 0x07, false, true, false));
        pauseWd.observe(sample(12000L, 220L, 42, 0x07, false, true, false));
        check(pauseWd.isStalled(), "Watchdog marks stalled after >= 1s and >= 30 emu frames frozen");
        check(pauseWd.observe(sample(12500L, 250L, 42, 0x07, true, true, false)) == null,
                "Paused frame resets freeze timer and does not trigger");
        check(!pauseWd.isStalled(), "Pause clears stalled state");
        check(pauseWd.observe(sample(15000L, 400L, 42, 0x07, false, true, true)) == null,
                "UI open never triggers");
        check(pauseWd.observe(sample(18000L, 600L, 42, 0x07, false, false, false)) == null,
                "Unloaded ROM never triggers");

        // 4. NMI freeze >= 90 emu frames AND >= 2.5s wall clock triggers snes_nmi_freeze
        CrashRecovery freezeWd = new CrashRecovery();
        check(freezeWd.observe(sample(10000L, 500L, 77, 0x07, false, true, false)) == null,
                "Initial freeze sample anchors timer");
        check(freezeWd.observe(sample(12000L, 620L, 77, 0x07, false, true, false)) == null,
                "2.0s freeze (< 2.5s) does not trigger yet");
        check(freezeWd.observe(sample(12600L, 580L, 77, 0x07, false, true, false)) == null,
                "2.6s freeze with only 80 emu frames (< 90) does not trigger yet");
        CrashRecovery.Trigger freezeTr = freezeWd.observe(sample(12600L, 595L, 77, 0x07, false, true, false));
        check(freezeTr != null && CrashRecovery.REASON_NMI_FREEZE.equals(freezeTr.reason),
                "Sustained NMI freeze (>= 90 frames, >= 2.5s) triggers snes_nmi_freeze");
        check(freezeWd.isFlaggedCrashed(), "Trigger flags crashed state");

        // 5. Cooldown (15s) prevents immediate reset loops
        check(freezeWd.observe(sample(18000L, 900L, 77, 0x07, false, true, false)) == null,
                "Cooldown suppresses trigger at +5.4s");
        check(freezeWd.observe(sample(27000L, 1400L, 77, 0x07, false, true, false)) == null,
                "Cooldown still active at +14.4s");
        // After cooldown expires (27600ms), a new sustained freeze can trigger again
        check(freezeWd.observe(sample(28000L, 1500L, 77, 0x07, false, true, false)) == null,
                "Post-cooldown sample re-anchors freeze timer");
        CrashRecovery.Trigger secondTr = freezeWd.observe(sample(31000L, 1700L, 77, 0x07, false, true, false));
        check(secondTr != null && CrashRecovery.REASON_NMI_FREEZE.equals(secondTr.reason),
                "Triggers again after cooldown if freeze persists");

        // 6. Invalid module (> 0x1B) sustained >= 1.5s triggers invalid_module
        CrashRecovery modWd = new CrashRecovery();
        check(modWd.observe(sample(10000L, 100L, 1, 0xFF, false, true, false)) == null,
                "First invalid module sample anchors timer");
        check(modWd.observe(sample(11000L, 160L, 2, 0xFF, false, true, false)) == null,
                "1.0s invalid module (< 1.5s) does not trigger yet");
        CrashRecovery.Trigger modTr = modWd.observe(sample(11600L, 196L, 3, 0xFF, false, true, false));
        check(modTr != null && CrashRecovery.REASON_INVALID_MODULE.equals(modTr.reason),
                "Sustained invalid module (>= 1.5s) triggers invalid_module");
        modWd.clearCrashFlag();
        check(!modWd.isFlaggedCrashed(), "clearCrashFlag clears crashed state");

        // 7. Crash report folder, crash_report.json, and last_android_crash.txt
        Path temp = Files.createTempDirectory("crash-recovery-test-");
        try {
            File crashDir = CrashRecovery.createCrashFolder(temp.toFile(), 1765796400000L);
            check(crashDir.isDirectory() && crashDir.getName().startsWith("crash_"),
                    "createCrashFolder creates crash_<timestamp> directory");
            File crashDir2 = CrashRecovery.createCrashFolder(temp.toFile(), 1765796400000L);
            check(crashDir2.isDirectory() && !crashDir2.equals(crashDir),
                    "createCrashFolder avoids timestamp collision");

            CrashRecovery.ReportData reportData = new CrashRecovery.ReportData(
                    1765796400000L,
                    CrashRecovery.REASON_NMI_FREEZE,
                    "Oracle - Main.sfc",
                    "7899ac8440d4c924b51e78490ff668bd477b8369265509bda478f33d8e085e03",
                    "b102",
                    "Playtest: Captain Phantom",
                    freezeTr.sample,
                    "0.1.61");
            File reportFile = CrashRecovery.writeCrashReport(crashDir, reportData);
            check(reportFile.isFile(), "writeCrashReport creates crash_report.json");
            String reportJson = new String(Files.readAllBytes(reportFile.toPath()), StandardCharsets.UTF_8);
            Map<String, Object> parsed = MiniJson.object(MiniJson.parse(reportJson));
            check("snes_nmi_freeze".equals(parsed.get("reason")), "Report JSON records reason");
            check("Oracle - Main.sfc".equals(parsed.get("rom")), "Report JSON records rom");
            check("b102".equals(parsed.get("build")), "Report JSON records build");
            check("Playtest: Captain Phantom".equals(parsed.get("last_warp_or_state")),
                    "Report JSON records last_warp_or_state");
            check("0.1.61".equals(parsed.get("apk_version")), "Report JSON records apk_version");
            check(((Number) parsed.get("room")).intValue() == 0x29, "Report JSON records room $29");

            File uncaught = CrashRecovery.writeUncaughtCrashNote(
                    temp.toFile(),
                    new IllegalStateException("boom-test"),
                    "/files/Oracle - Main.sfc",
                    "Warp: Boss $29",
                    "0.1.61",
                    1765796400000L);
            check(uncaught != null && uncaught.isFile() && uncaught.getName().equals("last_android_crash.txt"),
                    "writeUncaughtCrashNote writes last_android_crash.txt");
            String note = new String(Files.readAllBytes(uncaught.toPath()), StandardCharsets.UTF_8);
            check(note.contains("IllegalStateException: boom-test") && note.contains("Warp: Boss $29"),
                    "Uncaught crash note contains stack trace and last warp");

            System.out.println("CrashRecoveryTest: " + checks + " checks passed");
        } finally {
            try (Stream<Path> paths = Files.walk(temp)) {
                for (Path p : (Iterable<Path>) paths.sorted(Comparator.reverseOrder())::iterator) {
                    Files.deleteIfExists(p);
                }
            }
        }
    }
}
